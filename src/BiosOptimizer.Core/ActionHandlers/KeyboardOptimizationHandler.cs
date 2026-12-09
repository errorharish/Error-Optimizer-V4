using System.Runtime.InteropServices;
using Microsoft.Win32;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

public class KeyboardOptimizationHandler : IActionHandler
{
    public string ActionName => "SetKeyboardOptimization";

    private const string TargetKey = @"Control Panel\Keyboard";
    private const uint SPI_SETKEYBOARDDELAY = 0x0017;
    private const uint SPI_SETKEYBOARDSPEED = 0x000B;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
            "HKCU", TargetKey, "KeyboardDelay", RegistryValueKind.String, allowCreateSubKey: true);
        if (probe.RequiresActiveUserSession || (!probe.KeyExists && !probe.ParentExists))
            return TargetState.NotAvailable;
        if (probe.RequiresAdmin)
            return TargetState.RequiresAdmin;
        if (probe.PermissionDeniedByAcl || !probe.CanWrite)
            return TargetState.Protected;
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        try
        {
            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            bool isSystemSession = probe.IsRunningAsSystem();
            var (k, _, _, openErr) = isSystemSession
                ? BiosOptimizer.Core.Implementations.RegistryTweakEngine.OpenTargetKeyWithPreflight("HKCU", TargetKey, writable: true)
                : (Registry.CurrentUser.CreateSubKey(TargetKey, true), Microsoft.Win32.RegistryView.Registry64, "", "");
            using var key = k;
            if (key != null)
            {
                var prevDelay = key.GetValue("KeyboardDelay")?.ToString() ?? "";
                var prevSpeed = key.GetValue("KeyboardSpeed")?.ToString() ?? "";
                if (prevDelay == "0" && prevSpeed == "31")
                {
                    return new OptimizationResult
                    {
                        Status = ResultStatus.AlreadyOptimized,
                        ItemId = "KeyboardSpeed",
                        DisplayName = "Keyboard Optimization already applied"
                    };
                }

                string? targetSid = isSystemSession ? probe.ResolveActiveUserSid(out _) : null;
                string backupSubKey = !string.IsNullOrWhiteSpace(targetSid)
                    ? $@"HKU\{targetSid}\{TargetKey}"
                    : $@"HKCU\{TargetKey}";

                var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureInputTweak(
                    entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
                    "Keyboard Optimization",
                    backupSubKey,
                    $"Delay={prevDelay},Speed={prevSpeed}",
                    "Delay=0,Speed=31",
                    "SAFE"
                );
                if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
                {
                    return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "KeyboardSpeed", DisplayName = entry.DisplayName, Message = bkErr };
                }

                key.SetValue("KeyboardDelay", "0", RegistryValueKind.String);
                key.SetValue("KeyboardSpeed", "31", RegistryValueKind.String);
                key.Flush();

                var readDelay = key.GetValue("KeyboardDelay")?.ToString();
                var readSpeed = key.GetValue("KeyboardSpeed")?.ToString();
                if (readDelay != "0" || readSpeed != "31")
                {
                    return new OptimizationResult
                    {
                        Status = ResultStatus.Failed,
                        ItemId = "KeyboardSpeed",
                        DisplayName = "Keyboard registry verification failed",
                        Message = $"Registry readback Delay='{readDelay}', Speed='{readSpeed}', expected Delay='0', Speed='31'."
                    };
                }

                if (!isSystemSession && Environment.UserInteractive)
                {
                    bool spiDelay = SystemParametersInfo(SPI_SETKEYBOARDDELAY, 0, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    int errDelay = spiDelay ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    bool spiSpeed = SystemParametersInfo(SPI_SETKEYBOARDSPEED, 31, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    int errSpeed = spiSpeed ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();

                    if (!spiDelay || !spiSpeed)
                    {
                        return new OptimizationResult
                        {
                            Status = ResultStatus.Failed,
                            ItemId = "KeyboardSpeed",
                            DisplayName = "Keyboard SPI activation failed",
                            Message = $"Registry persisted (0, 31) but Win32 SPI failed: SPI_SETKEYBOARDDELAY={spiDelay} (err={errDelay}), SPI_SETKEYBOARDSPEED={spiSpeed} (err={errSpeed})."
                        };
                    }

                    return new OptimizationResult
                    {
                        Status = ResultStatus.Success,
                        ItemId = "KeyboardSpeed",
                        DisplayName = "Optimized Keyboard Delay and Repeat Rate with live User32 application",
                        Message = "Verified KeyboardDelay=0, KeyboardSpeed=31 in registry and live Win32 SPI."
                    };
                }

                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = "KeyboardSpeed",
                    DisplayName = "Optimized Keyboard Delay and Repeat Rate",
                    Message = "Verified KeyboardDelay=0, KeyboardSpeed=31 in user registry."
                };
            }
        }
        catch (Exception ex)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, Message = ex.Message };
        }

        return new OptimizationResult { Status = ResultStatus.Failed, Message = "Could not open or verify key" };
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            var (k, _, _, _) = BiosOptimizer.Core.Implementations.RegistryTweakEngine.IsRunningAsSystem()
                ? BiosOptimizer.Core.Implementations.RegistryTweakEngine.OpenTargetKeyWithPreflight("HKCU", TargetKey, writable: false)
                : (null, Microsoft.Win32.RegistryView.Registry64, "", "");
            using var key = k ?? Registry.CurrentUser.OpenSubKey(TargetKey);
            if (key != null)
            {
                var val = key.GetValue("KeyboardDelay");
                if (val != null) return $"Delay {val}";
            }
        }
        catch { }
        return "Unknown";
    }
}
