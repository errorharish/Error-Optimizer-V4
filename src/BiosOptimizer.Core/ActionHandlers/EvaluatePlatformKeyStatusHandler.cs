using System;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;

namespace BiosOptimizer.Core.ActionHandlers;

/// <summary>
/// Evaluates UEFI Platform Key (PK) deployment state and Secure Boot public key hierarchy.
/// </summary>
public class EvaluatePlatformKeyStatusHandler : IActionHandler
{
    public string ActionName => "EvaluatePlatformKeyStatus";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var result = new OptimizationResult
        {
            ItemId = entry.Id,
            ActionName = ActionName,
            Category = entry.Category,
            DisplayName = entry.DisplayName
        };

        try
        {
            bool isSecureBoot = false;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", false);
                if (key?.GetValue("UEFISecureBootEnabled") is int sbVal)
                {
                    isSecureBoot = (sbVal == 1);
                }
            }
            catch { }

            var snapshot = BiosSafeEngine.Instance.InspectFirmwareCapabilitiesAsync().GetAwaiter().GetResult();
            bool isUefi = snapshot.BootMode == FirmwareBootMode.Uefi;

            if (isSecureBoot)
            {
                result.Status = ResultStatus.AlreadyOptimized;
                result.Message = $"UEFI Platform Key (PK) is enrolled and Secure Boot is actively enforcing key hierarchy.";
            }
            else if (isUefi)
            {
                result.Status = ResultStatus.Success;
                result.Message = $"UEFI Boot Mode confirmed ({snapshot.BiosVendor} {snapshot.BiosVersion}). Platform Key enrollment available in BIOS setup.";
            }
            else
            {
                result.Status = ResultStatus.NotApplicable;
                result.Message = "Legacy BIOS boot mode detected. UEFI Platform Key requires UEFI/GPT environment.";
            }
        }
        catch (Exception ex)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Failed to evaluate Platform Key status: {ex.Message}";
        }

        return result;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", false);
            if (key?.GetValue("UEFISecureBootEnabled") is int sbVal)
            {
                return sbVal == 1 ? "Enrolled (SecureBoot Active)" : "Not Enrolled";
            }
        }
        catch { }
        return "Standard";
    }
}
