#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.AIProcessKiller;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service;

public partial class NamedPipeServer
{
    private static readonly JsonSerializerOptions _adaptiveJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private Task<IpcResponse> GetAdaptiveProcessStatusAsync()
    {
        try
        {
            var status = AIProcessKillerEngine.Instance.GetStatusSnapshot();
            return Task.FromResult(Ok(JsonSerializer.Serialize(status, _adaptiveJsonOptions)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail($"Failed to read AI Process Killer status: {ex.Message}"));
        }
    }

    private async Task<IpcResponse> ScanAdaptiveProcessAsync()
    {
        try
        {
            await AIProcessKillerEngine.Instance.RunScanOnlyAsync("ManualIpcScan").ConfigureAwait(false);
            var status = AIProcessKillerEngine.Instance.GetStatusSnapshot();
            return Ok(JsonSerializer.Serialize(status, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to scan AI Process Killer inventory: {ex.Message}");
        }
    }

    private Task<IpcResponse> GovernStartupTargetAsync(string? payload)
        => Task.FromResult(Fail("Legacy startup governance route removed in AI Process Killer rebuild."));

    private async Task<IpcResponse> EnforceUniversalLifecycleImplAsync(string? payload = null)
    {
        try
        {
            List<string>? selectedKeys = null;
            if (!string.IsNullOrWhiteSpace(payload))
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("componentKeys", out var keysEl) &&
                    keysEl.ValueKind == JsonValueKind.Array)
                {
                    selectedKeys = keysEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? string.Empty)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToList();
                }
            }

            var cycle = await AIProcessKillerEngine.Instance.RunCycleAsync(
                executeCleanup: true,
                trigger: "ManualCleanup",
                selectedComponentKeys: selectedKeys).ConfigureAwait(false);
            var status = AIProcessKillerEngine.Instance.GetStatusSnapshot();
            return Ok(JsonSerializer.Serialize(new
            {
                success = cycle.Success,
                runId = cycle.RunId,
                cleanedCount = cycle.CleanedCount,
                verifiedCount = cycle.VerifiedCount,
                blockedCount = cycle.BlockedCount,
                failedCount = cycle.FailedCount,
                message = cycle.Message,
                outcomes = cycle.Outcomes,
                status
            }, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"AI Process Killer cleanup execution error: {ex.Message}");
        }
    }

    private async Task<IpcResponse> RestoreAdaptiveProcessAllAsync()
    {
        try
        {
            var (ok, restored, failed, msg) = await AIProcessKillerEngine.Instance.RestoreAllAsync("IpcRestoreAll").ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(new
            {
                success = ok,
                restoredCount = restored,
                failedCount = failed,
                message = msg
            }, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"AI Process Killer restore failed: {ex.Message}");
        }
    }

    private Task<IpcResponse> SetAdaptiveProcessSettingAsync(string? payload)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Task.FromResult(Fail("SetAdaptiveProcessSetting requires { action }."));

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
            var engine = AIProcessKillerEngine.Instance;

            switch (action)
            {
                case "toggle-master":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    engine.SetEnabled(enabled);
                    if (enabled) BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("ManualActivation");
                    return Task.FromResult(Ok(JsonSerializer.Serialize(engine.GetStatusSnapshot(), _adaptiveJsonOptions)));
                }
                case "toggle-startup-monitoring":
                case "toggle-auto-activation":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    engine.SetStartMonitoringOnLogin(enabled);
                    return Task.FromResult(Ok(JsonSerializer.Serialize(engine.GetStatusSnapshot(), _adaptiveJsonOptions)));
                }
                case "set-scan-interval":
                {
                    return Task.FromResult(Fail("AI Process Killer scan interval is fixed at 60 seconds and is not user-configurable."));
                }
                case "policy-sync":
                {
                    var settings = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                    engine.ConfigManager.SyncFromUnifiedSettings(settings);
                    if (!BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("PolicySync"))
                    {
                        bool pkEnabled = settings.AiOptimizationEnabled && settings.AiFeatures.ProcessKiller && settings.Policies.ProcessKiller;
                        engine.SetMasterPaused(!pkEnabled);
                        if (pkEnabled && engine.ConfigManager.IsEffectiveMonitoringEnabled())
                            engine.StartMonitoring();
                    }
                    return Task.FromResult(Ok(JsonSerializer.Serialize(engine.GetStatusSnapshot(), _adaptiveJsonOptions)));
                }
                default:
                    return Task.FromResult(Fail($"Unsupported setting action '{action}'."));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail($"AI Process Killer setting error: {ex.Message}"));
        }
    }

    private IpcResponse GetAdaptiveProcessSessionsImpl()
    {
        try
        {
            var snap = AIProcessKillerEngine.Instance.GetStatusSnapshot();
            return Ok(JsonSerializer.Serialize(snap.ActiveSessions, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to read active application sessions: {ex.Message}");
        }
    }

    private IpcResponse GetAdaptiveProcessAuditLogsImpl(string? payload)
    {
        try
        {
            int limit = 100;
            if (!string.IsNullOrWhiteSpace(payload))
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int l))
                    limit = l;
            }
            var logs = AIProcessKillerEngine.Instance.Logger.GetRecentLogs(limit);
            return Ok(JsonSerializer.Serialize(logs, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to read AI Process Killer logs: {ex.Message}");
        }
    }
}
