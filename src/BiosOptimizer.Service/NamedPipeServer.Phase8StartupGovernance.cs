#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service;

public partial class NamedPipeServer
{
    private static readonly JsonSerializerOptions _adaptiveJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private async Task<IpcResponse> GetAdaptiveProcessStatusAsync()
    {
        try
        {
            var status = await AdaptiveProcessManager.Instance.GetStatusAsync().ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(status, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to read AI Process Killer status: {ex.Message}");
        }
    }

    private async Task<IpcResponse> ScanAdaptiveProcessAsync()
    {
        try
        {
            var status = await AdaptiveProcessManager.Instance.ScanAndRefreshAsync().ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(status, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to scan AI Process Killer inventory: {ex.Message}");
        }
    }

    private async Task<IpcResponse> GovernStartupTargetAsync(string? payload)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail("GovernStartupTarget requires { targetId, disable }.");

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string? targetId = root.TryGetProperty("targetId", out var tEl) ? tEl.GetString() : null;
            bool disable = !(root.TryGetProperty("disable", out var dEl) && dEl.ValueKind == JsonValueKind.False);
            string reason = root.TryGetProperty("reason", out var rEl) ? rEl.GetString() ?? "Third-party startup governance" : "Third-party startup governance";

            if (string.IsNullOrWhiteSpace(targetId))
                return Fail("GovernStartupTarget requires non-empty targetId.");

            var r = await AdaptiveProcessManager.Instance.GovernStartupTargetAsync(targetId, disable, reason).ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(new
            {
                success = r.Success,
                operationId = r.OperationId,
                targetId = r.TargetId,
                canonicalCategory = r.CanonicalCategory,
                finalState = r.FinalState,
                errorCode = r.ErrorCode,
                readBackResult = r.ReadBackResult,
                requiresAdmin = r.RequiresAdmin,
                rollbackAvailable = r.RollbackAvailable,
                message = r.Message
            }));
        }
        catch (Exception ex)
        {
            return Fail($"Startup governance error: {ex.Message}");
        }
    }

    private async Task<IpcResponse> EnforceUniversalLifecycleImplAsync()
    {
        try
        {
            var mgr = AdaptiveProcessManager.Instance;
            var (deactivated, terminated, retained, msgs) = await mgr.EnforceUniversalThirdPartyLifecycleAsync().ConfigureAwait(false);
            var sum = mgr.LastExecutionSummary;
            return Ok(JsonSerializer.Serialize(new
            {
                success = true,
                deactivatedServices = deactivated,
                terminatedProcesses = terminated,
                retainedHardware = retained,
                servicesStopped = sum?.StoppedServicesCount ?? 0,
                servicesStartupDisabled = sum?.ServicesStartupDisabledCount ?? 0,
                servicesAlreadyOptimized = sum?.ServicesAlreadyOptimizedCount ?? 0,
                servicesConditionalSkipped = sum?.ServicesConditionalSkippedCount ?? 0,
                servicesProtectedSkipped = sum?.ServicesProtectedSkippedCount ?? 0,
                servicesUnknownSkipped = sum?.ServicesUnknownSkippedCount ?? 0,
                servicesBlocked = sum?.ServicesBlockedCount ?? 0,
                servicesFailed = sum?.ServicesFailedCount ?? 0,
                serviceDiscoveryMs = sum?.ServiceDiscoveryMs ?? 0,
                serviceEligibilityMs = sum?.ServiceEligibilityMs ?? 0,
                serviceRuntimeCleanupMs = sum?.ServiceRuntimeCleanupMs ?? 0,
                serviceStartupOptimizationMs = sum?.ServiceStartupOptimizationMs ?? 0,
                serviceVerificationMs = sum?.ServiceVerificationMs ?? 0,
                batchId = sum?.BatchId ?? string.Empty,
                serviceActions = sum?.ServiceActionDetails ?? new List<ServiceActionExecutionDetail>(),
                messages = msgs
            }, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"Enforce universal lifecycle error: {ex.Message}");
        }
    }

    private async Task<IpcResponse> RestoreAdaptiveProcessAllAsync()
    {
        try
        {
            var (total, restored, messages) = await AdaptiveProcessManager.Instance.RestoreAllConfigurationsAsync().ConfigureAwait(false);
            return Ok(JsonSerializer.Serialize(new { success = true, total, restored, messages }));
        }
        catch (Exception ex)
        {
            return Fail($"Restore all startup/process configurations error: {ex.Message}");
        }
    }

    private async Task<IpcResponse> SetAdaptiveProcessSettingAsync(string? payload)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail("SetAdaptiveProcessSetting requires { action }.");

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
            var mgr = AdaptiveProcessManager.Instance;

            switch (action)
            {
                case "toggle-master":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetManualSessionOverride(enabled);
                    mgr.SetEnabled(enabled);
                    if (enabled && mgr.IsEnabled)
                        BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("ManualActivation");
                    var u = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                    return Ok(JsonSerializer.Serialize(new
                    {
                        success = true,
                        isEnabled = mgr.IsEnabled,
                        preferenceEnabled = u.AiFeatures.ProcessKiller,
                        aiOptimizationEnabled = u.AiOptimizationEnabled,
                        startupPolicyEnabled = u.Policies.ProcessKillerAutoStart
                    }));
                }
                case "toggle-auto-activation":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetAutoActivation(enabled);
                    return Ok(JsonSerializer.Serialize(new { success = true, autoActivationEnabled = enabled }));
                }
                case "toggle-auto-cleanup":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetAutoCleanup(enabled);
                    return Ok(JsonSerializer.Serialize(new { success = true, autoCleanupEnabled = enabled }));
                }
                case "set-grace-period":
                {
                    int seconds = root.TryGetProperty("seconds", out var el) && el.TryGetInt32(out int s) ? s : 10;
                    mgr.SetGracePeriodSeconds(seconds);
                    return Ok(JsonSerializer.Serialize(new { success = true, gracePeriodSeconds = seconds }));
                }
                case "toggle-auto-scan":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetAutoScanEnabled(enabled);
                    return Ok(JsonSerializer.Serialize(new
                    {
                        success = true,
                        autoScanEnabled = mgr.AutoScanEnabled,
                        scanIntervalMinutes = mgr.ScanIntervalMinutes,
                        nextScanUtc = mgr.NextScanUtc,
                    }));
                }
                case "set-scan-interval":
                {
                    if (!root.TryGetProperty("minutes", out var el) ||
                        !el.TryGetInt32(out int minutes) ||
                        minutes < 1 || minutes > 1440)
                    {
                        return Fail("Scan interval must be a whole number between 1 and 1440 minutes (24 hours).");
                    }
                    mgr.SetScanIntervalMinutes(minutes);
                    var snapshot = mgr.GetStatus();
                    return Ok(JsonSerializer.Serialize(new
                    {
                        success = true,
                        isEnabled = snapshot.IsEnabled,
                        isBackgroundEngineRunning = snapshot.IsBackgroundEngineRunning,
                        workerState = snapshot.WorkerState,
                        autoScanEnabled = snapshot.AutoScanEnabled,
                        scanIntervalMinutes = snapshot.ScanIntervalMinutes,
                        lastScanUtc = snapshot.LastScanUtc,
                        nextScanUtc = snapshot.NextScanUtc,
                    }));
                }
                case "exclude-app":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    bool excluded = root.TryGetProperty("excluded", out var exEl) && exEl.GetBoolean();
                    if (string.IsNullOrWhiteSpace(appId)) return Fail("exclude-app requires appId.");
                    mgr.SetApplicationExcluded(appId, excluded);
                    return Ok(JsonSerializer.Serialize(new { success = true, appId, excluded }));
                }
                case "toggle-strict-allowlist":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetStrictAllowlistMode(enabled);
                    return Ok(JsonSerializer.Serialize(new { success = true, strictAllowlistMode = enabled }));
                }
                case "toggle-condition-aware":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetConditionAwareLifecycle(enabled);
                    return Ok(JsonSerializer.Serialize(new { success = true, conditionAwareLifecycle = enabled }));
                }
                case "toggle-keep-hardware-profiles":
                {
                    bool enabled = root.TryGetProperty("enabled", out var el) && el.GetBoolean();
                    mgr.SetKeepHardwareProfilesActive(enabled);
                    return Ok(JsonSerializer.Serialize(new { success = true, keepHardwareProfilesActive = enabled }));
                }
                case "set-feature-active":
                {
                    string feat = root.TryGetProperty("featureName", out var fEl) ? fEl.GetString() ?? string.Empty : string.Empty;
                    bool active = root.TryGetProperty("active", out var actEl) && actEl.GetBoolean();
                    if (string.IsNullOrWhiteSpace(feat)) return Fail("set-feature-active requires featureName.");
                    mgr.SetFeatureActive(feat, active);
                    return Ok(JsonSerializer.Serialize(new { success = true, featureName = feat, active }));
                }
                case "set-autonomous-mode":
                {
                    string modeStr = root.TryGetProperty("mode", out var mEl) ? mEl.GetString() ?? "OBSERVE" : "OBSERVE";
                    if (Enum.TryParse<AutonomousOperationMode>(modeStr, true, out var mode))
                        mgr.SetAutonomousMode(mode);
                    return Ok(JsonSerializer.Serialize(new { success = true, mode = modeStr }));
                }
                case "enforce-allowlist":
                {
                    var (verdicts, terminated, messages) = await mgr.EnforceAllowlistOnlyExecutionAsync().ConfigureAwait(false);
                    return Ok(JsonSerializer.Serialize(new { success = true, evaluatedCount = verdicts.Count, terminated, messages, verdicts }, _adaptiveJsonOptions));
                }
                case "activate-app":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    var (activated, messages) = await mgr.ActivateApplicationComponentsAsync(appId).ConfigureAwait(false);
                    return Ok(JsonSerializer.Serialize(new { success = true, activated, messages }));
                }
                case "cleanup-app":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    var (cleaned, messages) = await mgr.CleanupApplicationComponentsAsync(appId).ConfigureAwait(false);
                    return Ok(JsonSerializer.Serialize(new { success = true, cleaned, messages }));
                }
                case "approve-persistent-mode":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    string userReason = root.TryGetProperty("userReason", out var rEl) ? rEl.GetString() ?? "User approved" : "User approved";
                    var (ok, msg, affected) = await mgr.ApprovePersistentModeAsync(appId, userReason).ConfigureAwait(false);
                    return ok ? Ok(JsonSerializer.Serialize(new { success = true, message = msg, affectedComponents = affected })) : Fail(msg);
                }
                case "revoke-persistent-mode":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    string userReason = root.TryGetProperty("userReason", out var rEl) ? rEl.GetString() ?? "User revoked" : "User revoked";
                    var (ok, msg, affected) = await mgr.RevokePersistentModeAsync(appId, userReason).ConfigureAwait(false);
                    return ok ? Ok(JsonSerializer.Serialize(new { success = true, message = msg, affectedComponents = affected })) : Fail(msg);
                }
                case "explicit-stop":
                {
                    string appId = root.TryGetProperty("appId", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    string comp = root.TryGetProperty("componentName", out var cEl) ? cEl.GetString() ?? string.Empty : string.Empty;
                    string reason = root.TryGetProperty("reason", out var rEl) ? rEl.GetString() ?? "Explicit user stop" : "Explicit user stop";
                    var (ok, msg) = await mgr.ExplicitUserStopComponentAsync(appId, comp, reason).ConfigureAwait(false);
                    return ok ? Ok(JsonSerializer.Serialize(new { success = true, message = msg })) : Fail(msg);
                }
                default:
                    return Fail($"Unknown adaptive process action '{action}'.");
            }
        }
        catch (Exception ex)
        {
            return Fail($"SetAdaptiveProcessSetting error: {ex.Message}");
        }
    }

    private IpcResponse GetAdaptiveProcessSessionsImpl()
    {
        try
        {
            var sessions = AdaptiveProcessManager.Instance.SessionTracker.ActiveSessions;
            return Ok(JsonSerializer.Serialize(sessions, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"GetAdaptiveProcessSessions error: {ex.Message}");
        }
    }

    private IpcResponse GetAdaptiveProcessAuditLogsImpl(string? payload)
    {
        try
        {
            int limit = 50;
            if (!string.IsNullOrWhiteSpace(payload))
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int l))
                    limit = l;
            }
            var logs = AdaptiveProcessManager.Instance.AuditLogger.GetRecentEvents(limit);
            return Ok(JsonSerializer.Serialize(logs, _adaptiveJsonOptions));
        }
        catch (Exception ex)
        {
            return Fail($"GetAdaptiveProcessAuditLogs error: {ex.Message}");
        }
    }
}
