using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;
using System;
using System.Threading;

namespace BiosOptimizer.Core.ActionHandlers;

public class SetServiceStartupHandler : IActionHandler
{
    private readonly IServiceManager _serviceManager;
    private readonly ISafetyPolicy _safetyPolicy;
    private readonly IVerificationEngine _verificationEngine;

    public SetServiceStartupHandler(
        IServiceManager serviceManager,
        ISafetyPolicy safetyPolicy,
        IVerificationEngine verificationEngine)
    {
        _serviceManager = serviceManager;
        _safetyPolicy = safetyPolicy;
        _verificationEngine = verificationEngine;
    }

    public string ActionName => "SetServiceStartup";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Target)) return TargetState.NotApplicable;
        if (_safetyPolicy.IsProtectedTarget(entry.Target) || BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsServiceProtected(entry.Target))
            return TargetState.Protected;

        var svcProbe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.ProbeServiceAccess(entry.Target);
        if (!svcProbe.Exists)
            return _serviceManager.GetService(entry.Target) != null ? TargetState.Ready : TargetState.NotAvailable;
        if (svcProbe.RequiresAdmin)
            return TargetState.RequiresAdmin;
        if (svcProbe.PermissionDeniedByAcl || !svcProbe.CanWriteConfig)
            return TargetState.Protected;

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

        if (entry == null || string.IsNullOrWhiteSpace(entry.Target))
        {
            result.Status = ResultStatus.NotApplicable;
            result.Message = "Service target was not specified.";
            return result;
        }

        if (_safetyPolicy.IsProtectedTarget(entry.Target) || BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsServiceProtected(entry.Target))
        {
            result.Status = ResultStatus.Protected;
            result.Message = $"Service '{entry.Target}' is protected by system safety policy.";
            return result;
        }

        var service = _serviceManager.GetService(entry.Target);
        if (service == null)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Service '{entry.Target}' not found on system.";
            return result;
        }

        string targetVal = entry.Value?.ToString() ?? "Manual";
        var currentStartup = _serviceManager.GetStartupType(entry.Target);

        // Pre-apply: check if already optimized
        if (StateNormalizer.IsSatisfied(currentStartup.ToString(), targetVal))
        {
            result.Status = ResultStatus.AlreadyOptimized;
            result.Message = $"Service '{entry.Target}' is already in desired state ({currentStartup}).";
            return result;
        }

        if (!Enum.TryParse<ServiceStartupType>(targetVal, true, out var targetStartup))
        {
            // Map common aliases
            string norm = StateNormalizer.NormalizeServiceState(targetVal);
            targetStartup = norm switch
            {
                "AUTOMATIC" => ServiceStartupType.Automatic,
                "MANUAL"    => ServiceStartupType.Manual,
                "DISABLED"  => ServiceStartupType.Disabled,
                _           => ServiceStartupType.Manual
            };
        }

        var originalStartupType = currentStartup;
        var serviceRunningState = _serviceManager.GetRunningState(entry.Target);

        // Capture before state into Universal Backup Manager and verify SHA-256 integrity before mutating
        var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureServiceTweak(
            entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
            entry.Target,
            currentStartup.ToString(),
            targetVal,
            serviceRunningState.ToString(),
            "SAFE"
        );
        if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
        {
            result.Status = ResultStatus.Failed;
            result.Message = bkErr;
            return result;
        }

        // Apply
        try
        {
            bool success = _serviceManager.SetStartupType(entry.Target, targetStartup);
            if (!success)
            {
                int w32 = (_serviceManager as BiosOptimizer.Core.Implementations.Services.WindowsServiceManager)?.LastWin32Error ?? 0;
                result.Status = w32 == 5 ? ResultStatus.Blocked : ResultStatus.Failed;
                result.Message = w32 == 5
                    ? $"Service update blocked: Access denied (ERROR_ACCESS_DENIED / 0x80070005) modifying '{entry.Target}'."
                    : $"Failed to set startup type for service '{entry.Target}'.";
                return result;
            }
            
            // Enforce running state safely: only stop if service is explicitly Disabled and has no running dependents or protected status
            if (targetStartup == ServiceStartupType.Disabled && service.RunningState == ServiceRunningState.Running)
            {
                bool isProtected = BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsServiceProtected(entry.Target) ||
                                   BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance.IsServiceProtected(entry.Target);

                bool hasActiveDependents = false;
                try
                {
                    using var sc = new System.ServiceProcess.ServiceController(entry.Target);
                    hasActiveDependents = sc.DependentServices.Any(d => d.Status == System.ServiceProcess.ServiceControllerStatus.Running);
                }
                catch { }

                if (!isProtected && !hasActiveDependents)
                {
                    _serviceManager.Stop(entry.Target);
                }
            }
            else if (targetStartup == ServiceStartupType.Automatic && service.RunningState == ServiceRunningState.Stopped)
            {
                _serviceManager.Start(entry.Target);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            result.Status = ResultStatus.Blocked;
            result.Message = $"Service update blocked: Access denied ({ex.Message})";
            return result;
        }
        catch (System.Security.SecurityException ex)
        {
            result.Status = ResultStatus.Blocked;
            result.Message = $"Service update blocked: Security policy ({ex.Message})";
            return result;
        }
        catch (Exception ex)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Service update failed: {ex.Message}";
            return result;
        }

        // Authoritative Verification with bounded retries
        ServiceStartupType newType = ServiceStartupType.Unknown;
        bool isVerified = false;

        for (int i = 0; i < 5; i++)
        {
            if (i > 0) Thread.Sleep(100);
            newType = _serviceManager.GetStartupType(entry.Target);
            if (StateNormalizer.IsSatisfied(newType.ToString(), targetVal))
            {
                isVerified = true;
                break;
            }
        }

        if (!isVerified)
        {
            StateNormalizer.LogReconciliationMismatch(entry.Id, currentStartup.ToString(), targetVal, newType.ToString(), targetVal, "WindowsServiceManager");
            
            // Rollback attempt
            _serviceManager.SetStartupType(entry.Target, originalStartupType);
            result.Status = ResultStatus.Failed;
            result.Message = $"Service verification failed: Expected '{targetVal}', readback was '{newType}'.";
            return result;
        }

        result.Status = ResultStatus.Success;
        result.Message = $"Service '{entry.Target}' startup type successfully set to {newType}.";
        return result;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Target))
            return "Unknown";

        var currentStartup = _serviceManager.GetStartupType(entry.Target);
        if (currentStartup != ServiceStartupType.Unknown)
            return currentStartup.ToString();

        var service = _serviceManager.GetService(entry.Target);
        return service?.StartupType.ToString() ?? "Unknown";
    }
}
