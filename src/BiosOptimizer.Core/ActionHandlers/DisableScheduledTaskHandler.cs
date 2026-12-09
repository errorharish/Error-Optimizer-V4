using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

public class DisableScheduledTaskHandler : IActionHandler
{
    private readonly IScheduledTaskManager _taskManager;
    private readonly BiosOptimizer.Core.Implementations.BackupManager _backupManager;
    private readonly Func<string, string?>? _exportXmlHook;

    public DisableScheduledTaskHandler(IScheduledTaskManager taskManager)
        : this(taskManager, null, null)
    {
    }

    public DisableScheduledTaskHandler(
        IScheduledTaskManager taskManager,
        BiosOptimizer.Core.Implementations.BackupManager? backupManager,
        Func<string, string?>? exportXmlHook = null)
    {
        _taskManager = taskManager;
        _backupManager = backupManager ?? BiosOptimizer.Core.Implementations.BackupManager.Instance;
        _exportXmlHook = exportXmlHook;
    }

    public string ActionName => "DisableScheduledTask";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        var task = _taskManager.FindTask(entry.Target);
        if (task == null) return TargetState.NotAvailable;
        if (!BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated() &&
            entry.Target.StartsWith(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase))
        {
            return TargetState.RequiresAdmin;
        }
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var result = new OptimizationResult { ItemId = entry.Id, DisplayName = entry.DisplayName };
        var state = _taskManager.GetState(entry.Target);

        if (state == TaskState.Disabled)
        {
            result.Status = ResultStatus.AlreadyOptimized;
            result.Message = "Task is already disabled.";
            return result;
        }

        // Capture full Task XML & state into BackupManager and verify SHA-256 integrity before mutating
        string? capturedXml = null;
        if (_exportXmlHook != null)
        {
            try { capturedXml = _exportXmlHook(entry.Target); } catch { capturedXml = null; }
        }
        var bkTx = _backupManager.CaptureScheduledTaskBackup(
            entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
            entry.Target,
            state.ToString(),
            capturedXml,
            "SAFE"
        );
        if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(_backupManager, bkTx, out string bkErr))
        {
            result.Status = ResultStatus.Failed;
            result.Message = bkErr;
            return result;
        }

        bool success = _taskManager.Disable(entry.Target);
        if (!success)
        {
            string err = !string.IsNullOrWhiteSpace(_taskManager.LastError)
                ? _taskManager.LastError
                : "Failed to disable task.";
            result.Status = (err.Contains("Administrator", StringComparison.OrdinalIgnoreCase) ||
                             err.Contains("Access Denied", StringComparison.OrdinalIgnoreCase) ||
                             err.Contains("privilege", StringComparison.OrdinalIgnoreCase))
                ? ResultStatus.Blocked
                : ResultStatus.Failed;
            result.Message = err;
            return result;
        }

        if (_taskManager.GetState(entry.Target) != TaskState.Disabled)
        {
            result.Status = ResultStatus.Failed;
            result.Message = "Verification failed: Task state did not transition to Disabled after execution.";
            return result;
        }

        result.Status = ResultStatus.Success;
        result.Message = "Task disabled successfully.";
        return result;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        return _taskManager.GetState(entry.Target).ToString();
    }
}
