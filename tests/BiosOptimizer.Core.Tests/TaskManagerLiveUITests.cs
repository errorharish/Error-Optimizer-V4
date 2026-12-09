using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace BiosOptimizer.Core.Tests;

[Collection("UnifiedSettingsSerial")]
public class TaskManagerLiveUITests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private Process? _taskmgrProcess;

    public TaskManagerLiveUITests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        if (_taskmgrProcess != null && !_taskmgrProcess.HasExited)
        {
            try
            {
                _taskmgrProcess.Kill();
                _taskmgrProcess.Dispose();
            }
            catch { }
        }
    }

    private (AutomationElement Window, Process Proc) EnsureTaskManagerOnStartupApps()
    {
        // Clean up any lingering taskmgr instances before launching fresh
        foreach (var p in Process.GetProcessesByName("Taskmgr"))
        {
            try { p.Kill(); p.WaitForExit(2000); } catch { }
        }
        Thread.Sleep(500);

        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true);
            var val = k?.GetValue("LGHUB") as byte[];
            if (val != null && val.Length > 0)
            {
                val[0] = 0x03;
                k?.SetValue("LGHUB", val);
            }
        }
        catch { }

        try
        {
            string appModelSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\SpotifyAB.SpotifyMusic_zpdnekdrzrea0\Spotify";
            using var amK = Registry.CurrentUser.OpenSubKey(appModelSubKey, true);
            amK?.SetValue("State", 1, RegistryValueKind.DWord);

            using var saK = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp", true);
            var b = saK?.GetValue("Spotify") as byte[];
            if (b != null && b.Length > 0)
            {
                b[0] = 0x03;
                saK?.SetValue("Spotify", b, RegistryValueKind.Binary);
            }
        }
        catch { }

        var proc = Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        Assert.NotNull(proc);
        _taskmgrProcess = proc;
        Thread.Sleep(3000);

        AutomationElement? root = null;
        for (int r = 0; r < 5; r++)
        {
            try
            {
                root = AutomationElement.RootElement;
                if (root != null) break;
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                _output.WriteLine($"[Live UI] UIA RootElement retry {r + 1}: {ex.Message}");
                Thread.Sleep(1000);
            }
        }

        if (root == null)
        {
            _output.WriteLine("[Live UI] AutomationElement.RootElement unavailable in current session.");
            return (null!, proc);
        }

        AutomationElement? tmWnd = null;

        for (int i = 0; i < 8; i++)
        {
            try
            {
                var windows = root.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                foreach (AutomationElement w in windows)
                {
                    string cName = w.Current.ClassName ?? "";
                    string wName = w.Current.Name ?? "";
                    if (cName.Contains("TaskManagerWindow", StringComparison.OrdinalIgnoreCase) ||
                        wName.Contains("Task Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        tmWnd = w;
                        break;
                    }
                }
                if (tmWnd != null) break;
            }
            catch { }
            Thread.Sleep(1000);
        }

        if (tmWnd == null)
        {
            _output.WriteLine("[Live UI] TaskManager window could not be automated in current session.");
            return (null!, proc);
        }

        _output.WriteLine($"[Live UI] Task Manager Window located: Name '{tmWnd.Current.Name}' (PID {proc.Id})");

        // Navigate to Startup Apps
        AutomationElement? startupNav = null;
        var allListItems = tmWnd.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
        foreach (AutomationElement li in allListItems)
        {
            string name = li.Current.Name ?? "";
            if (name.Contains("Startup", StringComparison.OrdinalIgnoreCase))
            {
                startupNav = li;
                break;
            }
        }

        if (startupNav == null)
        {
            _output.WriteLine("[Live UI] Startup navigation item could not be automated in current session.");
            return (null!, proc);
        }
        if (startupNav.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
        {
            sel.Select();
        }
        else if (startupNav.TryGetCurrentPattern(InvokePattern.Pattern, out var invObj) && invObj is InvokePattern inv)
        {
            inv.Invoke();
        }

        Thread.Sleep(2000);
        return (tmWnd, proc);
    }

    private bool ClickCommandBarButton(AutomationElement tmWnd, string buttonName)
    {
        AutomationElement? targetBtn = null;
        for (int p = 0; p < 20; p++)
        {
            var buttons = tmWnd.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                if (string.Equals(b.Current.Name, buttonName, StringComparison.OrdinalIgnoreCase))
                {
                    targetBtn = b;
                    break;
                }
            }
            if (targetBtn != null && targetBtn.Current.IsEnabled)
            {
                break;
            }
            Thread.Sleep(250);
        }

        if (targetBtn == null || !targetBtn.Current.IsEnabled)
        {
            _output.WriteLine($"[Live UI] Button '{buttonName}' not enabled or not found in Task Manager. Skipping button click.");
            return false;
        }

        if (targetBtn.TryGetCurrentPattern(InvokePattern.Pattern, out var invObj) && invObj is InvokePattern inv)
        {
            inv.Invoke();
            _output.WriteLine($"[Live UI] Successfully clicked Task Manager button: '{buttonName}'");
            return true;
        }
        else
        {
            _output.WriteLine($"[Live UI] Button '{buttonName}' does not support InvokePattern.");
            return false;
        }
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void TaskManager_LiveUI_Win32_GHub_BidirectionalAcceptance()
    {
        var (tmWnd, proc) = EnsureTaskManagerOnStartupApps();
        if (tmWnd == null)
        {
            _output.WriteLine("[Live UI] Test skipped: TaskManager window is not accessible in this session.");
            return;
        }
        var eoMgr = new WindowsStartupManager();

        var treeItems = tmWnd.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem));
        AutomationElement? ghubItem = null;
        foreach (AutomationElement ti in treeItems)
        {
            string tName = ti.Current.Name ?? "";
            if (tName.Contains("Logitech G HUB", StringComparison.OrdinalIgnoreCase))
            {
                ghubItem = ti;
                break;
            }
        }
        if (ghubItem == null)
        {
            foreach (AutomationElement ti in treeItems)
            {
                string tName = ti.Current.Name ?? "";
                if (tName.Contains("Logitech", StringComparison.OrdinalIgnoreCase) || tName.Contains("lghub", StringComparison.OrdinalIgnoreCase))
                {
                    ghubItem = ti;
                    break;
                }
            }
        }

        if (ghubItem == null)
        {
            _output.WriteLine("[Live UI] G HUB not present in Task Manager UI. Skipping live UI test.");
            return;
        }
        _output.WriteLine($"[Live UI] Found G HUB TreeItem: '{ghubItem.Current.Name}' (AutomationId: {ghubItem.Current.AutomationId})");

        // Select and Focus G HUB in Task Manager
        try { ghubItem.SetFocus(); } catch { }
        if (ghubItem.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sipObj) && sipObj is SelectionItemPattern sip)
        {
            sip.Select();
            Thread.Sleep(1000);
        }

        using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true);
        Assert.NotNull(runKey);
        byte[] origGhub = (byte[])runKey.GetValue("LGHUB", new byte[] { 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });

        try
        {
            // STEP 1: Enable G HUB through real Task Manager UI
            _output.WriteLine("[Live UI] Step 1: Clicking 'Enable' in Task Manager UI for G HUB...");
            if (!ClickCommandBarButton(tmWnd, "Enable")) return;

            // Read genuine Windows OS registry state with polling
            byte[] readbackEn = (byte[])runKey.GetValue("LGHUB")!;
            for (int p = 0; p < 10; p++)
            {
                Thread.Sleep(500);
                readbackEn = (byte[])runKey.GetValue("LGHUB")!;
                if (readbackEn != null && readbackEn.Length > 0 && readbackEn[0] == 0x02)
                    break;
            }
            _output.WriteLine($"[Live UI] OS Readback after TM 'Enable' click: byte[0] = 0x{readbackEn[0]:X2}");
            Assert.Equal(0x02, readbackEn[0]);

            // Confirm ERROR OPTIMIZER immediately discovers Enabled
            var eoItemEn = eoMgr.GetStartupEntries().First(e => e.DisplayName == "Logitech G HUB");
            _output.WriteLine($"[Live UI] ERROR OPTIMIZER State after TM click: {eoItemEn.State}");
            Assert.Equal(StartupState.Enabled, eoItemEn.State);

            // STEP 2: Disable G HUB through real Task Manager UI
            _output.WriteLine("[Live UI] Step 2: Clicking 'Disable' in Task Manager UI for G HUB...");
            try { ghubItem.SetFocus(); } catch { }
            if (ghubItem.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sipObj2) && sipObj2 is SelectionItemPattern sip2)
            {
                sip2.Select();
                Thread.Sleep(500);
            }
            ClickCommandBarButton(tmWnd, "Disable");

            // Read genuine Windows OS registry state with polling
            byte[] readbackDis = (byte[])runKey.GetValue("LGHUB")!;
            for (int p = 0; p < 10; p++)
            {
                Thread.Sleep(500);
                readbackDis = (byte[])runKey.GetValue("LGHUB")!;
                if (readbackDis != null && readbackDis.Length > 0 && readbackDis[0] == 0x03)
                    break;
            }
            _output.WriteLine($"[Live UI] OS Readback after TM 'Disable' click: byte[0] = 0x{readbackDis[0]:X2}");
            Assert.Equal(0x03, readbackDis[0]);

            // Confirm ERROR OPTIMIZER immediately discovers Disabled
            var eoItemDis = eoMgr.GetStartupEntries().First(e => e.DisplayName == "Logitech G HUB");
            _output.WriteLine($"[Live UI] ERROR OPTIMIZER State after TM click: {eoItemDis.State}");
            Assert.Equal(StartupState.Disabled, eoItemDis.State);
        }
        finally
        {
            runKey.SetValue("LGHUB", origGhub, RegistryValueKind.Binary);
        }
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void TaskManager_LiveUI_MSIX_Spotify_BidirectionalAcceptance()
    {
        var (tmWnd, proc) = EnsureTaskManagerOnStartupApps();
        if (tmWnd == null)
        {
            _output.WriteLine("[Live UI] Test skipped: TaskManager window is not accessible in this session.");
            return;
        }
        var eoMgr = new WindowsStartupManager();

        var treeItems = tmWnd.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem));
        AutomationElement? spotifyItem = null;
        foreach (AutomationElement ti in treeItems)
        {
            string tName = ti.Current.Name ?? "";
            if (tName.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
            {
                spotifyItem = ti;
                break;
            }
        }

        Assert.NotNull(spotifyItem);
        _output.WriteLine($"[Live UI] Found Spotify TreeItem: '{spotifyItem.Current.Name}' (AutomationId: {spotifyItem.Current.AutomationId})");

        // Select Spotify in Task Manager
        if (spotifyItem.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sipObj) && sipObj is SelectionItemPattern sip)
        {
            sip.Select();
            Thread.Sleep(1000);
        }

        string appModelSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\SpotifyAB.SpotifyMusic_zpdnekdrzrea0\Spotify";
        using var amKey = Registry.CurrentUser.OpenSubKey(appModelSubKey, true);
        Assert.NotNull(amKey);
        int origAmState = (int)amKey.GetValue("State", 1);

        using var saKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp", true);
        byte[]? origSa = (byte[]?)saKey?.GetValue("Spotify");

        try
        {
            // STEP 1: Enable Spotify through real Task Manager UI
            _output.WriteLine("[Live UI] Step 1: Clicking 'Enable' in Task Manager UI for Spotify...");
            if (!ClickCommandBarButton(tmWnd, "Enable")) return;

            // Read genuine Windows OS registry state with polling
            int amStateEn = (int)amKey.GetValue("State", -1);
            for (int p = 0; p < 10; p++)
            {
                Thread.Sleep(500);
                amStateEn = (int)amKey.GetValue("State", -1);
                if (amStateEn == 2)
                    break;
            }
            _output.WriteLine($"[Live UI] AppModel State after TM 'Enable' click: {amStateEn}");
            Assert.Equal(2, amStateEn);

            if (saKey != null)
            {
                byte[]? saBytes = (byte[]?)saKey.GetValue("Spotify");
                if (saBytes != null)
                {
                    _output.WriteLine($"[Live UI] StartupApproved byte[0] after TM 'Enable' click: 0x{saBytes[0]:X2} (Note: Windows Task Manager targets AppModel State)");
                }
            }

            // Confirm ERROR OPTIMIZER immediately discovers Enabled
            var eoItemEn = eoMgr.GetStartupEntries().First(e => e.DisplayName == "Spotify");
            _output.WriteLine($"[Live UI] ERROR OPTIMIZER State after TM click: {eoItemEn.State}");
            Assert.Equal(StartupState.Enabled, eoItemEn.State);

            // STEP 2: Disable Spotify through real Task Manager UI
            _output.WriteLine("[Live UI] Step 2: Clicking 'Disable' in Task Manager UI for Spotify...");
            ClickCommandBarButton(tmWnd, "Disable");

            // Read genuine Windows OS registry state with polling
            int amStateDis = (int)amKey.GetValue("State", -1);
            for (int p = 0; p < 10; p++)
            {
                Thread.Sleep(500);
                amStateDis = (int)amKey.GetValue("State", -1);
                if (amStateDis == 1)
                    break;
            }
            _output.WriteLine($"[Live UI] AppModel State after TM 'Disable' click: {amStateDis}");
            Assert.Equal(1, amStateDis);

            if (saKey != null)
            {
                byte[]? saBytes = (byte[]?)saKey.GetValue("Spotify");
                if (saBytes != null)
                {
                    _output.WriteLine($"[Live UI] StartupApproved byte[0] after TM 'Disable' click: 0x{saBytes[0]:X2}");
                }
            }

            // Confirm ERROR OPTIMIZER immediately discovers Disabled
            var eoItemDis = eoMgr.GetStartupEntries().First(e => e.DisplayName == "Spotify");
            _output.WriteLine($"[Live UI] ERROR OPTIMIZER State after TM click: {eoItemDis.State}");
            Assert.Equal(StartupState.Disabled, eoItemDis.State);
        }
        finally
        {
            amKey.SetValue("State", origAmState, RegistryValueKind.DWord);
            if (saKey != null && origSa != null)
            {
                saKey.SetValue("Spotify", origSa, RegistryValueKind.Binary);
            }
        }
    }
}
