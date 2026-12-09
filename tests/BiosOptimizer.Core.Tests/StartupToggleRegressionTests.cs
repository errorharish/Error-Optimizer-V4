using System;
using System.Linq;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests;

/// <summary>
/// Regression tests for Startup Manager Enable/Disable. They use a throwaway HKCU Run value and change real
/// registry state, so they run only with EO_ALLOW_LIVE_TESTS=1 (disposable VM); by default they are skipped.
/// </summary>
[Collection("UnifiedSettingsSerial")]
public class StartupToggleRegressionTests
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Command = "\"C:\\Windows\\System32\\cmd.exe\" /c exit 0 --eo-regression \"a b\"";

    private static void WithTempRunValue(string name, Action<WindowsStartupManager> body)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunPath, true))
            run.SetValue(name, Command, RegistryValueKind.String);
        try { body(new WindowsStartupManager()); }
        finally
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunPath, true);
            run?.DeleteValue(name, false);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedPath, true);
            approved?.DeleteValue(name, false);
        }
    }

    private static StartupState ScannedState(WindowsStartupManager mgr, string name) =>
        mgr.GetStartupEntries().First(e => e.Source == "HKCU_RUN" && e.ValueName == name).State;

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void DisableEnableDisable_Cycle_VerifiesState_KeepsCommand_AndCreatesNoDuplicates()
    {
        const string name = "EO_RegressionCycle";
        WithTempRunValue(name, mgr =>
        {
            for (int i = 0; i < 2; i++)
            {
                Assert.True(mgr.DisableEntry("HKCU_RUN", RunPath, name));
                Assert.Equal(StartupState.Disabled, ScannedState(mgr, name));
                Assert.True(mgr.EnableEntry("HKCU_RUN", RunPath, name));
                Assert.Equal(StartupState.Enabled, ScannedState(mgr, name));
            }
            Assert.True(mgr.DisableEntry("HKCU_RUN", RunPath, name));

            using var run = Registry.CurrentUser.OpenSubKey(RunPath, false)!;
            Assert.Equal(Command, run.GetValue(name));                       // command + arguments untouched
            Assert.Equal(1, run.GetValueNames().Count(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)));
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedPath, false)!;
            Assert.Equal(1, approved.GetValueNames().Count(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)));
        });
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void Toggle_OfMissingEntry_ReportsNotFound_AndWritesNothing()
    {
        const string name = "EO_RegressionMissing";
        var mgr = new WindowsStartupManager();
        var ex = Assert.Throws<InvalidOperationException>(() => mgr.DisableEntry("HKCU_RUN", RunPath, name));
        Assert.Contains("Not found", ex.Message);
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedPath, false);
        Assert.Null(approved?.GetValue(name));
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void WindowsSecurityTrayEntry_CanBeDisabledAndEnabled_ThroughStartupApprovedOnly()
    {
        // Previously every SecurityHealth disable threw "cannot be disabled for system safety".
        using (var run = Registry.CurrentUser.OpenSubKey(RunPath, false))
            if (run?.GetValue("SecurityHealth") != null) return; // never touch a real user value
        WithTempRunValue("SecurityHealth", mgr =>
        {
            Assert.True(mgr.DisableEntry("HKCU_RUN", RunPath, "SecurityHealth"));
            Assert.Equal(StartupState.Disabled, ScannedState(mgr, "SecurityHealth"));
            Assert.True(mgr.EnableEntry("HKCU_RUN", RunPath, "SecurityHealth"));
            Assert.Equal(StartupState.Enabled, ScannedState(mgr, "SecurityHealth"));
        });
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void ConcurrentToggles_OfSameEntry_EndInVerifiedState()
    {
        const string name = "EO_RegressionConcurrent";
        WithTempRunValue(name, mgr =>
        {
            System.Threading.Tasks.Parallel.For(0, 8, i =>
            {
                if (i % 2 == 0) mgr.DisableEntry("HKCU_RUN", RunPath, name);
                else mgr.EnableEntry("HKCU_RUN", RunPath, name);
            });
            Assert.True(mgr.EnableEntry("HKCU_RUN", RunPath, name));
            Assert.Equal(StartupState.Enabled, ScannedState(mgr, name));
        });
    }
}
