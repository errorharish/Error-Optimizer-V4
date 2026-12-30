using System.Runtime.Versioning;
using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.CLI.Adapters;

[SupportedOSPlatform("windows")]
public class WindowsScheduledTaskManager : IScheduledTaskManager
{
    private object? GetTask(string taskPath)
    {
        LastError = null;
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            LastError = "Scheduled task path cannot be empty.";
            return null;
        }

        int lastSlash = taskPath.LastIndexOf('\\');
        if (lastSlash == -1)
        {
            LastError = $"Invalid scheduled task path '{taskPath}'.";
            return null;
        }

        string folderPath = taskPath.Substring(0, lastSlash);
        if (string.IsNullOrEmpty(folderPath)) folderPath = "\\";
        string taskName = taskPath.Substring(lastSlash + 1);

        Type? type = Type.GetTypeFromProgID("Schedule.Service");
        if (type == null)
        {
            LastError = "Windows Task Scheduler COM provider (Schedule.Service) is unavailable.";
            throw new InvalidOperationException(LastError);
        }

        dynamic scheduler;
        try
        {
            scheduler = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("Failed to instantiate Windows Task Scheduler COM provider.");
            scheduler.Connect();
        }
        catch (UnauthorizedAccessException ex)
        {
            LastError = $"Access Denied connecting to Task Scheduler for '{taskPath}': {ex.Message}";
            throw;
        }
        catch (System.Runtime.InteropServices.COMException comEx) when ((uint)comEx.ErrorCode == 0x80070005)
        {
            LastError = $"Access Denied connecting to Task Scheduler for '{taskPath}'.";
            throw new UnauthorizedAccessException(LastError, comEx);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            LastError = $"Task Scheduler provider connection failed: {ex.Message}";
            throw new InvalidOperationException(LastError, ex);
        }

        try
        {
            object folderObj = scheduler.GetFolder(folderPath);
            dynamic folder = folderObj;
            return (object?)folder.GetTask(taskName);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (System.Runtime.InteropServices.COMException comEx)
        {
            uint hr = (uint)comEx.ErrorCode;
            // 0x80070002 = ERROR_FILE_NOT_FOUND, 0x80070003 = ERROR_PATH_NOT_FOUND, 0x8004130A = SCHED_E_TASK_NOT_READY/missing folder
            if (hr == 0x80070002 || hr == 0x80070003 || hr == 0x8004130A)
            {
                return null;
            }
            if (hr == 0x80070005)
            {
                LastError = $"Access Denied querying scheduled task '{taskPath}'.";
                throw new UnauthorizedAccessException(LastError, comEx);
            }
            LastError = $"COM error (0x{hr:X8}) querying scheduled task '{taskPath}': {comEx.Message}";
            throw new InvalidOperationException(LastError, comEx);
        }
        catch (UnauthorizedAccessException ex)
        {
            LastError = $"Access Denied querying scheduled task '{taskPath}': {ex.Message}";
            throw;
        }
    }

    public ScheduledTaskState? FindTask(string taskPath)
    {
        object? rawTask = GetTask(taskPath);
        if (rawTask == null) return null;

        dynamic task = rawTask;
        string name;
        try
        {
            name = (string)task.Name;
        }
        catch
        {
            name = Path.GetFileName(taskPath);
        }

        return new ScheduledTaskState
        {
            TaskPath = taskPath,
            TaskName = name,
            State = GetStateFromTask(rawTask)
        };
    }

    public TaskState GetState(string taskPath)
    {
        object? rawTask = GetTask(taskPath);
        if (rawTask == null) return TaskState.Unknown;
        return GetStateFromTask(rawTask);
    }

    private TaskState GetStateFromTask(object rawTask)
    {
        dynamic task = rawTask;
        int state = (int)task.State;
        // 1 = Disabled, 2 = Queued, 3 = Ready, 4 = Running
        if (state == 1) return TaskState.Disabled;
        if (state == 2 || state == 3 || state == 4) return TaskState.Enabled;
        return TaskState.Unknown;
    }

    public string? LastError { get; private set; }

    public bool Enable(string taskPath)
    {
        LastError = null;
        try
        {
            object? rawTask = GetTask(taskPath);
            if (rawTask == null)
            {
                LastError ??= $"Scheduled task '{taskPath}' not found.";
                return false;
            }
            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"enable task {taskPath}");
            dynamic task = rawTask;
            task.Enabled = true;
            return true;
        }
        catch (System.Runtime.InteropServices.COMException comEx)
        {
            uint hr = (uint)comEx.ErrorCode;
            if (hr == 0x80070005)
            {
                LastError = $"Access Denied: Administrator privileges required to enable scheduled task '{taskPath}'.";
            }
            else
            {
                LastError = $"COM error (0x{hr:X8}) enabling scheduled task '{taskPath}': {comEx.Message}";
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            LastError = $"Access Denied: Administrator privileges required to enable scheduled task '{taskPath}'.";
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"Failed to enable scheduled task '{taskPath}': {ex.Message}";
            return false;
        }
    }

    public bool Disable(string taskPath)
    {
        LastError = null;
        try
        {
            object? rawTask = GetTask(taskPath);
            if (rawTask == null)
            {
                LastError ??= $"Scheduled task '{taskPath}' not found.";
                return false;
            }
            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"disable task {taskPath}");
            dynamic task = rawTask;
            task.Enabled = false;
            return true;
        }
        catch (System.Runtime.InteropServices.COMException comEx)
        {
            uint hr = (uint)comEx.ErrorCode;
            if (hr == 0x80070005)
            {
                LastError = $"Access Denied: Administrator privileges required to disable scheduled task '{taskPath}'.";
            }
            else
            {
                LastError = $"COM error (0x{hr:X8}) disabling scheduled task '{taskPath}': {comEx.Message}";
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            LastError = $"Access Denied: Administrator privileges required to disable scheduled task '{taskPath}'.";
            return false;
        }
        catch (Exception ex)
        {
            LastError = $"Failed to disable scheduled task '{taskPath}': {ex.Message}";
            return false;
        }
    }

    public bool Restore(string taskPath, TaskState originalState)
    {
        if (originalState == TaskState.Enabled) return Enable(taskPath);
        if (originalState == TaskState.Disabled) return Disable(taskPath);
        return false;
    }
}
