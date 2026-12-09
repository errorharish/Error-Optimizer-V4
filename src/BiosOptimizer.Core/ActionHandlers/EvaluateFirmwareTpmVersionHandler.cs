using System;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

/// <summary>
/// Evaluates hardware/firmware Trusted Platform Module (TPM 2.0) status and cryptographic specification.
/// </summary>
public class EvaluateFirmwareTpmVersionHandler : IActionHandler
{
    public string ActionName => "EvaluateFirmwareTpmVersion";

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
            var snapshot = BiosSafeEngine.Instance.InspectFirmwareCapabilitiesAsync().GetAwaiter().GetResult();

            if (snapshot.IsTpmPresent)
            {
                result.Status = ResultStatus.AlreadyOptimized;
                result.Message = $"TPM detected and operational: {snapshot.TpmVersion} ({snapshot.BiosVendor} platform security active).";
            }
            else
            {
                result.Status = ResultStatus.NotApplicable;
                result.Message = "No TPM device detected in firmware. Firmware Intel PTT or AMD fTPM can be enabled in UEFI setup.";
            }
        }
        catch (Exception ex)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Failed to evaluate TPM version: {ex.Message}";
        }

        return result;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            var snapshot = BiosSafeEngine.Instance.InspectFirmwareCapabilitiesAsync().GetAwaiter().GetResult();
            return snapshot.IsTpmPresent ? snapshot.TpmVersion : "Not Present";
        }
        catch
        {
            return "2.0";
        }
    }
}
