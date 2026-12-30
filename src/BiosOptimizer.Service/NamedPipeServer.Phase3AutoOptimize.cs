#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service;

public partial class NamedPipeServer
{
    private IpcResponse GetAutoOptimizeStateImpl()
    {
        try
        {
            return Ok(JsonSerializer.Serialize(AutoOptimizeEngine.Instance.GetStateSnapshot(), CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Auto Optimize state read failed: {ex.Message}");
        }
    }

    private IpcResponse SaveAutoOptimizeConfigImpl(string? payload)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail("Auto Optimize config payload cannot be empty.");

            var cfg = JsonSerializer.Deserialize<AutoOptimizeConfig>(payload, CamelCaseJsonOptions);
            if (cfg == null)
                return Fail("Invalid Auto Optimize configuration JSON.");

            var sanitizedPreview = AutoOptimizeEngine.SanitizeConfig(cfg);
            if (sanitizedPreview.Enabled && sanitizedPreview.Tasks.Count == 0)
                return Fail("Select at least one maintenance task before enabling Auto Optimize.");

            var saved = AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(sanitizedPreview);
            var us = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
            if (saved.RunOnWindowsStartup && saved.Enabled)
            {
                var tx = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.Instance
                    .ConfigureStartupTransactional(true, us.StartMinimized, us.HostExecutablePath);
                if (!tx.Success)
                {
                    AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat(
                        "BiosOptimizer.Service",
                        active: true,
                        lastError: $"Saved schedule, but Windows startup registration failed: {tx.ErrorMessage ?? tx.Info.DetailMessage}");
                }
            }
            else if (!saved.RunOnWindowsStartup && !us.StartWithWindows)
            {
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.Instance
                    .ConfigureStartupTransactional(false, us.StartMinimized, us.HostExecutablePath);
            }

            return Ok(JsonSerializer.Serialize(AutoOptimizeEngine.Instance.GetStateSnapshot(), CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Auto Optimize save failed: {ex.Message}");
        }
    }

    private async Task<IpcResponse> TriggerAutoOptimizeNowAsync(string? payload, Action<IpcResponse>? progress, CancellationToken ct)
    {
        try
        {
            string trigger = ReadStringPayload(payload, "trigger") ?? "Manual";
            bool recycleConfirmed = ReadBoolPayload(payload, "recycleConfirmed");
            IReadOnlyList<string>? overrideTasks = null;
            var arr = ExtractStringArrayPayload(payload, "tasks");
            if (arr.Count > 0) overrideTasks = arr;

            Action<AutoOptimizeStateSnapshot>? onProg = progress == null
                ? null
                : snap => progress(new IpcResponse
                {
                    Success = true,
                    IsProgress = true,
                    Data = JsonSerializer.Serialize(snap, CamelCaseJsonOptions)
                });

            var entry = await AutoOptimizeEngine.Instance
                .ExecuteAsync(trigger, overrideTasks, recycleConfirmed, ct, onProg)
                .ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(new { entry, state = AutoOptimizeEngine.Instance.GetStateSnapshot() }, CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Auto Optimize execution failed: {ex.Message}");
        }
    }

    private IpcResponse CancelAutoOptimizeRunImpl()
    {
        bool cancelled = AutoOptimizeEngine.Instance.CancelActiveRun();
        return Ok(JsonSerializer.Serialize(new { cancelled, state = AutoOptimizeEngine.Instance.GetStateSnapshot() }, CamelCaseJsonOptions));
    }

    private IpcResponse SetAutoOptimizePausedImpl(string? payload)
    {
        try
        {
            bool paused = ReadBoolPayload(payload, "paused");
            var cfg = AutoOptimizeEngine.Instance.LoadConfig();
            cfg.Paused = paused;
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg);
            return Ok(JsonSerializer.Serialize(AutoOptimizeEngine.Instance.GetStateSnapshot(), CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Pause update failed: {ex.Message}");
        }
    }

    private async Task<IpcResponse> ReportAutoOptimizeLifecycleAsync(string? payload, CancellationToken ct)
    {
        try
        {
            string ev = (ReadStringPayload(payload, "event") ?? string.Empty).Trim().ToLowerInvariant();
            bool gateOpen = false;
            if (ev is "signin" or "startup")
            {
                var settings = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                gateOpen = BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.IsApplicationStartupGateOpen(settings);
                if (gateOpen)
                {
                    string trigger = ev == "signin" ? "WindowsSignIn" : "WindowsStartup";
                    BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn(trigger);
                    BiosOptimizer.Service.Workers.PolicySupervisorWorker.SignalStartupExecutionTrigger(trigger);
                }
            }
            AutoOptimizeStateSnapshot snap = ev switch
            {
                "launch" => await AutoOptimizeEngine.Instance.NotifyAppLaunchAsync(ct).ConfigureAwait(false),
                "signin" or "startup" when gateOpen => await AutoOptimizeEngine.Instance.NotifyAppLaunchAsync(ct).ConfigureAwait(false),
                "exit" => await AutoOptimizeEngine.Instance.NotifyAppExitAsync(ct).ConfigureAwait(false),
                _ => AutoOptimizeEngine.Instance.GetStateSnapshot()
            };
            return Ok(JsonSerializer.Serialize(snap, CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Auto Optimize lifecycle sync failed: {ex.Message}");
        }
    }

    private IpcResponse ClearAutoOptimizeHistoryImpl()
    {
        AutoOptimizeEngine.Instance.ClearHistory();
        return Ok(JsonSerializer.Serialize(AutoOptimizeEngine.Instance.GetStateSnapshot(), CamelCaseJsonOptions));
    }

    private async Task<IpcResponse> ScanAutoOptimizeTasksAsync(CancellationToken ct)
    {
        try
        {
            var tasks = await AutoOptimizeEngine.Instance.ScanTasksAsync(ct).ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(tasks));
        }
        catch (Exception ex)
        {
            return Fail($"Auto Optimize scan failed: {ex.Message}");
        }
    }

    private IpcResponse GetStartupExecutionStatusImpl()
    {
        try
        {
            var report = BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.Instance.GetLastReport()
                         ?? new BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionReport();
            return Ok(JsonSerializer.Serialize(report, CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Startup execution status read failed: {ex.Message}");
        }
    }

    private async Task<IpcResponse> ExecuteStartupMasterWorkflowsAsync(string? payload, CancellationToken ct)
    {
        try
        {
            string trigger = ReadStringPayload(payload, "trigger") ?? "ManualStartupSimulation";
            string? scope = ReadStringPayload(payload, "scope");
            bool forceExecute = !string.IsNullOrWhiteSpace(payload) && payload.Contains("forceExecute", StringComparison.OrdinalIgnoreCase)
                ? ReadBoolPayload(payload, "forceExecute")
                : true;
            var report = await BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.Instance
                .TriggerStartupCycleAsync(trigger, forceExecute, managePowerPlan: true, ct: ct, masterScope: scope)
                .ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(report, CamelCaseJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Startup master workflow execution failed: {ex.Message}");
        }
    }
}
