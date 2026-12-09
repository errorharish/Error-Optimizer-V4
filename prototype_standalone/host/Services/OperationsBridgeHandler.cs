using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Performance;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Implementations.Services;
using BiosOptimizer.Core.Implementations.Storage;
using BiosOptimizer.Core.Implementations.Tools;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Coordinator;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Backup;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Emulator;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Detection;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Safety;
using BiosOptimizer.CLI.Adapters.Bios;
using BiosOptimizer.CLI.Adapters.Workloads;
using Microsoft.Extensions.DependencyInjection;
using StartupMgr = BiosOptimizer.Core.Implementations.Startup.WindowsStartupManager;
using StartupRegistrar = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar;

namespace ErrorOptimizerPrototypeHost.Services;

/// <summary>
/// Central WebView2 host-to-backend dispatcher bridging the in-process background engine,
/// <c>BiosOptimizer.Core</c>, <c>BiosOptimizer.Detection</c>, <c>BiosOptimizer.Safety</c>, and
/// <c>V4.EmulatorOptimization</c>.
/// </summary>
public sealed class OperationsBridgeHandler : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly Window _ownerWindow;
    private readonly Action<string> _postJson;
    private readonly ServiceIpcClient _ipc;
    private readonly SystemTelemetryService _telemetry;
    private readonly WorkloadMonitorBridge _workload;
    private readonly AdaptiveProcessManagerBridge _adaptiveProcessManager;
    private readonly InputLatencySampler _inputSampler = new();
    private readonly BackupManager _backupManager = new();
    private readonly EmulatorDebloaterService _emulatorDebloater = new();
    private readonly EmulatorPerformanceService _emulatorPerf = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private InstalledApplicationsService? _installedApps;
    private UnifiedDebloatService? _unifiedDebloat;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _disposed;

    public static OperationsBridgeHandler? ActiveInstance { get; private set; }

    public void BroadcastGlobalConfig(UnifiedAppSettings? settings = null, object? autoOptState = null)
    {
        try
        {
            settings ??= UnifiedSettingsStore.LoadSafe();
            autoOptState ??= AutoOptimizeEngine.Instance.GetStateSnapshot();

            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "global-config:changed",
                config = settings,
                autoOptState = autoOptState
            }, JsonOptions);

            _postJson(payload);

            var settingsPayload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "settings:changed",
                settings = settings
            }, JsonOptions);
            _postJson(settingsPayload);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BROADCAST CONFIG ERROR] {ex.Message}");
        }
    }

    public void NavigateToPage(string pageSlug)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "navigate:to",
                page = pageSlug
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    public OperationsBridgeHandler(Window ownerWindow, Action<string> postJson)
    {
        _ownerWindow = ownerWindow;
        _postJson = postJson;
        _ipc = new ServiceIpcClient();
        _telemetry = new SystemTelemetryService(_ipc, postJson);
        _workload = new WorkloadMonitorBridge(ownerWindow, postJson);
        _adaptiveProcessManager = new AdaptiveProcessManagerBridge(ownerWindow, postJson);
        _adaptiveProcessManager.Start();
        ActiveInstance = this;
    }

    public bool CanHandleWindowlessAction(string action) =>
        action.Equals("window:open-external", StringComparison.OrdinalIgnoreCase) ||
        !action.StartsWith("window:", StringComparison.OrdinalIgnoreCase);

    public async Task HandleMessageAsync(string rawJson)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rawJson))
            return;

        string? requestId = null;
        string? action = null;
        JsonElement root;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            root = doc.RootElement.Clone();

            if (!root.TryGetProperty("action", out var actionProp) || actionProp.ValueKind != JsonValueKind.String)
                return;

            action = actionProp.GetString();
            if (string.IsNullOrWhiteSpace(action))
                return;

            if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                requestId = idProp.GetString();
        }
        catch (JsonException)
        {
            return;
        }

        CancellationToken ct = _lifetimeCts.Token;

        try
        {
            switch (action)
            {
                // ── Fire-and-forget subscriptions ──
                case "telemetry:subscribe":
                {
                    int? interval = root.TryGetProperty("intervalMs", out var intEl) && intEl.TryGetInt32(out int ms)
                        ? ms
                        : null;
                    bool setInterval = root.TryGetProperty("setInterval", out var siEl) &&
                                       (siEl.ValueKind == JsonValueKind.True || siEl.ValueKind == JsonValueKind.False) &&
                                       siEl.GetBoolean();
                    _telemetry.Subscribe(interval, setInterval);
                    return;
                }
                case "telemetry:unsubscribe":
                    _telemetry.Unsubscribe();
                    return;

                // ── Core WebView2 adapter contracts (exact schemas) ──
                case "host:handshake":
                    await ReplyServiceHealthAsync(requestId ?? string.Empty, ct).ConfigureAwait(false);
                    return;

                case "service:health":
                    await ReplyServiceHealthAsync(requestId ?? string.Empty, ct).ConfigureAwait(false);
                    return;

                case "service:status":
                {
                    var statusPayload = await BuildHostHandshakePayloadAsync(ct).ConfigureAwait(false);
                    ReplyOk(requestId, statusPayload);
                    return;
                }

                case "service:connect":
                case "service:reconnect":
                {
                    var snap = await _ipc.CheckHealthAsync(ct).ConfigureAwait(false);
                    string diag = snap.Message;
                    if (!snap.Healthy)
                    {
                        bool started = ServiceIpcClient.TryStartService(out diag);
                        if (started)
                        {
                            for (int attempt = 0; attempt < 14 && !ct.IsCancellationRequested; attempt++)
                            {
                                await Task.Delay(250, ct).ConfigureAwait(false);
                                snap = await _ipc.CheckHealthAsync(ct).ConfigureAwait(false);
                                if (snap.Healthy) break;
                            }
                        }
                    }
                    var statusPayload = await BuildHostHandshakePayloadAsync(ct, diag).ConfigureAwait(false);
                    ReplyOk(requestId, statusPayload);
                    return;
                }

                case "service:capabilities":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.GetCapabilities, null, 3000, ct).ConfigureAwait(false);
                    var hostPayload = await BuildHostHandshakePayloadAsync(ct).ConfigureAwait(false);
                    if (outcome.PipeReachable && outcome.Response.Success && !string.IsNullOrWhiteSpace(outcome.Response.Data))
                    {
                        ReplyOk(requestId, new
                        {
                            host = hostPayload,
                            serviceCapabilities = TryParseRawJsonOrString(outcome.Response.Data)
                        });
                    }
                    else
                    {
                        ReplyOk(requestId, hostPayload);
                    }
                    return;
                }

                case "system:scan":
                {
                    string scanId = requestId ?? $"scan-{Guid.NewGuid():N}";
                    var reply = await _telemetry.BuildScanReplyAsync(scanId, ct).ConfigureAwait(false);
                    _postJson(JsonSerializer.Serialize(reply, JsonOptions));
                    return;
                }

                // ── Workload Optimization live bridge ──
                case "workload:monitor-start":
                    _workload.StartMonitor();
                    ReplyOk(requestId, new { started = true });
                    return;

                case "workload:discover":
                {
                    var items = await _workload.DiscoverInstalledAsync(ct).ConfigureAwait(false);
                    ReplyOk(requestId, items);
                    return;
                }

                case "workload:pick-exe":
                {
                    string? path = await _workload.PickExecutableAsync().ConfigureAwait(false);
                    ReplyOk(requestId, path);
                    return;
                }

                case "workload:launch":
                {
                    string? path = GetPayloadString(root, "path");
                    var (ok, pid, error) = await _workload.LaunchAsync(path).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, new { pid });
                    else ReplyError(requestId, error ?? "Failed to launch workload.");
                    return;
                }

                case "workload:apply":
                {
                    if (!TryGetPayload(root, out var payload) ||
                        !payload.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid) ||
                        !payload.TryGetProperty("plan", out var planEl))
                    {
                        ReplyError(requestId, "workload:apply requires payload { pid, plan }.");
                        return;
                    }

                    var (ok, applied, error) = await _workload.ApplyPlanAsync(pid, planEl).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, new { applied });
                    else ReplyError(requestId, error ?? "Failed to apply workload optimization.");
                    return;
                }

                case "workload:focus":
                {
                    if (!TryGetPayload(root, out var payload) ||
                        !payload.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid))
                    {
                        ReplyError(requestId, "workload:focus requires payload { pid }.");
                        return;
                    }

                    var (ok, error) = await _workload.FocusProcessAsync(pid).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, new { focused = true });
                    else ReplyError(requestId, error ?? "Unable to focus process window.");
                    return;
                }

                case "workload:revert":
                {
                    if (!TryGetPayload(root, out var payload) ||
                        !payload.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid))
                    {
                        ReplyError(requestId, "workload:revert requires payload { pid }.");
                        return;
                    }

                    var (ok, error) = await _workload.RevertProcessAsync(pid).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, new { reverted = true });
                    else ReplyError(requestId, error ?? "Unable to revert workload optimization.");
                    return;
                }

                // ── AI Process Killer / Global Startup Governance routes (Service IPC first, direct fallback if offline) ──
                case "ai-process-killer:get-status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessStatus,
                        null,
                        async () => (object)await _adaptiveProcessManager.GetStatusAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanAdaptiveProcess,
                        null,
                        async () => (object)await _adaptiveProcessManager.ScanAndRefreshAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:toggle-master":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "toggle-master", enabled }),
                            () =>
                            {
                                _adaptiveProcessManager.SetManualSessionOverride(enabled);
                                _adaptiveProcessManager.SetEnabled(enabled);
                                if (enabled && _adaptiveProcessManager.IsEnabled)
                                    BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("ManualActivation");
                                var u = UnifiedSettingsStore.LoadSafe();
                                var snap = _adaptiveProcessManager.GetStatus();
                                return Task.FromResult<object>(new
                                {
                                    success = true,
                                    isEnabled = snap.IsEnabled,
                                    isBackgroundEngineRunning = snap.IsBackgroundEngineRunning,
                                    workerState = snap.WorkerState,
                                    preferenceEnabled = u.AiFeatures.ProcessKiller,
                                    aiOptimizationEnabled = u.AiOptimizationEnabled,
                                    autoScanEnabled = snap.AutoScanEnabled,
                                    scanIntervalMinutes = snap.ScanIntervalMinutes,
                                    lastScanUtc = snap.LastScanUtc,
                                    nextScanUtc = snap.NextScanUtc,
                                });
                            },
                            ct).ConfigureAwait(false);
                        await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "ai-process-killer:toggle-auto-activation":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-auto-activation", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetAutoActivation(enabled);
                            return Task.FromResult<object>(new { success = true, autoActivationEnabled = enabled });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:toggle-auto-cleanup":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-auto-cleanup", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetAutoCleanup(enabled);
                            return Task.FromResult<object>(new { success = true, autoCleanupEnabled = enabled });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:set-grace-period":
                {
                    int seconds = TryGetPayload(root, out var payload) &&
                                  payload.TryGetProperty("seconds", out var el) &&
                                  el.TryGetInt32(out int s) ? s : 10;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "set-grace-period", seconds }),
                        () =>
                        {
                            _adaptiveProcessManager.SetGracePeriod(seconds);
                            return Task.FromResult<object>(new { success = true, gracePeriodSeconds = seconds });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:toggle-auto-scan":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-auto-scan", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetAutoScanEnabled(enabled);
                            var snapshot = _adaptiveProcessManager.GetStatus();
                            return Task.FromResult<object>(new
                            {
                                success = true,
                                autoScanEnabled = snapshot.AutoScanEnabled,
                                scanIntervalMinutes = snapshot.ScanIntervalMinutes,
                                nextScanUtc = snapshot.NextScanUtc,
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:set-scan-interval":
                {
                    if (!TryGetPayload(root, out var payload) ||
                        !payload.TryGetProperty("minutes", out var el) ||
                        !el.TryGetInt32(out int minutes) ||
                        minutes < 1 || minutes > 1440)
                    {
                        ReplyError(requestId, "Scan interval must be a whole number between 1 and 1440 minutes (24 hours).");
                        return;
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "set-scan-interval", minutes }),
                        () =>
                        {
                            _adaptiveProcessManager.SetScanIntervalMinutes(minutes);
                            var snapshot = _adaptiveProcessManager.GetStatus();
                            return Task.FromResult<object>(new
                            {
                                success = true,
                                isEnabled = snapshot.IsEnabled,
                                isBackgroundEngineRunning = snapshot.IsBackgroundEngineRunning,
                                workerState = snapshot.WorkerState,
                                autoScanEnabled = snapshot.AutoScanEnabled,
                                scanIntervalMinutes = snapshot.ScanIntervalMinutes,
                                lastScanUtc = snapshot.LastScanUtc,
                                nextScanUtc = snapshot.NextScanUtc,
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:exclude-app":
                {
                    if (TryGetPayload(root, out var payload) &&
                        payload.TryGetProperty("appId", out var idEl) &&
                        payload.TryGetProperty("excluded", out var exEl))
                    {
                        string appId = idEl.GetString() ?? "";
                        bool excluded = exEl.GetBoolean();
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "exclude-app", appId, excluded }),
                            () =>
                            {
                                _adaptiveProcessManager.SetApplicationExcluded(appId, excluded);
                                return Task.FromResult<object>(new { success = true, appId, excluded });
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:exclude-app requires { appId, excluded }.");
                    }
                    return;
                }

                case "ai-process-killer:activate-app":
                {
                    string? appId = GetPayloadString(root, "appId");
                    if (!string.IsNullOrEmpty(appId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "activate-app", appId }),
                            async () =>
                            {
                                var (activated, messages) = await _adaptiveProcessManager.ActivateAppAsync(appId).ConfigureAwait(false);
                                return new { success = true, activated, messages };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:activate-app requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:cleanup-app":
                {
                    string? appId = GetPayloadString(root, "appId");
                    if (!string.IsNullOrEmpty(appId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "cleanup-app", appId }),
                            async () =>
                            {
                                var (cleaned, messages) = await _adaptiveProcessManager.CleanupAppAsync(appId).ConfigureAwait(false);
                                return new { success = true, cleaned, messages };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:cleanup-app requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:restore-all":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreAdaptiveProcessAll,
                        null,
                        async () =>
                        {
                            var (total, restored, messages) = await _adaptiveProcessManager.RestoreAllAsync().ConfigureAwait(false);
                            return new { success = true, total, restored, messages };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:enforce-default-inactive":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EnforceUniversalLifecycle,
                        null,
                        async () =>
                        {
                            var (deactivated, messages) = await _adaptiveProcessManager.EnforceDefaultInactiveAsync().ConfigureAwait(false);
                            return new { success = true, deactivated, messages };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:toggle-strict-allowlist":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-strict-allowlist", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetStrictAllowlistMode(enabled);
                            return Task.FromResult<object>(new { success = true, strictAllowlistMode = enabled });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:toggle-condition-aware":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-condition-aware", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetConditionAwareLifecycle(enabled);
                            return Task.FromResult<object>(new { success = true, conditionAwareLifecycle = enabled });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:toggle-keep-hardware-profiles":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-keep-hardware-profiles", enabled }),
                        () =>
                        {
                            _adaptiveProcessManager.SetKeepHardwareProfilesActive(enabled);
                            return Task.FromResult<object>(new { success = true, keepHardwareProfilesActive = enabled });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:set-feature-active":
                {
                    string? feat = GetPayloadString(root, "featureName");
                    bool active = TryGetPayload(root, out var payload) &&
                                  payload.TryGetProperty("active", out var el) &&
                                  el.GetBoolean();
                    if (!string.IsNullOrEmpty(feat))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "set-feature-active", featureName = feat, active }),
                            () =>
                            {
                                _adaptiveProcessManager.SetFeatureActive(feat, active);
                                return Task.FromResult<object>(new { success = true, featureName = feat, active });
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:set-feature-active requires { featureName, active }.");
                    }
                    return;
                }

                case "ai-process-killer:enforce-allowlist":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "enforce-allowlist" }),
                        async () =>
                        {
                            var (verdicts, terminated, messages) = await _adaptiveProcessManager.EnforceAllowlistAsync().ConfigureAwait(false);
                            return new { success = true, evaluatedCount = verdicts.Count, terminated, messages, verdicts };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:launch-app":
                {
                    string? appId = GetPayloadString(root, "appId");
                    string? args = GetPayloadString(root, "arguments");
                    if (!string.IsNullOrEmpty(appId))
                    {
                        try
                        {
                            await _ipc.SendDetailedAsync(
                                IpcMessageType.SetAdaptiveProcessSetting,
                                JsonSerializer.Serialize(new { action = "activate-app", appId }),
                                timeoutMsOverride: 8000,
                                ct: ct).ConfigureAwait(false);
                        }
                        catch { }
                        var result = await _adaptiveProcessManager.LaunchAppWithDependenciesAsync(appId, args).ConfigureAwait(false);
                        ReplyOk(requestId, result);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:launch-app requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:run-maintenance":
                {
                    string? appId = GetPayloadString(root, "appId");
                    string? componentName = GetPayloadString(root, "componentName");
                    if (!string.IsNullOrEmpty(appId) && !string.IsNullOrEmpty(componentName))
                    {
                        var (ok, msg) = await _adaptiveProcessManager.RunMaintenanceAsync(appId, componentName).ConfigureAwait(false);
                        if (!ok) ReplyError(requestId, string.IsNullOrWhiteSpace(msg) ? "Maintenance action failed." : msg);
                        else ReplyOk(requestId, new { success = true, message = msg });
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:run-maintenance requires { appId, componentName }.");
                    }
                    return;
                }

                case "ai-process-killer:explain-persistent-mode":
                {
                    string? appId = GetPayloadString(root, "appId");
                    if (!string.IsNullOrEmpty(appId))
                    {
                        var explanation = _adaptiveProcessManager.ExplainPersistentMode(appId);
                        ReplyOk(requestId, explanation);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:explain-persistent-mode requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:approve-persistent-mode":
                {
                    string? appId = GetPayloadString(root, "appId");
                    string userReason = GetPayloadString(root, "userReason") ?? "User approved peripheral background execution";
                    if (!string.IsNullOrEmpty(appId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "approve-persistent-mode", appId, userReason }),
                            async () =>
                            {
                                var (ok, msg, affected) = await _adaptiveProcessManager.ApprovePersistentModeAsync(appId, userReason).ConfigureAwait(false);
                                if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "Failed to approve persistent mode." : msg);
                                return new { success = true, message = msg, affectedComponents = affected };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:approve-persistent-mode requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:revoke-persistent-mode":
                {
                    string? appId = GetPayloadString(root, "appId");
                    string userReason = GetPayloadString(root, "userReason") ?? "User revoked peripheral background execution";
                    if (!string.IsNullOrEmpty(appId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "revoke-persistent-mode", appId, userReason }),
                            async () =>
                            {
                                var (ok, msg, affected) = await _adaptiveProcessManager.RevokePersistentModeAsync(appId, userReason).ConfigureAwait(false);
                                if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "Failed to revoke persistent mode." : msg);
                                return new { success = true, message = msg, affectedComponents = affected };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:revoke-persistent-mode requires { appId }.");
                    }
                    return;
                }

                case "ai-process-killer:get-process-intelligence":
                case "ai-process-killer:process-intelligence":
                {
                    var snapshot = await _adaptiveProcessManager.GetProcessIntelligenceSnapshotAsync().ConfigureAwait(false);
                    ReplyOk(requestId, snapshot);
                    return;
                }

                case "ai-process-killer:get-sessions":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessSessions,
                        null,
                        () => Task.FromResult<object>(_adaptiveProcessManager.SessionTracker.ActiveSessions),
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:enforce-universal-lifecycle":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EnforceUniversalLifecycle,
                        null,
                        async () =>
                        {
                            var (deactivated, terminated, retained, msgs) = await _adaptiveProcessManager.EnforceUniversalThirdPartyLifecycleAsync().ConfigureAwait(false);
                            var sum = _adaptiveProcessManager.LastExecutionSummary;
                            return new
                            {
                                DeactivatedServices = deactivated,
                                TerminatedProcesses = terminated,
                                RetainedHardware = retained,
                                ServicesStopped = sum?.StoppedServicesCount ?? 0,
                                ServicesStartupDisabled = sum?.ServicesStartupDisabledCount ?? 0,
                                ServicesAlreadyOptimized = sum?.ServicesAlreadyOptimizedCount ?? 0,
                                ServicesConditionalSkipped = sum?.ServicesConditionalSkippedCount ?? 0,
                                ServicesProtectedSkipped = sum?.ServicesProtectedSkippedCount ?? 0,
                                ServicesUnknownSkipped = sum?.ServicesUnknownSkippedCount ?? 0,
                                ServicesBlocked = sum?.ServicesBlockedCount ?? 0,
                                ServicesFailed = sum?.ServicesFailedCount ?? 0,
                                BatchId = sum?.BatchId ?? string.Empty,
                                ServiceActions = sum?.ServiceActionDetails ?? new List<BiosOptimizer.Core.V4.AdaptiveProcess.ServiceActionExecutionDetail>(),
                                Messages = msgs
                            };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:set-autonomous-mode":
                {
                    string modeStr = GetPayloadString(root, "mode") ?? "OBSERVE";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "set-autonomous-mode", mode = modeStr }),
                        () =>
                        {
                            _adaptiveProcessManager.SetAutonomousMode(modeStr);
                            return Task.FromResult<object>(new { success = true, mode = modeStr });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:get-audit-logs":
                {
                    int limit = 50;
                    if (TryGetPayload(root, out var p) && p.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int l))
                    {
                        limit = l;
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessAuditLogs,
                        JsonSerializer.Serialize(new { limit }),
                        () => Task.FromResult<object>(_adaptiveProcessManager.AuditLogger.GetRecentEvents(limit)),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:explicit-stop":
                {
                    string? appId = GetPayloadString(root, "appId");
                    string? componentName = GetPayloadString(root, "componentName");
                    string reason = GetPayloadString(root, "reason") ?? "Explicit user stop";
                    if (!string.IsNullOrEmpty(appId) && !string.IsNullOrEmpty(componentName))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetAdaptiveProcessSetting,
                            JsonSerializer.Serialize(new { action = "explicit-stop", appId, componentName, reason }),
                            async () =>
                            {
                                var (ok, msg) = await _adaptiveProcessManager.ExplicitUserStopComponentAsync(appId, componentName, reason).ConfigureAwait(false);
                                if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "Failed to stop background component." : msg);
                                return new { success = true, message = msg };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:explicit-stop requires { appId, componentName }.");
                    }
                    return;
                }

                case "ai-process-killer:govern-startup":
                {
                    string? targetId = GetPayloadString(root, "targetId");
                    bool disable = !(TryGetPayload(root, out var pEl) && pEl.TryGetProperty("disable", out var dEl) && dEl.ValueKind == JsonValueKind.False);
                    string reason = GetPayloadString(root, "reason") ?? "Third-party startup governance";
                    if (!string.IsNullOrEmpty(targetId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.GovernStartupTarget,
                            JsonSerializer.Serialize(new { targetId, disable, reason }),
                            async () =>
                            {
                                var r = await _adaptiveProcessManager.GovernStartupTargetAsync(targetId, disable, reason).ConfigureAwait(false);
                                return new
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
                                };
                            },
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ReplyError(requestId, "ai-process-killer:govern-startup requires { targetId, disable }.");
                    }
                    return;
                }

                // ── Typed IPC-first + Direct Core/V4 routes for all V3 & V4 modules ──
                case "system:info":
                {
                    var sysInfo = await Task.Run(() => BuildStructuredSystemInfoPayload(), ct).ConfigureAwait(false);
                    ReplyOk(requestId, sysInfo);
                    return;
                }

                case "system:health":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EvaluateSystemHealth,
                        null,
                        async () => (object)await new SystemHealthEngine().EvaluateSystemHealthAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "oneclick:discover":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DiscoverOneClick,
                        null,
                        async () => (object)await new OneClickOptimizationEngine().DiscoverPlanAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "oneclick:execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"selectedIds\":[]}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExecuteOneClick,
                        rawPayload,
                        async () =>
                        {
                            var selectedIds = ReadStringArray(root, "selectedIds");
                            string? runId = GetPayloadString(root, "runId");
                            bool hasExplicitSelection = !string.IsNullOrWhiteSpace(rawPayload) && rawPayload.Contains("\"selectedIds\"", StringComparison.OrdinalIgnoreCase);
                            var engine = new OneClickOptimizationEngine();
                            var plan = await engine.DiscoverPlanAsync(ct).ConfigureAwait(false);
                            OneClickOptimizationEngine.ApplyRequestedSelection(plan, selectedIds, hasExplicitSelection);
                            var progressAdapter = new BiosOptimizer.Core.Models.SynchronousProgress<OneClickProgressReport>(EmitOneClickProgress);
                            return (object)await engine.ExecutePlanAsync(plan, progressAdapter, ct, runId).ConfigureAwait(false);
                        },
                        ct,
                        onServiceProgress: EmitOneClickProgressFromIpc).ConfigureAwait(false);
                    return;
                }

                case "oneclick:status":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetOneClickStatus,
                        rawPayload,
                        () =>
                        {
                            string? runId = GetPayloadString(root, "runId");
                            object snap = OneClickExecutionTracker.GetSnapshot(runId)
                                ?? (object)new { isRunning = false, isCompleted = false, runId = runId ?? string.Empty };
                            return Task.FromResult(snap);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tier:scan":
                {
                    string tierId = ProfileRepository.NormalizeProfileId(GetPayloadString(root, "tier") ?? GetPayloadString(root, "tierId") ?? "Normal");
                    if (tierId is "Normal" or "Pro" or "Ultimate" or "MaximumPerformance" or "Apex")
                    {
                        var opts = new ApexExecutionOptions { Profile = tierId, WorkloadFocus = "Universal" };
                        string ipcPayload = JsonSerializer.Serialize(opts, JsonOptions);
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.ApexPlan,
                            ipcPayload,
                            async () => (object)await ApexOptimizationEngine.Instance.PlanAsync(opts).ConfigureAwait(false),
                            ct).ConfigureAwait(false);
                        return;
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.PreviewTier,
                        tierId,
                        () =>
                        {
                            var uEngine = CreateUniversalEligibilityEngine();
                            return Task.FromResult<object>(uEngine.EvaluateTierProfile(tierId));
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tier:execute":
                {
                    string tierId = ProfileRepository.NormalizeProfileId(GetPayloadString(root, "tierId") ?? GetPayloadString(root, "tier") ?? "Normal");
                    var selected = ReadStringArray(root, "selectedItemIds");
                    if (tierId is "Normal" or "Pro" or "Ultimate" or "MaximumPerformance" or "Apex")
                    {
                        var opts = new ApexExecutionOptions
                        {
                            Profile = tierId,
                            WorkloadFocus = "Universal",
                            IsCustomSelection = selected.Count > 0,
                            SelectedCandidateIds = selected.Count > 0 ? selected : null
                        };
                        string ipcPayload = JsonSerializer.Serialize(opts, JsonOptions);
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.ApexExecute,
                            ipcPayload,
                            async () => (object)await ApexOptimizationEngine.Instance.ExecuteAsync(opts, ct, null, EmitApexProgress).ConfigureAwait(false),
                            ct,
                            onServiceProgress: EmitApexProgressFromIpc).ConfigureAwait(false);
                        return;
                    }
                    string rawPayload = JsonSerializer.Serialize(new { tierId, selectedItemIds = selected });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyTier,
                        rawPayload,
                        async () =>
                        {
                            HashSet<string>? allowed = selected.Count > 0
                                ? new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase)
                                : null;
                            var uEngine = CreateUniversalEligibilityEngine();
                            var results = await uEngine.ExecutePlanAsync(tierId, allowed, dryRun: false, ct).ConfigureAwait(false);
                            return (object)results;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tier:debloat-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetDebloatItems,
                        null,
                        async () => (object)await new DebloatEngine(_backupManager).DiscoverInstalledPackagesAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "tier:debloat-execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"selectedIds\":[]}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyDebloatItems,
                        rawPayload,
                        async () =>
                        {
                            var ids = ReadStringArray(root, "selectedIds");
                            return (object)await new DebloatEngine(_backupManager).RemoveSelectedPackagesAsync(ids, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tier:debloat-get-blocklist":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetDebloatBlocklist,
                        null,
                        () => Task.FromResult<object>(new { blockedIds = DebloatBlocklistStore.LoadBlockedIds() }),
                        ct).ConfigureAwait(false);
                    return;

                case "tier:debloat-save-blocklist":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"blockedIds\":[]}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SaveDebloatBlocklist,
                        rawPayload,
                        () =>
                        {
                            var ids = ReadStringArray(root, "blockedIds");
                            if (ids.Count == 0) ids = ReadStringArray(root, "ids");
                            var saved = DebloatBlocklistStore.SaveBlockedIds(ids);
                            return Task.FromResult<object>(new { success = true, blockedIds = saved, count = saved.Count });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "debloat:unified-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatGetUnifiedCatalog,
                        null,
                        () => Task.FromResult<object>(ResolveUnifiedDebloatService().RefreshAndGetUnifiedCatalog()),
                        ct).ConfigureAwait(false);
                    return;

                case "debloat:unified-execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatExecuteUnified,
                        ipcPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<UnifiedDebloatExecuteRequest>(ipcPayload, JsonOptions) ?? new UnifiedDebloatExecuteRequest();
                            return (object)await ResolveUnifiedDebloatService().ExecuteUnifiedAsync(
                                req,
                                EmitDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct,
                        onServiceProgress: EmitDebloatProgressFromIpc).ConfigureAwait(false);
                    return;
                }

                case "debloat:apps-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatGetInstalledApps,
                        null,
                        async () => (object)await ResolveInstalledAppsService().ScanInstalledApplicationsAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "debloat:apps-uninstall":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatUninstallApps,
                        ipcPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<UninstallAppsRequest>(ipcPayload, JsonOptions) ?? new UninstallAppsRequest();
                            return (object)await ResolveInstalledAppsService().UninstallApplicationsAsync(
                                req,
                                EmitDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct,
                        onServiceProgress: EmitDebloatProgressFromIpc).ConfigureAwait(false);
                    return;
                }

                case "debloat:history":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatGetHistory,
                        null,
                        () => Task.FromResult<object>(new DebloatHistoryResponse
                        {
                            Success = true,
                            Entries = ResolveInstalledAppsService().GetHistorySnapshot().ToList()
                        }),
                        ct).ConfigureAwait(false);
                    return;

                case "debloat:wu-status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatGetWindowsUpdateStatus,
                        null,
                        () => Task.FromResult<object>(
                            BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus()),
                        ct).ConfigureAwait(false);
                    return;

                case "debloat:wu-disable":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatDisableWindowsUpdate,
                        ipcPayload,
                        () => Task.Run<object>(() =>
                        {
                            var req = JsonSerializer.Deserialize<WindowsUpdateControlRequestDto>(ipcPayload, JsonOptions) ?? new WindowsUpdateControlRequestDto();
                            var res = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ExecuteDebloatDisable(req);
                            if (res.Success || res.Outcome == "ALREADY_OPTIMIZED")
                            {
                                ResolveInstalledAppsService().RecordHistory(new DebloatHistoryEntryDto
                                {
                                    Kind = "WindowsUpdateControl",
                                    TargetId = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId,
                                    Title = "Disable Windows Automatic Updates (Persistent Control)",
                                    Mechanism = "WindowsUpdateControlCoordinator (Policy + SCM + Tasks + SoftwareDistribution)",
                                    Outcome = res.Outcome,
                                    Verified = res.Verified,
                                    Message = res.Message
                                });
                            }
                            return res;
                        }, ct),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "debloat:wu-restore":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DebloatRestoreWindowsUpdate,
                        ipcPayload,
                        () => Task.Run<object>(() =>
                        {
                            var req = JsonSerializer.Deserialize<WindowsUpdateControlRequestDto>(ipcPayload, JsonOptions) ?? new WindowsUpdateControlRequestDto();
                            var res = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ExecuteDebloatRestore(req);
                            if (res.Success)
                            {
                                ResolveInstalledAppsService().RecordHistory(new DebloatHistoryEntryDto
                                {
                                    Kind = "WindowsUpdateControl",
                                    TargetId = "debloat.wu.restore_default",
                                    Title = "Restore Windows Update Defaults",
                                    Mechanism = "WindowsUpdateControlCoordinator (ACL + Policy + SCM + Tasks + Backup)",
                                    Outcome = res.Outcome,
                                    Verified = res.Verified,
                                    Message = res.Message
                                });
                            }
                            return res;
                        }, ct),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "security:status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetWindowsSecurityStatus,
                        null,
                        () => Task.FromResult<object>(
                            BiosOptimizer.Core.V4.Tuning.WindowsSecurityControlCoordinator.GetStatus()),
                        ct).ConfigureAwait(false);
                    return;

                case "security:disable":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DisableWindowsSecurity,
                        ipcPayload,
                        () => Task.Run<object>(() =>
                        {
                            var req = JsonSerializer.Deserialize<WindowsSecurityControlRequestDto>(ipcPayload, JsonOptions) ?? new WindowsSecurityControlRequestDto();
                            return BiosOptimizer.Core.V4.Tuning.WindowsSecurityControlCoordinator.ExecuteDisable(req);
                        }, ct),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "security:restore":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = InjectJsonPropertyIfMissing(rawPayload, "callerIsElevated", callerElevated);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreWindowsSecurity,
                        ipcPayload,
                        () => Task.Run<object>(() =>
                        {
                            var req = JsonSerializer.Deserialize<WindowsSecurityControlRequestDto>(ipcPayload, JsonOptions) ?? new WindowsSecurityControlRequestDto();
                            return BiosOptimizer.Core.V4.Tuning.WindowsSecurityControlCoordinator.ExecuteRestore(req);
                        }, ct),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:detect":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatDetect,
                        null,
                        async () => (object)await _emulatorDebloater.DetectEmulatorsAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "emulator-debloater:connect-scan":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatConnect,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorConnectRequest>(rawPayload, JsonOptions);
                            return (object)await _emulatorDebloater.ConnectAndScanAsync(
                                req?.InstanceId,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:safe-debloat":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatSafeDebloat,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorOperationRequest>(rawPayload, JsonOptions)
                                ?? new EmulatorOperationRequest();
                            return (object)await _emulatorDebloater.ExecuteSafeDebloatAsync(
                                req.InstanceId,
                                req.ExpectedDeviceSerial,
                                EmitEmulatorDebloatProgress,
                                ct,
                                req.UserProtectedPackages).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:custom-action":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatCustomAction,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorOperationRequest>(rawPayload, JsonOptions)
                                ?? new EmulatorOperationRequest();
                            return (object)await _emulatorDebloater.ExecuteCustomActionAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:advanced-uninstall":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    var parsedReq = JsonSerializer.Deserialize<EmulatorOperationRequest>(rawPayload, JsonOptions)
                        ?? new EmulatorOperationRequest();
                    var safetyCfg = UnifiedSettingsStore.LoadSafe();
                    if (parsedReq.PackageIds.Count > 0 && safetyCfg.EmulatorDebloaterSafeModeOnly && !safetyCfg.EmulatorAdvancedUninstallEnabled)
                    {
                        ReplyError(requestId, "Targeted emulator package uninstall is disabled in Safety & Recovery settings (Emulator Safe Mode Only is active).");
                        return;
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatAdvancedUninstall,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorOperationRequest>(rawPayload, JsonOptions)
                                ?? new EmulatorOperationRequest();
                            return (object)await _emulatorDebloater.ExecuteAdvancedUninstallAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:restore":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatRestore,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorRestoreRequest>(rawPayload, JsonOptions)
                                ?? new EmulatorRestoreRequest();
                            return (object)await _emulatorDebloater.RestoreAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:history":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatGetHistory,
                        null,
                        () => Task.FromResult<object>(new EmulatorTransactionHistoryResponse
                        {
                            Success = true,
                            Transactions = _emulatorDebloater.GetTransactionHistory()
                        }),
                        ct).ConfigureAwait(false);
                    return;

                case "emulator-debloater:list-devices":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatListDevices,
                        null,
                        async () => (object)await _emulatorDebloater.ListConnectedDevicesAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "emulator-debloater:connect-custom":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatConnectCustom,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorConnectRequest>(rawPayload, JsonOptions) ?? new EmulatorConnectRequest();
                            return (object)await _emulatorDebloater.ConnectCustomAndScanAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:restart-adb":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatRestartAdb,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorConnectRequest>(rawPayload, JsonOptions);
                            return (object)await _emulatorDebloater.RestartAdbServerAsync(req?.InstanceId, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:disconnect":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatDisconnect,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorDisconnectRequest>(rawPayload, JsonOptions);
                            return (object)await _emulatorDebloater.DisconnectDeviceAsync(req, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:inspect-package":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatInspectPackage,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorPackageInspectRequest>(rawPayload, JsonOptions)
                                ?? new EmulatorPackageInspectRequest();
                            return (object)await _emulatorDebloater.InspectPackageAsync(req, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:export-config":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    var req = JsonSerializer.Deserialize<EmulatorConfigExportRequest>(rawPayload, JsonOptions)
                        ?? new EmulatorConfigExportRequest();

                    // If caller did not specify a destination path, let user pick save location via WPF SaveFileDialog
                    if (string.IsNullOrWhiteSpace(req.DestinationZipPath))
                    {
                        string defaultName = EmulatorConfigExportService.BuildDefaultZipFileName();
                        string? chosenPath = await _ownerWindow.Dispatcher.InvokeAsync(() =>
                        {
                            string downloadsDir = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                "Downloads");
                            var dlg = new Microsoft.Win32.SaveFileDialog
                            {
                                Title = "Export Emulator Configuration Archive",
                                Filter = "ZIP Archive (*.zip)|*.zip",
                                DefaultExt = ".zip",
                                FileName = defaultName,
                                InitialDirectory = Directory.Exists(downloadsDir)
                                    ? downloadsDir
                                    : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                            };
                            return dlg.ShowDialog(_ownerWindow) == true ? dlg.FileName : null;
                        }).Task.ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(chosenPath))
                        {
                            ReplyOk(requestId, new EmulatorConfigExportResponse
                            {
                                Success = false,
                                Cancelled = true,
                                InstanceId = req.InstanceId ?? string.Empty,
                                Message = "Configuration export cancelled."
                            });
                            return;
                        }
                        req.DestinationZipPath = chosenPath;
                    }

                    string servicePayload = JsonSerializer.Serialize(req, JsonOptions);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatExportConfig,
                        servicePayload,
                        async () => (object)await _emulatorDebloater.ExportConfigAsync(req, ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:pick-apk":
                {
                    object pickerResult = await _ownerWindow.Dispatcher.InvokeAsync(() =>
                    {
                        var dlg = new Microsoft.Win32.OpenFileDialog
                        {
                            Title = "Select Android APK Package",
                            Filter = "Android Package (*.apk)|*.apk|All files (*.*)|*.*",
                            CheckFileExists = true,
                            Multiselect = false
                        };
                        bool? ok = dlg.ShowDialog(_ownerWindow);
                        if (ok == true && !string.IsNullOrWhiteSpace(dlg.FileName))
                        {
                            var fi = new FileInfo(dlg.FileName);
                            return (object)new
                            {
                                cancelled = false,
                                apkPath = dlg.FileName,
                                apkFileName = fi.Name,
                                fileSizeBytes = fi.Exists ? fi.Length : 0L
                            };
                        }
                        return new { cancelled = true, apkPath = string.Empty, apkFileName = string.Empty, fileSizeBytes = 0L };
                    }).Task.ConfigureAwait(false);
                    ReplyOk(requestId, pickerResult);
                    return;
                }

                case "emulator-debloater:install-apk":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorDebloatInstallApk,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorInstallApkRequest>(rawPayload, JsonOptions) ?? new EmulatorInstallApkRequest();
                            return (object)await _emulatorDebloater.InstallApkAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:perf-inspect":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorPerfInspect,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorPerformanceApplyRequest>(rawPayload, JsonOptions);
                            return (object)await _emulatorPerf.InspectAllAsync(
                                req?.InstanceId,
                                req?.ExpectedDeviceSerial,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:perf-apply":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorPerfApply,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorPerformanceApplyRequest>(rawPayload, JsonOptions) ?? new EmulatorPerformanceApplyRequest();
                            return (object)await _emulatorPerf.ApplyTweaksAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:perf-rollback":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorPerfRollback,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<EmulatorPerformanceRollbackRequest>(rawPayload, JsonOptions) ?? new EmulatorPerformanceRollbackRequest();
                            return (object)await _emulatorPerf.RollbackAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:perf-history":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorPerfGetHistory,
                        null,
                        () => Task.FromResult<object>(new EmulatorPerformanceHistoryResponse
                        {
                            Success = true,
                            History = _emulatorPerf.GetHistory()
                        }),
                        ct).ConfigureAwait(false);
                    return;

                case "bios:reboot-uefi":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"confirmed\":false}";
                    bool confirmed = TryGetPayload(root, out var p) &&
                                     p.TryGetProperty("confirmed", out var cEl) &&
                                     cEl.ValueKind == JsonValueKind.True;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RequestUefiReboot,
                        rawPayload,
                        () =>
                        {
                            if (!confirmed)
                                throw new InvalidOperationException("Explicit confirmation (confirmed=true) is required before rebooting to UEFI firmware.");
                            if (!BiosSafeEngine.Instance.RequestDirectUefiReboot(out string msg))
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "UEFI firmware reboot unavailable." : msg);
                            return Task.FromResult<object>(new { success = true, message = msg });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tier:biossafe-report":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetBiosCapabilities,
                        null,
                        async () => (object)await BiosSafeEngine.Instance.GenerateFirmwareGuidanceCardsAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "input:scan":
                {
                    string? profile = GetPayloadString(root, "profile");
                    string? ipcPayload = string.IsNullOrWhiteSpace(profile)
                        ? null
                        : JsonSerializer.Serialize(new { profile });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.PlanInputOptimization,
                        ipcPayload,
                        async () =>
                        {
                            bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                            return (object)await new InputOptimizerEngine().PlanInputOptimizationAsync(callerElevated, profile).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "input:apply":
                {
                    string risk = GetPayloadString(root, "riskLevel") ?? "Safe";
                    var selectedIds = ReadStringArray(root, "selectedIds");
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string payloadJson = JsonSerializer.Serialize(new { riskLevel = risk, selectedIds, callerIsElevated = callerElevated });

                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.ApplyInputOptimization, payloadJson, null, null, ct).ConfigureAwait(false);
                    if (!outcome.PipeReachable && outcome.MayHaveMutated)
                    {
                        string rawErr = outcome.Response.ErrorMessage
                            ?? TryExtractJsonErrorMessage(outcome.Response.Data)
                            ?? "Named pipe closed before completion confirmation was received.";
                        ReplyError(requestId, $"IPC_DISCONNECTED_UNCERTAIN: {rawErr}");
                        return;
                    }

                    if (outcome.PipeReachable || outcome.MayHaveMutated)
                    {
                        if (!outcome.Response.Success && !HasStructuredPerOpReport(outcome.Response.Data ?? string.Empty))
                        {
                            string err = outcome.Response.ErrorMessage
                                ?? TryExtractJsonErrorMessage(outcome.Response.Data)
                                ?? "Input optimization service execution failed.";
                            ReplyError(requestId, err);
                            return;
                        }

                        var svcJson = outcome.Response.Data ?? "{}";
                        var enhanced = ApplyInteractiveInputSpiIfNeeded(svcJson);
                        ReplyOk(requestId, enhanced);
                        return;
                    }

                    try
                    {
                        var engine = new InputOptimizerEngine();
                        var planBefore = await engine.PlanInputOptimizationAsync(callerElevated).ConfigureAwait(false);
                        var res = await engine.ApplyInputOptimizationAsync(payloadJson).ConfigureAwait(false);
                        var txAfter = engine.GetLatestTransaction();
                        var planAfter = await engine.PlanInputOptimizationAsync(callerElevated).ConfigureAwait(false);

                        var (overallSuccess, overallMessage, ops) = BiosOptimizer.Core.Implementations.InputOptimizerEngine.BuildApplyResponsePayload(
                            planBefore, res, txAfter, planAfter, selectedIds);
                        var (aggregateState, opRecords) = BiosOptimizer.Core.Implementations.InputOptimizerEngine.BuildCanonicalExecutionSummary(
                            planBefore, txAfter, ops);
                        var execSummary = BiosOptimizer.Core.Implementations.InputOptimizerEngine.BuildExecutionReportSummary(
                            planBefore, planAfter, ops, selectedIds.Count);

                        ReplyOk(requestId, new
                        {
                            success = overallSuccess,
                            message = overallMessage,
                            aggregateState,
                            executionSummary = execSummary,
                            operations = ops,
                            operationRecords = opRecords
                        });
                    }
                    catch (Exception ex)
                    {
                        ReplyError(requestId, ex.Message);
                    }
                    return;
                }

                case "input:restore":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.RestoreInputOptimization, null, null, null, ct).ConfigureAwait(false);
                    if (outcome.PipeReachable)
                    {
                        if (outcome.Response.Success)
                        {
                            InputOptimizerEngine.TryRestoreInteractiveSpiFromCurrentRegistry();
                            ReplyOk(requestId, TryParseRawJsonOrString(outcome.Response.Data ?? "{\"success\":true}"));
                        }
                        else
                        {
                            ReplyError(requestId, outcome.Response.ErrorMessage ?? "Input restore failed.");
                        }
                        return;
                    }

                    var localRes = await new InputOptimizerEngine().RestoreInputOptimizationAsync().ConfigureAwait(false);
                    if (localRes.Success)
                        InputOptimizerEngine.TryRestoreInteractiveSpiFromCurrentRegistry();
                    ReplyOk(requestId, new { success = localRes.Success, message = localRes.Message });
                    return;
                }

                // ── Phase 6 (NEW-BE-004): Interactive Desktop Win32 Raw Input Sampler ──
                case "input:latency-test":
                {
                    int duration = TryGetPayload(root, out var p) && p.TryGetProperty("durationSeconds", out var dEl) && dEl.TryGetInt32(out int s)
                        ? s
                        : 5;
                    var result = await _inputSampler.RunSamplingAsync(duration, ct).ConfigureAwait(false);
                    ReplyOk(requestId, result);
                    return;
                }

                case "input:latency-cancel":
                    ReplyOk(requestId, new { cancelled = _inputSampler.CancelCurrentTest() });
                    return;

                case "registry:tweaks-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.PlanRegistryTweak,
                        null,
                        () =>
                        {
                            var uEngine = CreateUniversalEligibilityEngine();
                            return Task.FromResult<object>(uEngine.EvaluateRegistryIntelligence());
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "registry:tweaks-apply":
                {
                    var ids = ReadStringArray(root, "ids");
                    if (ids.Count == 0 && root.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var elem in root.EnumerateArray())
                        {
                            var s = elem.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
                        }
                    }
                    string rawPayload = JsonSerializer.Serialize(ids);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyRegistryTweak,
                        rawPayload,
                        async () =>
                        {
                            var uEngine = CreateUniversalEligibilityEngine();
                            var r = await uEngine.ExecutePlanAsync("RegistryIntelligence", new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase), dryRun: false, ct).ConfigureAwait(false);
                            return (object)r;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:tweaks-restore":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "[]";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreRegistryTweak,
                        rawPayload,
                        async () =>
                        {
                            var ids = ReadStringArray(root, "ids");
                            var r = await new RegistryTweakEngine(_backupManager).RestoreRegistryTweaksAsync(ids).ConfigureAwait(false);
                            return (object)new { r.Success, r.Message, r.Status, r.RestoredCount, r.FailedCount };
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:ram-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetRamRegistryValues,
                        null,
                        () => Task.FromResult<object>(MachineRegistryValueEngine.Instance.ScanAllValues()),
                        ct).ConfigureAwait(false);
                    return;

                case "registry:ram-apply":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyRamRegistryValue,
                        rawPayload,
                        () =>
                        {
                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(id))
                                throw new InvalidOperationException("RAM registry entry 'id' is required.");

                            long? kb = null;
                            if (TryGetPayload(root, out var p) && p.TryGetProperty("kb", out var kbEl) && kbEl.ValueKind != JsonValueKind.Null)
                            {
                                if (!kbEl.TryGetInt64(out long kbVal) || kbVal <= 0)
                                    throw new InvalidOperationException("Invalid RAM threshold 'kb' parameter.");
                                kb = kbVal;
                            }

                            double? ramGb = null;
                            if (TryGetPayload(root, out var p2) && p2.TryGetProperty("ramGb", out var ramEl) && ramEl.ValueKind != JsonValueKind.Null)
                            {
                                if (!ramEl.TryGetDouble(out double rVal) || double.IsNaN(rVal) || double.IsInfinity(rVal) || rVal <= 0)
                                    throw new InvalidOperationException("Invalid RAM selection 'ramGb' parameter.");
                                ramGb = rVal;
                            }

                            // Revalidate physical hardware inside MachineRegistryValueEngine (ignores frontend detectedRamGb/isEligible flags)
                            if (!MachineRegistryValueEngine.Instance.ApplyRegistryValueWithSelection(id, kb, ramGb, out var item, out string msg) || item == null)
                                throw new InvalidOperationException(msg);
                            return Task.FromResult<object>(new { item, message = msg });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:ram-revert":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RollbackRamRegistryValue,
                        rawPayload,
                        () =>
                        {
                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                                .FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                            if (item == null) throw new InvalidOperationException($"RAM registry entry '{id}' not found.");
                            if (!MachineRegistryValueEngine.Instance.RollbackRegistryValue(item, out string msg))
                                throw new InvalidOperationException(msg);
                            var refreshedItem = MachineRegistryValueEngine.Instance.ScanAllValues()
                                .FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? item;
                            return Task.FromResult<object>(new { item = refreshedItem, message = msg, status = "RESTORED" });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:gpu-scan":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"profile\":\"Normal\"}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetGpuRegistryValues,
                        rawPayload,
                        () =>
                        {
                            string profile = GetPayloadString(root, "profile") ?? "Normal";
                            var hw = GpuRegistryValueEngine.Instance.DetectGpuHardware();
                            var items = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations(profile, forceRescan: true);
                            return Task.FromResult<object>(new { hardware = hw, items });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:gpu-apply":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyGpuRegistryValue,
                        rawPayload,
                        () =>
                        {
                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            string profile = GetPayloadString(root, "profile") ?? "Normal";
                            var item = GpuRegistryValueEngine.Instance.FindOptimization(id, profile);
                            if (item == null)
                                throw new InvalidOperationException($"GPU registry entry '{id}' not found.");
                            if (!item.IsApplicable)
                                throw new InvalidOperationException(item.WhyApplicable ?? "Not applicable on this hardware.");
                            if (item.Risk == GpuOptimizationRisk.DiagnosticOnly || item.Category == GpuRegistryCategory.Diagnostic)
                                throw new InvalidOperationException("Diagnostic GPU entry is read-only and cannot be modified.");
                            if (item.Status == RegistryValueStatus.AlreadyConfigured)
                                return Task.FromResult<object>(new { success = true, item, message = "Setting is already in its optimal configuration.", status = "ALREADY_OPTIMAL" });
                            var (ok, msg) = GpuRegistryValueEngine.Instance.ApplyOptimization(item);
                            if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "GPU registry apply failed." : msg);
                            var refreshed = GpuRegistryValueEngine.Instance.FindOptimization(id, profile) ?? item;
                            return Task.FromResult<object>(new { success = true, item = refreshed, message = msg, status = "SUCCESS" });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:gpu-revert":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RollbackGpuRegistryValue,
                        rawPayload,
                        () =>
                        {
                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            string profile = GetPayloadString(root, "profile") ?? "Normal";
                            var item = GpuRegistryValueEngine.Instance.FindOptimization(id, profile);
                            if (item == null)
                                throw new InvalidOperationException($"GPU registry entry '{id}' not found.");
                            var (ok, msg) = GpuRegistryValueEngine.Instance.RestoreOptimization(item);
                            if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "GPU registry restore failed." : msg);
                            var refreshed = GpuRegistryValueEngine.Instance.FindOptimization(id, profile) ?? item;
                            return Task.FromResult<object>(new { success = true, item = refreshed, message = msg, status = "RESTORED" });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "startup:scan":
                {
                    var hostItems = new StartupMgr().GetStartupEntries();
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.GetStartupItems, null, 5000, ct).ConfigureAwait(false);
                    if (outcome.PipeReachable && outcome.Response.Success && !string.IsNullOrWhiteSpace(outcome.Response.Data))
                    {
                        try
                        {
                            var svcItems = JsonSerializer.Deserialize<List<StartupEntryState>>(outcome.Response.Data, JsonOptions);
                            if (svcItems != null && svcItems.Count > 0)
                            {
                                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                var merged = new List<StartupEntryState>();
                                foreach (var item in hostItems)
                                {
                                    string key = !string.IsNullOrEmpty(item.Id) ? item.Id : $"{item.Source}|{item.ValueName}";
                                    if (seen.Add(key))
                                        merged.Add(item);
                                }
                                foreach (var item in svcItems)
                                {
                                    string key = !string.IsNullOrEmpty(item.Id) ? item.Id : $"{item.Source}|{item.ValueName}";
                                    if (seen.Add(key))
                                        merged.Add(item);
                                }
                                ReplyOk(requestId, merged);
                                return;
                            }
                        }
                        catch { }
                    }
                    ReplyOk(requestId, hostItems);
                    return;
                }

                case "startup:toggle":
                {
                    string? rawPayload = ExtractPayloadJson(root);
                    bool enable = root.TryGetProperty("payload", out var pEl) &&
                                  pEl.TryGetProperty("enable", out var enEl) && enEl.ValueKind == JsonValueKind.True;

                    string currentUserSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
                    if (!string.IsNullOrEmpty(currentUserSid) && !string.IsNullOrEmpty(rawPayload) && !rawPayload.Contains("targetSid", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(rawPayload);
                            if (dict != null)
                            {
                                dict["targetSid"] = currentUserSid;
                                rawPayload = JsonSerializer.Serialize(dict);
                            }
                        }
                        catch { }
                    }

                    await RouteIpcWithFallbackAsync(
                        requestId,
                        enable ? IpcMessageType.EnableStartupItem : IpcMessageType.DisableStartupItem,
                        rawPayload,
                        () =>
                        {
                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            string src = GetPayloadString(root, "source") ?? string.Empty;
                            string path = GetPayloadString(root, "path") ?? string.Empty;
                            string name = GetPayloadString(root, "name") ?? string.Empty;
                            string valueName = GetPayloadString(root, "valueName") ?? name;
                            var mgr = new StartupMgr();
                            bool ok = enable ? mgr.EnableEntry(src, path, valueName, id) : mgr.DisableEntry(src, path, valueName, id);
                            if (!ok)
                                throw new InvalidOperationException($"Failed to {(enable ? "enable" : "disable")} startup item '{(string.IsNullOrEmpty(name) ? id : name)}' (administrator permission may be required).");
                            return Task.FromResult<object>(new {
                                ok = true,
                                success = true,
                                id,
                                state = enable ? "Enabled" : "Disabled",
                                isEnabled = enable,
                                name = string.IsNullOrEmpty(name) ? valueName : name,
                                message = $"Successfully {(enable ? "enabled" : "disabled")} startup item."
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "services:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetServices,
                        null,
                        () => Task.FromResult<object>(new WindowsServiceManager().GetAllServices()),
                        ct).ConfigureAwait(false);
                    return;

                case "services:set-startup":
                {
                    string serviceName = GetPayloadString(root, "ServiceName") ?? GetPayloadString(root, "serviceName") ?? string.Empty;
                    string stateText = GetPayloadString(root, "State") ?? GetPayloadString(root, "startupType") ?? GetPayloadString(root, "state") ?? string.Empty;
                    string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { ServiceName = serviceName, State = stateText });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetServiceStartupType,
                        rawPayload,
                        () =>
                        {
                            if (string.IsNullOrWhiteSpace(serviceName) || string.IsNullOrWhiteSpace(stateText))
                                throw new ArgumentException("ServiceName and startup State are required.");
                            if (!Enum.TryParse<ServiceStartupType>(stateText, true, out var parsedStartup))
                                throw new ArgumentException($"Unsupported service startup type '{stateText}'.");
                            bool ok = new WindowsServiceManager().SetStartupType(serviceName, parsedStartup);
                            if (!ok)
                                throw new InvalidOperationException($"Failed to set startup type '{stateText}' for service '{serviceName}' (check permissions or protected service policy).");
                            return Task.FromResult<object>(new { success = true, serviceName, startupType = parsedStartup.ToString() });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "services:change-state":
                {
                    string serviceName = GetPayloadString(root, "ServiceName") ?? GetPayloadString(root, "serviceName") ?? string.Empty;
                    string actionState = GetPayloadString(root, "State") ?? GetPayloadString(root, "action") ?? GetPayloadString(root, "state") ?? string.Empty;
                    string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { ServiceName = serviceName, State = actionState });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ChangeServiceState,
                        rawPayload,
                        () =>
                        {
                            if (string.IsNullOrWhiteSpace(serviceName) || string.IsNullOrWhiteSpace(actionState))
                                throw new ArgumentException("ServiceName and State are required.");
                            var mgr = new WindowsServiceManager();
                            bool ok = actionState.ToUpperInvariant() switch
                            {
                                "START" => mgr.Start(serviceName),
                                "STOP" => mgr.Stop(serviceName),
                                "RESTART" => mgr.Restart(serviceName),
                                _ => throw new ArgumentException($"Unsupported service action '{actionState}'.")
                            };
                            if (!ok)
                                throw new InvalidOperationException($"Failed to {actionState.ToLowerInvariant()} service '{serviceName}' (administrator privilege or dependency constraint may apply).");
                            return Task.FromResult<object>(new { success = true, serviceName, state = actionState });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "network:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.PlanNetworkOptimization,
                        ExtractPayloadJson(root),
                        async () => (object)await new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService()).PlanNetworkOptimizationAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "network:apply":
                {
                    string actionId = GetPayloadString(root, "id") ?? ExtractPayloadJson(root) ?? string.Empty;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyNetworkOptimization,
                        actionId,
                        async () =>
                        {
                            var r = await new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService()).ApplyNetworkActionDetailedAsync(actionId).ConfigureAwait(false);
                            return ToNetworkOperationDto(r);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "network:apply-quick":
                {
                    var netEngine = new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService());
                    var tasksList = new List<object>();

                    // 1. Throttling
                    var t1 = await netEngine.ApplyNetworkActionDetailedAsync("net.mmcss.networkthrottling").ConfigureAwait(false);
                    tasksList.Add(new
                    {
                        id = "network-0",
                        taskId = "net.mmcss.networkthrottling",
                        name = "Disable Multimedia Network Throttling Index",
                        outcome = t1.Success ? "Completed" : (t1.RequiresAdmin ? "RequiresAdmin" : "Failed"),
                        verified = t1.Success,
                        finalState = t1.FinalState,
                        errorCode = t1.ErrorCode,
                        readBackResult = t1.ReadBackResult,
                        reason = t1.Message
                    });

                    // 2. Auto-tuning
                    var t2 = await netEngine.ApplyNetworkActionDetailedAsync("net.tcp.autotuning").ConfigureAwait(false);
                    tasksList.Add(new
                    {
                        id = "network-1",
                        taskId = "net.tcp.autotuning",
                        name = "TCP Window Auto-Tuning Calibration (Normal)",
                        outcome = t2.Success ? "Completed" : (t2.RequiresAdmin ? "RequiresAdmin" : "Failed"),
                        verified = t2.Success,
                        finalState = t2.FinalState,
                        errorCode = t2.ErrorCode,
                        readBackResult = t2.ReadBackResult,
                        reason = t2.Message
                    });

                    // 3. DNS Cache flush
                    var t3 = await netEngine.FlushDnsCacheDetailedAsync().ConfigureAwait(false);
                    tasksList.Add(new
                    {
                        id = "network-2",
                        taskId = "sys-dns",
                        name = "Flush & Register System DNS Resolver Cache",
                        outcome = t3.Success ? "Completed" : (t3.RequiresAdmin ? "RequiresAdmin" : "Failed"),
                        verified = t3.Success,
                        finalState = t3.FinalState,
                        errorCode = t3.ErrorCode,
                        readBackResult = t3.ReadBackResult,
                        reason = t3.Message
                    });

                    bool overallOk = t1.Success && t2.Success && t3.Success;
                    ReplyOk(requestId, new
                    {
                        success = overallOk,
                        message = overallOk ? "Network Boost applied and verified." : "Some network optimizations could not be applied.",
                        tasks = tasksList
                    });
                    return;
                }

                case "network:flush-dns":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.FlushDnsCache,
                        null,
                        async () =>
                        {
                            var r = await new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService()).FlushDnsCacheDetailedAsync().ConfigureAwait(false);
                            return ToNetworkOperationDto(r);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "network:restore":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreNetworkOptimization,
                        null,
                        async () =>
                        {
                            var r = await new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService()).RestoreNetworkOptimizationAsync().ConfigureAwait(false);
                            return (object)new { r.Success, r.Message };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "network:diagnostics":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RunNetworkDiagnostics,
                        null,
                        async () => (object)await new NetworkOptimizerEngine(_backupManager, new NetworkDiagnosticsService()).RunDiagnosticsAsync(null, ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "storage:drives":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetStorageStatus,
                        null,
                        () => Task.FromResult<object>(new StorageEngine().GetDrives()),
                        ct).ConfigureAwait(false);
                    return;

                case "storage:scan-cleanup":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanStorageCategories,
                        ExtractPayloadJson(root),
                        async () => (object)await new StorageEngine().DiscoverStorageCleanupOpportunitiesAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "storage:run-cleanup":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "[]";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyStorageCleanup,
                        rawPayload,
                        async () =>
                        {
                            var ids = ReadStringArray(root, "categoryIds");
                            var r = await new StorageEngine().ExecuteSafeStorageCleanupAsync(ids, ct).ConfigureAwait(false);
                            return (object)new { r.Success, r.ReclaimedBytes, r.Message };
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "storage:trim":
                {
                    string drive = GetPayloadString(root, "drive") ?? "C:";
                    var r = await new StorageEngine().InvokeDriveReTrimAsync(drive).ConfigureAwait(false);
                    if (!r.Success) ReplyError(requestId, string.IsNullOrWhiteSpace(r.Message) ? "TRIM optimization failed." : r.Message);
                    else ReplyOk(requestId, new { r.Success, r.Message });
                    return;
                }

                case "storage:enable-trim":
                {
                    var r = await new StorageEngine().EnableTrimAsync().ConfigureAwait(false);
                    if (!r.Success) ReplyError(requestId, string.IsNullOrWhiteSpace(r.Message) ? "Failed to enable TRIM." : r.Message);
                    else ReplyOk(requestId, new { r.Success, r.Message });
                    return;
                }

                case "storage:recycle-info":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetRecycleBinInfo,
                        null,
                        () =>
                        {
                            var (sizeBytes, count) = new StorageCleanerEngine().GetRecycleBinInfo();
                            return Task.FromResult<object>(new
                            {
                                sizeBytes,
                                formattedSize = StorageCleanupCategory.FormatBytes(sizeBytes),
                                itemCount = count
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "storage:empty-recycle":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmptyRecycleBin,
                        null,
                        () =>
                        {
                            var (success, freedBytes, message) = new StorageCleanerEngine().EmptyRecycleBin();
                            if (!success) throw new InvalidOperationException(message);
                            return Task.FromResult<object>(new
                            {
                                success,
                                freedBytes,
                                formattedFreed = StorageCleanupCategory.FormatBytes(freedBytes),
                                message
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "storage:scan-large":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanLargeFiles,
                        ExtractPayloadJson(root),
                        () =>
                        {
                            string drive = GetPayloadString(root, "drive") ?? "C:\\";
                            long minBytes = 50L * 1024L * 1024L;
                            if (TryGetPayload(root, out var p) && p.TryGetProperty("minSizeMb", out var mbEl) && mbEl.TryGetInt64(out long mb))
                                minBytes = Math.Max(1, mb) * 1024L * 1024L;
                            return Task.FromResult<object>(new StorageCleanerEngine().FindLargeFiles(drive, minBytes, ct));
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "storage:scan-duplicates":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanDuplicateFiles,
                        ExtractPayloadJson(root),
                        () =>
                        {
                            string path = GetPayloadString(root, "path") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                            long minBytes = 1024L * 1024L;
                            return Task.FromResult<object>(new StorageCleanerEngine().FindDuplicates(path, minBytes, ct));
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "storage:delete-files":
                {
                    var paths = ReadStringArray(root, "paths");
                    bool toRecycle = !TryGetPayload(root, out var p) ||
                                     !p.TryGetProperty("permanent", out var perm) ||
                                     perm.ValueKind != JsonValueKind.True;
                    var r = new StorageCleanerEngine().DeleteStorageFiles(paths, toRecycle);
                    if (!r.Success || (r.DeletedCount == 0 && r.FailedCount > 0))
                        ReplyError(requestId, string.IsNullOrWhiteSpace(r.SummaryMessage) ? "Failed to remove selected files." : r.SummaryMessage);
                    else
                        ReplyOk(requestId, r);
                    return;
                }

                case "storage:reveal-file":
                {
                    string? path = GetPayloadString(root, "path");
                    var outcome = SystemPowerOperations.RevealInExplorer(path);
                    if (outcome.Success) ReplyOk(requestId, outcome.Data);
                    else ReplyError(requestId, outcome.Message);
                    return;
                }

                case "system:schedule-restart":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"confirmed\":false}";
                    bool confirmed = TryGetPayload(root, out var p) &&
                                     p.TryGetProperty("confirmed", out var cEl) &&
                                     cEl.ValueKind == JsonValueKind.True;
                    int delay = TryGetPayload(root, out var p2) &&
                                p2.TryGetProperty("delaySeconds", out var dEl) &&
                                dEl.TryGetInt32(out int sec) ? sec : 60;
                    string? reason = GetPayloadString(root, "reason");
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScheduleSystemRestart,
                        rawPayload,
                        () =>
                        {
                            var outcome = SystemPowerOperations.ScheduleRestart(delay, confirmed, reason);
                            if (!outcome.Success) throw new InvalidOperationException(outcome.Message);
                            return Task.FromResult<object>(new { outcome.Success, outcome.Message, outcome.Data });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "system:cancel-restart":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CancelScheduledRestart,
                        null,
                        () =>
                        {
                            var outcome = SystemPowerOperations.CancelScheduledRestart();
                            if (!outcome.Success) throw new InvalidOperationException(outcome.Message);
                            return Task.FromResult<object>(new { outcome.Success, outcome.Message });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "about:audit":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EvaluateAboutCatalog,
                        null,
                        async () =>
                        {
                            var snap = await _ipc.CheckHealthAsync(ct).ConfigureAwait(false);
                            return SystemPowerOperations.EvaluateAboutCatalogAudit(snap.Healthy, snap.ServiceVersion);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "window:open-external":
                {
                    string? target = GetPayloadString(root, "channel") ?? GetPayloadString(root, "url");
                    var outcome = SystemPowerOperations.OpenApprovedChannelUrl(target);
                    if (outcome.Success) ReplyOk(requestId, outcome.Data);
                    else ReplyError(requestId, outcome.Message);
                    return;
                }

                // ── Phase 2 (NEW-BE-007): Unified Settings, Startup Status & Audit Logs ──
                // ── Global Config & Synchronization ──
                case "global-config:get":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetUnifiedSettings,
                        null,
                        () =>
                        {
                            var config = UnifiedSettingsStore.LoadSafe();
                            var autoOptState = AutoOptimizeEngine.Instance.GetStateSnapshot();
                            var startupInfo = StartupRegistrar.Instance.GetStartupInfo();
                            return Task.FromResult<object>(new
                            {
                                config,
                                autoOptState,
                                startupInfo = new
                                {
                                    entryName = startupInfo.EntryName,
                                    isEnabled = startupInfo.IsEnabled,
                                    status = startupInfo.Status.ToString(),
                                    displayStatus = startupInfo.DisplayStatus,
                                    detailMessage = startupInfo.DetailMessage,
                                    exePath = startupInfo.ExePath,
                                    arguments = startupInfo.Arguments
                                }
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "global-config:save":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var prior = UnifiedSettingsStore.LoadSafe();
                        if (PayloadChangesAutoOptimize(rawPayload) && ServiceIpcClient.InspectScmState() != ServiceScmState.NotInstalled)
                        {
                            var outcome = await _ipc.SendDetailedAsync(IpcMessageType.SaveUnifiedSettings, rawPayload, 8000, null, ct).ConfigureAwait(false);
                            if (!outcome.PipeReachable || !outcome.Response.Success)
                            {
                                ReplyError(requestId, outcome.Response.ErrorMessage ?? "The background engine is unavailable. Cannot update Auto Optimization without it.");
                                return;
                            }
                            var savedSvc = !string.IsNullOrWhiteSpace(outcome.Response.Data)
                                ? JsonSerializer.Deserialize<UnifiedAppSettings>(outcome.Response.Data, JsonOptions) ?? UnifiedSettingsStore.LoadSafe()
                                : UnifiedSettingsStore.LoadSafe();
                            object aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                            await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                            ReplyOk(requestId, new { success = true, config = savedSvc, autoOptState = aoSnap });
                            return;
                        }

                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SaveUnifiedSettings,
                            rawPayload,
                            async () =>
                            {
                                using var doc = JsonDocument.Parse(rawPayload);
                                var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement, Environment.ProcessPath);
                                if (saved.StartWithWindows != prior.StartWithWindows ||
                                    saved.StartMinimized != prior.StartMinimized ||
                                    saved.StartWithWindows)
                                {
                                    var tx = StartupRegistrar.Instance.ConfigureStartupTransactional(
                                        saved.StartWithWindows,
                                        saved.StartMinimized,
                                        Environment.ProcessPath);
                                    if (!tx.Success)
                                    {
                                        saved.StartWithWindows = prior.StartWithWindows;
                                        saved.StartMinimized = prior.StartMinimized;
                                        UnifiedSettingsStore.Save(saved);
                                        throw new InvalidOperationException(tx.ErrorMessage ?? "Windows startup registration failed.");
                                    }
                                    saved = UnifiedSettingsStore.LoadSafe();
                                }

                                AutoOptimizeEngine.Instance.SyncWithGlobalConfig(saved);

                                var reconcile = await AiPolicyReconciler.ReconcileAsync(
                                    saved,
                                    managePowerPlan: true,
                                    hostRevertWorkloadAsync: () => _workload.StopAndRevertAllAsync(),
                                    ct: ct).ConfigureAwait(false);

                                if (!reconcile.AllSucceeded)
                                {
                                    if (!reconcile.PowerPlanOk) saved.Policies.PowerPlan = prior.Policies.PowerPlan;
                                    if (!reconcile.WorkloadOk) saved.Policies.Workload = prior.Policies.Workload;
                                    UnifiedSettingsStore.Save(saved);
                                    throw new InvalidOperationException(string.Join("; ", reconcile.Errors));
                                }

                                AuditLogManager.Write("Settings", "SaveGlobalConfig", "OK",
                                    $"Saved global config (autoOpt={saved.AutoOptimizationEnabled}, ai={saved.AiOptimizationEnabled}, startup={saved.StartWithWindows}, tray={saved.RunInSystemTray}).",
                                    detailedOnly: true);

                                var aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                                return (object)new { success = true, config = saved, autoOptState = aoSnap };
                            },
                            ct).ConfigureAwait(false);
                        await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "global-config:toggle-auto-opt":
                {
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var s = UnifiedSettingsStore.LoadSafe();
                        var proposed = UnifiedSettingsStore.LoadSafe();
                        proposed.AutoOptimizationEnabled = !s.AutoOptimizationEnabled;

                        var scmState = ServiceIpcClient.InspectScmState();
                        if (scmState != ServiceScmState.NotInstalled)
                        {
                            var saveOutcome = await _ipc.SendDetailedAsync(
                                IpcMessageType.SaveUnifiedSettings,
                                JsonSerializer.Serialize(new { autoOptimizationEnabled = proposed.AutoOptimizationEnabled }),
                                8000,
                                null,
                                ct).ConfigureAwait(false);
                            if (!saveOutcome.PipeReachable || !saveOutcome.Response.Success)
                            {
                                ReplyError(requestId, saveOutcome.Response.ErrorMessage ?? "Background service unavailable while toggling Auto Optimize.");
                                return;
                            }
                            s = !string.IsNullOrWhiteSpace(saveOutcome.Response.Data)
                                ? JsonSerializer.Deserialize<UnifiedAppSettings>(saveOutcome.Response.Data, JsonOptions) ?? proposed
                                : proposed;
                            object aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                            BroadcastGlobalConfig(s, aoSnap);
                            HostBackgroundSupervisor.Instance.RefreshTrayStatus();
                            ReplyOk(requestId, new
                            {
                                autoOptimizationEnabled = s.AutoOptimizationEnabled,
                                config = s,
                                autoOptState = aoSnap
                            });
                            return;
                        }

                        s = UnifiedSettingsStore.Save(proposed);
                        AutoOptimizeEngine.Instance.SyncWithGlobalConfig(s);
                        var localSnap = AutoOptimizeEngine.Instance.GetStateSnapshot();
                        BroadcastGlobalConfig(s, localSnap);
                        HostBackgroundSupervisor.Instance.RefreshTrayStatus();
                        ReplyOk(requestId, new
                        {
                            autoOptimizationEnabled = s.AutoOptimizationEnabled,
                            config = s,
                            autoOptState = localSnap
                        });
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "global-config:toggle-ai":
                {
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var s = UnifiedSettingsStore.LoadSafe();
                        var proposed = UnifiedSettingsStore.LoadSafe();
                        proposed.AiOptimizationEnabled = !s.AiOptimizationEnabled;
                        proposed.AiEnabled = proposed.AiOptimizationEnabled;

                        var scmState = ServiceIpcClient.InspectScmState();
                        if (scmState != ServiceScmState.NotInstalled)
                        {
                            var saveOutcome = await _ipc.SendDetailedAsync(
                                IpcMessageType.SaveUnifiedSettings,
                                JsonSerializer.Serialize(proposed),
                                8000,
                                null,
                                ct).ConfigureAwait(false);
                            if (!saveOutcome.PipeReachable || !saveOutcome.Response.Success)
                            {
                                ReplyError(requestId, saveOutcome.Response.ErrorMessage ?? "Background service unavailable while toggling AI Optimization.");
                                return;
                            }
                            s = !string.IsNullOrWhiteSpace(saveOutcome.Response.Data)
                                ? JsonSerializer.Deserialize<UnifiedAppSettings>(saveOutcome.Response.Data, JsonOptions) ?? proposed
                                : proposed;
                            await SyncHostBridgesToSavedPoliciesAsync(broadcast: false, ct: ct).ConfigureAwait(false);
                            object aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                            BroadcastGlobalConfig(s, aoSnap);
                            ReplyOk(requestId, new
                            {
                                aiOptimizationEnabled = s.AiOptimizationEnabled,
                                config = s,
                                autoOptState = aoSnap
                            });
                            return;
                        }

                        s = UnifiedSettingsStore.Save(proposed);
                        AutoOptimizeEngine.Instance.SyncWithGlobalConfig(s);
                        var reconcile = await AiPolicyReconciler.ReconcileAsync(
                            s,
                            managePowerPlan: true,
                            hostRevertWorkloadAsync: () => _workload.StopAndRevertAllAsync(),
                            ct: ct).ConfigureAwait(false);
                        if (!reconcile.AllSucceeded)
                        {
                            ReplyError(requestId, string.Join("; ", reconcile.Errors));
                            return;
                        }
                        var localSnap = AutoOptimizeEngine.Instance.GetStateSnapshot();
                        BroadcastGlobalConfig(s, localSnap);
                        HostBackgroundSupervisor.Instance.RefreshTrayStatus();
                        ReplyOk(requestId, new
                        {
                            aiOptimizationEnabled = s.AiOptimizationEnabled,
                            config = s,
                            autoOptState = localSnap
                        });
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "settings:get":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetUnifiedSettings,
                        null,
                        () => Task.FromResult<object>(UnifiedSettingsStore.LoadSafe()),
                        ct).ConfigureAwait(false);
                    return;

                case "settings:save":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var prior = UnifiedSettingsStore.LoadSafe();
                        if (PayloadChangesAutoOptimize(rawPayload) && ServiceIpcClient.InspectScmState() != ServiceScmState.NotInstalled)
                        {
                            var outcome = await _ipc.SendDetailedAsync(IpcMessageType.SaveUnifiedSettings, rawPayload, 8000, null, ct).ConfigureAwait(false);
                            if (!outcome.PipeReachable || !outcome.Response.Success)
                            {
                                ReplyError(requestId, outcome.Response.ErrorMessage ?? "The background engine is unavailable. Cannot update Auto Optimization without it.");
                                return;
                            }
                            var savedSvc = !string.IsNullOrWhiteSpace(outcome.Response.Data)
                                ? JsonSerializer.Deserialize<UnifiedAppSettings>(outcome.Response.Data, JsonOptions) ?? UnifiedSettingsStore.LoadSafe()
                                : UnifiedSettingsStore.LoadSafe();
                            await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                            ReplyOk(requestId, savedSvc);
                            return;
                        }

                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SaveUnifiedSettings,
                            rawPayload,
                            async () =>
                            {
                                using var doc = JsonDocument.Parse(rawPayload);
                                var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement, Environment.ProcessPath);
                                if (saved.StartWithWindows != prior.StartWithWindows ||
                                    saved.StartMinimized != prior.StartMinimized ||
                                    saved.StartWithWindows)
                                {
                                    var tx = StartupRegistrar.Instance.ConfigureStartupTransactional(
                                        saved.StartWithWindows,
                                        saved.StartMinimized,
                                        Environment.ProcessPath);
                                    if (!tx.Success)
                                    {
                                        saved.StartWithWindows = prior.StartWithWindows;
                                        saved.StartMinimized = prior.StartMinimized;
                                        UnifiedSettingsStore.Save(saved);
                                        throw new InvalidOperationException(tx.ErrorMessage ?? "Windows startup registration failed.");
                                    }
                                    saved = UnifiedSettingsStore.LoadSafe();
                                }

                                var reconcile = await AiPolicyReconciler.ReconcileAsync(
                                    saved,
                                    managePowerPlan: true,
                                    hostRevertWorkloadAsync: () => _workload.StopAndRevertAllAsync(),
                                    ct: ct).ConfigureAwait(false);

                                if (!reconcile.AllSucceeded)
                                {
                                    if (!reconcile.PowerPlanOk) saved.Policies.PowerPlan = prior.Policies.PowerPlan;
                                    if (!reconcile.WorkloadOk) saved.Policies.Workload = prior.Policies.Workload;
                                    UnifiedSettingsStore.Save(saved);
                                    throw new InvalidOperationException(string.Join("; ", reconcile.Errors));
                                }

                                AuditLogManager.Write("Settings", "SaveUnifiedSettings", "OK",
                                    $"Saved settings (ai={saved.AiEnabled}, power={saved.Policies.PowerPlan}, workload={saved.Policies.Workload}, autoOpt={saved.AutoOptimizationEnabled}, startup={saved.StartWithWindows}).",
                                    detailedOnly: true);
                                return (object)saved;
                            },
                            ct).ConfigureAwait(false);

                        // Synchronize in-process UI monitor bridges when Service processed the settings update
                        await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "settings:reset-defaults":
                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.ResetUnifiedSettings,
                            null,
                            async () =>
                            {
                                var reset = UnifiedSettingsStore.ResetDefaults();
                                if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                                {
                                    reset.HostExecutablePath = Environment.ProcessPath;
                                    reset = UnifiedSettingsStore.Save(reset);
                                }
                                var tx = StartupRegistrar.Instance.ConfigureStartupTransactional(
                                    reset.StartWithWindows,
                                    reset.StartMinimized,
                                    Environment.ProcessPath);
                                if (!tx.Success)
                                    throw new InvalidOperationException(tx.ErrorMessage ?? "Failed to reset startup registration.");
                                var reconcile = await AiPolicyReconciler.ReconcileAsync(
                                    reset,
                                    managePowerPlan: true,
                                    hostRevertWorkloadAsync: () => _workload.StopAndRevertAllAsync(),
                                    ct: ct).ConfigureAwait(false);
                                if (!reconcile.AllSucceeded)
                                    throw new InvalidOperationException(string.Join("; ", reconcile.Errors));
                                var confirmed = UnifiedSettingsStore.LoadSafe();
                                AuditLogManager.Write("Settings", "ResetUnifiedSettings", "OK", "Restored default settings and reconciled AI policies.");
                                return (object)confirmed;
                            },
                            ct).ConfigureAwait(false);
                        await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;

                case "startup:execution-status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetStartupExecutionStatus,
                        null,
                        () => Task.FromResult<object>(
                            BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.Instance.GetLastReport()
                            ?? new BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionReport()),
                        ct).ConfigureAwait(false);
                    return;

                case "startup:execute-master":
                {
                    string? rawExecPayload = TryGetPayload(root, out var execPayload) ? execPayload.GetRawText() : null;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExecuteStartupMasterWorkflows,
                        rawExecPayload,
                        async () =>
                        {
                            string trigger = "SettingsStartupToggle";
                            string? scope = null;
                            bool forceExec = true;
                            if (!string.IsNullOrWhiteSpace(rawExecPayload))
                            {
                                try
                                {
                                    using var pd = JsonDocument.Parse(rawExecPayload);
                                    if (pd.RootElement.TryGetProperty("trigger", out var tr) && tr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tr.GetString()))
                                        trigger = tr.GetString()!;
                                    if (pd.RootElement.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sc.GetString()))
                                        scope = sc.GetString()!;
                                    if (pd.RootElement.TryGetProperty("forceExecute", out var fe) && (fe.ValueKind == JsonValueKind.True || fe.ValueKind == JsonValueKind.False))
                                        forceExec = fe.GetBoolean();
                                }
                                catch { }
                            }
                            return await BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.Instance
                                .TriggerStartupCycleAsync(trigger, forceExec, managePowerPlan: true, ct: ct, masterScope: scope)
                                .ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    return;
                }

                case "settings:startup-status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetStartupRegistrationStatus,
                        null,
                        () =>
                        {
                            var info = StartupRegistrar.Instance.GetStartupInfo();
                            string resolved = StartupRegistrar.ResolveInstalledOrLocalExePath(Environment.ProcessPath);
                            return Task.FromResult<object>(new
                            {
                                entryName = info.EntryName,
                                isEnabled = info.IsEnabled,
                                status = info.Status.ToString(),
                                displayStatus = info.DisplayStatus,
                                detailMessage = info.DetailMessage,
                                sourceKey = info.SourceKey,
                                exePath = string.IsNullOrWhiteSpace(info.ExePath) ? resolved : info.ExePath,
                                arguments = info.Arguments,
                                executableExists = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved)
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "settings:set-startup":
                {
                    bool enable = TryGetPayload(root, out var p) && p.TryGetProperty("enable", out var en) && en.ValueKind == JsonValueKind.True;
                    bool minimized = TryGetPayload(root, out var p2) && p2.TryGetProperty("startMinimized", out var sm) && sm.ValueKind == JsonValueKind.True;
                    string? exeHint = Environment.ProcessPath;
                    string ipcPayload = JsonSerializer.Serialize(new
                    {
                        enable,
                        startMinimized = minimized,
                        exePath = exeHint
                    });

                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.SetStartupRegistration,
                            ipcPayload,
                            () =>
                            {
                                var tx = StartupRegistrar.Instance.ConfigureStartupTransactional(enable, minimized, exeHint);
                                if (!tx.Success)
                                {
                                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(tx.ErrorMessage)
                                        ? "Failed to update Windows startup registration."
                                        : tx.ErrorMessage);
                                }

                                return Task.FromResult<object>(new
                                {
                                    success = tx.Success,
                                    isEnabled = tx.IsEnabled,
                                    status = tx.Info.Status.ToString(),
                                    displayStatus = tx.Info.DisplayStatus,
                                    detailMessage = tx.Info.DetailMessage,
                                    exePath = tx.ExePath
                                });
                            },
                            ct).ConfigureAwait(false);
                        await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "settings:logs-export":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"maxEntries\":300}";
                    int max = TryGetPayload(root, out var p) && p.TryGetProperty("maxEntries", out var mx) && mx.TryGetInt32(out int v) ? v : 300;
                    string? targetPath = GetPayloadString(root, "targetPath");
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExportAuditLogs,
                        rawPayload,
                        () =>
                        {
                            var (text, count, exportedPath) = AuditLogManager.ExportLogs(max, targetPath);
                            return Task.FromResult<object>(new { entryCount = count, exportedPath, text });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "settings:logs-copy":
                {
                    var (text, count, exportedPath) = AuditLogManager.ExportLogs(300);
                    bool copied = false;
                    string? copyError = null;
                    await _ownerWindow.Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            Clipboard.SetText(text);
                            copied = true;
                        }
                        catch (Exception ex)
                        {
                            copyError = ex.Message;
                        }
                    });
                    ReplyOk(requestId, new { copied, error = copyError, entryCount = count, exportedPath, text });
                    return;
                }

                case "settings:purge-logs":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    var current = UnifiedSettingsStore.LoadSafe();
                    int days = TryGetPayload(root, out var p) && p.TryGetProperty("retentionDays", out var dEl) && dEl.TryGetInt32(out int d) ? d : current.LogRetentionDays;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.PurgeExpiredLogs,
                        rawPayload,
                        () => Task.FromResult<object>(new
                        {
                            retentionDays = days,
                            deletedFiles = AuditLogManager.PurgeExpiredLogs(days),
                            backupsPreserved = true
                        }),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "servicing:env":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetServicingEnvironment,
                        null,
                        () => Task.FromResult<object>(WindowsServicingHealthEngine.Instance.DetectServicingEnvironment()),
                        ct).ConfigureAwait(false);
                    return;

                case "servicing:run":
                {
                    string toolId = GetPayloadString(root, "toolId") ?? GetPayloadString(root, "id") ?? string.Empty;
                    string? args = GetPayloadString(root, "arguments");
                    int timeoutSec = TryGetPayload(root, out var sp) && sp.TryGetProperty("timeoutSeconds", out var toEl) && toEl.TryGetInt32(out int sec) && sec > 0
                        ? sec
                        : 7200;
                    string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { toolId, arguments = args, timeoutSeconds = timeoutSec });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExecuteServicingTool,
                        rawPayload,
                        async () =>
                        {
                            if (string.IsNullOrWhiteSpace(toolId))
                                throw new ArgumentException("toolId is required for servicing execution.");
                            var res = await WindowsServicingHealthEngine.Instance.ExecuteServicingToolAsync(
                                toolId,
                                args,
                                TimeSpan.FromSeconds(timeoutSec),
                                ct).ConfigureAwait(false);
                            return (object)new
                            {
                                toolId = res.ToolId,
                                toolName = res.ToolName,
                                command = res.Command,
                                processStarted = res.ProcessStarted,
                                processId = res.ProcessId,
                                exitCode = res.ExitCode,
                                success = res.Success,
                                summary = res.Summary,
                                diagnosedRootCause = res.DiagnosedRootCause,
                                recommendedRemediation = res.RecommendedRemediation,
                                durationSeconds = res.Duration.TotalSeconds,
                                isCancelled = res.IsCancelled,
                                isTimedOut = res.IsTimedOut,
                                isNotApplicable = res.IsNotApplicable,
                                standardOutput = res.StandardOutput,
                                standardError = res.StandardError
                            };
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                // ── Phase 4 (NEW-BE-003): Unified System Tools Orchestrator ──
                case "tools:catalog":
                case "tools:status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetSystemToolsCatalog,
                        null,
                        () => Task.FromResult<object>(SystemToolsOrchestrator.Instance.GetToolsCatalog()),
                        ct).ConfigureAwait(false);
                    return;

                case "tools:execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    string toolId = GetPayloadString(root, "toolId")
                        ?? GetPayloadString(root, "id")
                        ?? GetPayloadString(root, "name")
                        ?? string.Empty;
                    bool confirmed = TryGetPayload(root, out var p) &&
                                     p.TryGetProperty("confirmed", out var cEl) &&
                                     cEl.ValueKind == JsonValueKind.True;

                    string norm = SystemToolsOrchestrator.NormalizeToolId(toolId);
                    bool isUserSessionTool = norm is "rebuild-icon-cache" or "shader-cache" or "reregister-store-apps";

                    if (isUserSessionTool)
                    {
                        var hostJob = SystemToolsOrchestrator.Instance.StartToolJob(toolId, confirmed, runInInteractiveSession: true);
                        ReplyOk(requestId, hostJob);
                        return;
                    }

                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExecuteSystemTool,
                        rawPayload,
                        () => Task.FromResult<object>(SystemToolsOrchestrator.Instance.StartToolJob(toolId, confirmed, runInInteractiveSession: false)),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tools:job-status":
                case "tools:job":
                {
                    string jobId = GetPayloadString(root, "jobId")
                        ?? GetPayloadString(root, "id")
                        ?? string.Empty;

                    var localJob = SystemToolsOrchestrator.Instance.GetJobStatus(jobId);
                    if (localJob != null)
                    {
                        ReplyOk(requestId, localJob);
                        return;
                    }

                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetSystemToolJobStatus,
                        JsonSerializer.Serialize(new { jobId }),
                        () => Task.FromResult<object>(localJob ?? new SystemToolJobStatusDto
                        {
                            JobId = jobId,
                            State = "FAILED",
                            Status = "Failed",
                            Message = "Job not found on host or service."
                        }),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tools:cancel":
                {
                    string jobId = GetPayloadString(root, "jobId")
                        ?? GetPayloadString(root, "id")
                        ?? string.Empty;

                    bool cancelledLocal = SystemToolsOrchestrator.Instance.CancelJob(jobId);
                    if (cancelledLocal)
                    {
                        ReplyOk(requestId, new { success = true, message = "Cancellation requested on host." });
                        return;
                    }

                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CancelSystemToolJob,
                        JsonSerializer.Serialize(new { jobId }),
                        () => Task.FromResult<object>(new { success = false, message = "Job not found on service to cancel." }),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tools:report":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetSystemToolReport,
                        null,
                        () => Task.FromResult<object>(new { latestReport = SystemToolsOrchestrator.Instance.GetLatestReportSummary() }),
                        ct).ConfigureAwait(false);
                    return;

                // ── Phase 5 (NEW-BE-001): CPU/GPU Performance Tuning ──
                case "tuning:probe":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ProbePerformanceTuning,
                        null,
                        async () => (object)await PerformanceTuningEngine.Instance.ProbeCapabilitiesAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "tuning:execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"target\":\"cpu\",\"confirmed\":true}";
                    string target = GetPayloadString(root, "target") ?? "cpu";
                    bool confirmed = !TryGetPayload(root, out var p) ||
                                     !p.TryGetProperty("confirmed", out var cEl) ||
                                     cEl.ValueKind != JsonValueKind.False;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ExecutePerformanceTuning,
                        rawPayload,
                        async () => (object)await PerformanceTuningEngine.Instance.ExecuteTuningAsync(target, confirmed, ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "tuning:rollback":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    string? txId = GetPayloadString(root, "transactionId");
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RollbackPerformanceTuning,
                        rawPayload,
                        async () =>
                        {
                            var (ok, msg) = await PerformanceTuningEngine.Instance.RollbackTuningAsync(txId, ct).ConfigureAwait(false);
                            return (object)new { success = ok, message = msg, transactionId = txId };
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "processes:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetProcessCandidates,
                        null,
                        async () => (object)await new ProcessReductionEngine(_backupManager).ScanProcessesAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "processes:kill":
                {
                    var pids = new List<int>();
                    if (TryGetPayload(root, out var p) && p.TryGetProperty("pids", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                            if (el.TryGetInt32(out int pid)) pids.Add(pid);
                    }
                    else if (TryGetPayload(root, out var arrDirect) && arrDirect.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arrDirect.EnumerateArray())
                            if (el.TryGetInt32(out int pid)) pids.Add(pid);
                    }
                    string rawPayload = JsonSerializer.Serialize(pids);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.TerminateProcesses,
                        rawPayload,
                        () =>
                        {
                            var killRes = new ProcessReductionEngine(_backupManager).TerminateProcessesDetailed(pids);
                            return Task.FromResult<object>(new
                            {
                                terminated = killRes.Terminated,
                                skippedProtected = killRes.SkippedProtected,
                                accessDenied = killRes.AccessDenied,
                                errors = killRes.Errors
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "power:discover":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetPowerPlans,
                        null,
                        async () =>
                        {
                            var plans = await PowerPlanEngine.Instance.DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                            var active = await PowerPlanEngine.Instance.GetActiveSchemeAsync(ct).ConfigureAwait(false);
                            var hw = HardwareAnalyzer.Instance.Collect();
                            var rec = HardwareAnalyzer.Instance.Recommend(hw, plans);
                            var unified = UnifiedSettingsStore.LoadSafe();
                            bool policyEnabled = unified.AiEnabled && unified.Policies.PowerPlan;
                            bool isGovRunning = PowerPlanEngine.Instance.IsBackgroundEnforcementRunning;
                            var lastAct = PowerPlanEngine.Instance.LastActivationResult;
                            return (object)new
                            {
                                activeGuid = active.guid,
                                activeName = active.name,
                                plans,
                                hardware = hw.SummaryText,
                                recommendedPlan = rec.RecommendedPlanName,
                                recommendedGuid = rec.RecommendedPlanGuid,
                                recommendationReason = rec.Reason,
                                isOptimal = rec.IsCurrentActiveOptimal,
                                autoGovernorRunning = isGovRunning,
                                governorState = isGovRunning ? "Running" : "Stopped",
                                governorTargetGuid = PowerPlanEngine.Instance.GovernorTargetGuid,
                                governorTargetName = PowerPlanEngine.Instance.GovernorTargetName,
                                governorLastError = PowerPlanEngine.Instance.GovernorLastError,
                                governorLastAction = PowerPlanEngine.Instance.GovernorLastAction,
                                policyEnabled,
                                lastActivationError = lastAct is { Success: false } lastErr ? lastErr.Message : null,
                                lastActivation = lastAct != null ? ToPowerOperationDto(lastAct) : null
                            };
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "power:apply":
                {
                    string guid = GetPayloadString(root, "guid") ?? PowerPlanEngine.HighPerformanceGuid;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyPowerPlan,
                        guid,
                        async () =>
                        {
                            var res = await PowerPlanEngine.Instance.ApplyPowerPlanAsync(guid, PowerPlanChangeSource.USER_REQUEST, ct).ConfigureAwait(false);
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to apply power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "power:create-ai-max":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CreateCustomAiPlan,
                        ExtractPayloadJson(root) ?? "ai-max",
                        async () =>
                        {
                            string? customName = GetPayloadString(root, "name");
                            PowerPlanOperationResult res;
                            if (!string.IsNullOrWhiteSpace(customName))
                            {
                                string? baseScheme = GetPayloadString(root, "baseScheme");
                                int cpuMin = TryGetPayload(root, out var p) && p.TryGetProperty("cpuMin", out var minEl) && minEl.TryGetInt32(out int vMin) ? vMin : 5;
                                int cpuMax = TryGetPayload(root, out var p2) && p2.TryGetProperty("cpuMax", out var maxEl) && maxEl.TryGetInt32(out int vMax) ? vMax : 100;
                                string? cooling = GetPayloadString(root, "cooling") ?? "Active";
                                res = await PowerPlanEngine.Instance.CreateConfiguredCustomPlanAsync(baseScheme, customName, cpuMin, cpuMax, cooling, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                res = await PowerPlanEngine.Instance.CreateOrGetAiMaxPerformancePlanAsync(ct).ConfigureAwait(false);
                            }
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to activate power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "power:create-ai-battery":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CreateCustomAiPlan,
                        "ai-battery",
                        async () =>
                        {
                            var res = await PowerPlanEngine.Instance.CreateOrGetAiBatteryEfficiencyPlanAsync(ct).ConfigureAwait(false);
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to activate AI Battery Efficiency power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "power:enable-ultimate":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EnableUltimatePerformance,
                        null,
                        async () =>
                        {
                            var res = await PowerPlanEngine.Instance.EnableUltimatePerformanceAsync(ct).ConfigureAwait(false);
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to enable Ultimate Performance power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "power:restore":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestorePowerPlan,
                        null,
                        async () =>
                        {
                            var res = await PowerPlanEngine.Instance.RestorePreviousPowerPlanAsync(ct).ConfigureAwait(false);
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to restore previous power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "power:restore-balanced":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyPowerPlan,
                        PowerPlanEngine.BalancedGuid,
                        async () =>
                        {
                            var res = await PowerPlanEngine.Instance.RestoreBalancedPlanAsync(ct).ConfigureAwait(false);
                            if (!res.Success || !res.Verified)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Failed to restore Balanced power plan." : res.Message);
                            return ToPowerOperationDto(res);
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "backup:capabilities":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetCapabilities,
                        null,
                        () =>
                        {
                            var stats = _backupManager.GetSummaryStats();
                            var v4Count = BackupStore.List().Count;
                            return Task.FromResult<object>(new
                            {
                                isElevated = SystemPowerOperations.IsCurrentProcessElevated(),
                                stats,
                                v4SnapshotCount = v4Count,
                                integrityVerification = true,
                                supportsCreate = true,
                                supportsDelete = true,
                                separatedFromSystemRestore = true
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "backup:list":
                {
                    int offset = 0;
                    int limit = 150;
                    if (root.TryGetProperty("payload", out var pl) && pl.ValueKind == JsonValueKind.Object)
                    {
                        if (pl.TryGetProperty("offset", out var oProp) && oProp.TryGetInt32(out int oVal)) offset = Math.Max(0, oVal);
                        if (pl.TryGetProperty("limit", out var lProp) && lProp.TryGetInt32(out int lVal)) limit = Math.Clamp(lVal, 1, 1000);
                    }
                    else if (root.TryGetProperty("offset", out var oProp) && oProp.TryGetInt32(out int oVal))
                    {
                        offset = Math.Max(0, oVal);
                        if (root.TryGetProperty("limit", out var lProp) && lProp.TryGetInt32(out int lVal)) limit = Math.Clamp(lVal, 1, 1000);
                    }

                    string rawPayload = JsonSerializer.Serialize(new { offset, limit });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetBackups,
                        rawPayload,
                        () =>
                        {
                            var tx = _backupManager.GetTransactionsPaginated(offset, limit, out int totalCount);
                            var groups = _backupManager.GetProfileBackupGroups(includeTransactions: false);
                            var stats = _backupManager.GetSummaryStats();
                            var v4Backups = BackupStore.List();
                            var v4Transactions = new V4RollbackEngine().GetTransactions();
                            return Task.FromResult<object>(new
                            {
                                transactions = tx,
                                totalCount,
                                offset,
                                limit,
                                hasMore = (offset + tx.Count) < totalCount,
                                profileGroups = groups,
                                stats,
                                v4Backups,
                                v4Transactions
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:create":
                {
                    string name = GetPayloadString(root, "name") ?? string.Empty;
                    string? notes = GetPayloadString(root, "notes");
                    string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { name, notes });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CreateApplicationBackup,
                        rawPayload,
                        () =>
                        {
                            var created = _backupManager.CreateApplicationSnapshot(name, notes);
                            if (string.Equals(created.Status, "BACKUP_WRITE_FAILED", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Failed to persist application backup snapshot.");
                            return Task.FromResult<object>(new
                            {
                                success = true,
                                transaction = created,
                                message = $"Application backup '{created.OptimizationName}' created and hashed."
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:resolve-capabilities":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ResolveBackupCapabilities,
                        rawPayload,
                        () =>
                        {
                            var req = JsonSerializer.Deserialize<BackupCapabilityResolveRequest>(rawPayload, JsonOptions);
                            var resolved = OptimizationBackupCapabilityResolver.Instance.ResolveBatch(req);
                            return Task.FromResult<object>(resolved);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:verify-storage":
                {
                    string rawPayload = JsonSerializer.Serialize(new { verifyStorage = true }, JsonOptions);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ValidateBackupIntegrity,
                        rawPayload,
                        () =>
                        {
                            bool writable = _backupManager.VerifyVaultWritable(out string? err);
                            return Task.FromResult<object>(new
                            {
                                valid = writable,
                                reason = writable
                                    ? "Backup storage is writable and readback-verified."
                                    : (err ?? "Backup storage failed pre-flight write verification."),
                                backupLocation = BiosOptimizer.Core.Common.AppEnvironment.BackupRoot
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:validate":
                {
                    string id = GetPayloadString(root, "transactionId")
                                ?? GetPayloadString(root, "backupId")
                                ?? GetPayloadString(root, "id")
                                ?? string.Empty;
                    string? backupId = GetPayloadString(root, "backupId");
                    string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { transactionId = id, backupId });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ValidateBackupIntegrity,
                        rawPayload,
                        () =>
                        {
                            if (!string.IsNullOrWhiteSpace(backupId))
                            {
                                var (validSnap, reason, entry) = BackupStore.Validate(backupId);
                                return Task.FromResult<object>(new { valid = validSnap, reason, entry });
                            }
                            var (validTx, txReason) = _backupManager.ValidateTransactionIntegrity(id);
                            if (!validTx)
                            {
                                var (validSnap, snapReason, entry) = BackupStore.Validate(id);
                                if (entry != null)
                                    return Task.FromResult<object>(new { valid = validSnap, reason = snapReason, entry });
                            }
                            return Task.FromResult<object>(new { valid = validTx, reason = txReason });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:delete-bulk":
                case "backup:delete-all":
                case "backup:delete":
                {
                    bool deleteAll = string.Equals(action, "backup:delete-all", StringComparison.OrdinalIgnoreCase);
                    List<string>? ids = null;

                    if (root.TryGetProperty("payload", out var plEl) && plEl.ValueKind == JsonValueKind.Object)
                    {
                        if (plEl.TryGetProperty("deleteAll", out var daEl) && daEl.ValueKind == JsonValueKind.True) deleteAll = true;
                        if (plEl.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                        {
                            ids = new List<string>();
                            foreach (var item in idsEl.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                {
                                    string s = item.GetString() ?? string.Empty;
                                    if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
                                }
                            }
                        }
                    }
                    else
                    {
                        if (root.TryGetProperty("deleteAll", out var daEl) && daEl.ValueKind == JsonValueKind.True) deleteAll = true;
                        if (root.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                        {
                            ids = new List<string>();
                            foreach (var item in idsEl.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                {
                                    string s = item.GetString() ?? string.Empty;
                                    if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
                                }
                            }
                        }
                    }

                    if (deleteAll)
                    {
                        string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { deleteAll = true });
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.DeleteBackup,
                            rawPayload,
                            () =>
                            {
                                var (bmDeleted, bmSkipped, bmFailed, bmFreed) = _backupManager.DeleteAllApplicationBackups();
                                var (storeDeleted, storeFailed, storeFreed) = BackupStore.DeleteAll();
                                var (v4Deleted, v4Failed) = new V4RollbackEngine().DeleteAllTransactions();

                                int totalDeleted = bmDeleted + storeDeleted + v4Deleted;
                                int totalSkipped = bmSkipped;
                                int totalFailed = bmFailed + storeFailed + v4Failed;
                                long totalFreed = bmFreed + storeFreed;

                                return Task.FromResult<object>(new
                                {
                                    success = true,
                                    deleted = true,
                                    deletedCount = totalDeleted,
                                    skippedCount = totalSkipped,
                                    failedCount = totalFailed,
                                    freedBytes = totalFreed,
                                    message = $"{totalDeleted} application backup(s) purged. Windows System Restore points preserved."
                                });
                            },
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (ids != null && ids.Count > 0)
                    {
                        string rawPayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { ids });
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.DeleteBackup,
                            rawPayload,
                            () =>
                            {
                                var (bmDeleted, bmSkipped, bmFailed, bmFreed) = _backupManager.DeleteTransactions(ids);
                                var (storeDeleted, storeFailed, storeFreed) = BackupStore.DeleteMultiple(ids);
                                var (v4Deleted, v4Failed) = new V4RollbackEngine().DeleteTransactions(ids);

                                int totalDeleted = bmDeleted + storeDeleted + v4Deleted;
                                int totalSkipped = bmSkipped;
                                int totalFailed = bmFailed + storeFailed + v4Failed;
                                long totalFreed = bmFreed + storeFreed;

                                if (totalDeleted == 0 && totalFailed > 0)
                                    throw new InvalidOperationException($"Failed to delete {totalFailed} backup(s); 0 removed.");

                                return Task.FromResult<object>(new
                                {
                                    success = true,
                                    deleted = totalDeleted > 0,
                                    deletedCount = totalDeleted,
                                    skippedCount = totalSkipped,
                                    failedCount = totalFailed,
                                    freedBytes = totalFreed,
                                    message = $"{totalDeleted} backup(s) deleted cleanly."
                                });
                            },
                            ct).ConfigureAwait(false);
                        return;
                    }

                    string id = GetPayloadString(root, "transactionId")
                                ?? GetPayloadString(root, "backupId")
                                ?? GetPayloadString(root, "id")
                                ?? string.Empty;
                    string? backupId = GetPayloadString(root, "backupId");
                    string singlePayload = ExtractPayloadJson(root) ?? JsonSerializer.Serialize(new { transactionId = id, backupId });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.DeleteBackup,
                        singlePayload,
                        () =>
                        {
                            if (string.IsNullOrWhiteSpace(id))
                                throw new ArgumentException("transactionId, backupId, ids, or deleteAll is required.");

                            if (!string.IsNullOrWhiteSpace(backupId))
                            {
                                var (deletedSnap, reason) = BackupStore.Delete(backupId);
                                if (!deletedSnap) throw new InvalidOperationException(reason);
                                return Task.FromResult<object>(new { deleted = true, id = backupId, message = reason });
                            }

                            if (_backupManager.DeleteTransaction(id))
                                return Task.FromResult<object>(new { deleted = true, id, message = $"Transaction '{id}' deleted safely." });

                            var (deletedFallback, snapReason) = BackupStore.Delete(id);
                            if (deletedFallback)
                                return Task.FromResult<object>(new { deleted = true, id, message = snapReason });

                            if (new V4RollbackEngine().DeleteTransaction(id))
                                return Task.FromResult<object>(new { deleted = true, id, message = $"V4 Transaction '{id}' deleted safely." });

                            throw new InvalidOperationException($"Backup '{id}' was not found.");
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:restore-transaction":
                {
                    bool fullSnapshot = TryGetPayload(root, out var fp) &&
                                        fp.TryGetProperty("fullSnapshot", out var fsEl) &&
                                        fsEl.ValueKind == JsonValueKind.True;
                    string id = GetPayloadString(root, "transactionId") ?? string.Empty;
                    string profileName = GetPayloadString(root, "profileName") ?? string.Empty;
                    string rawPayload = ExtractPayloadJson(root) ?? (fullSnapshot
                        ? "{\"fullSnapshot\":true}"
                        : JsonSerializer.Serialize(new { transactionId = id }));
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreBackup,
                        rawPayload,
                        async () =>
                        {
                            RestoreResult res;
                            if (fullSnapshot)
                            {
                                res = await _backupManager.RestoreFullSystemSnapshotAsync(ct).ConfigureAwait(false);
                            }
                            else if (!string.IsNullOrWhiteSpace(id))
                            {
                                res = await _backupManager.RestoreSingleTransactionAsync(id, ct).ConfigureAwait(false);
                            }
                            else if (!string.IsNullOrWhiteSpace(profileName))
                            {
                                res = await _backupManager.RestoreProfileAsync(ProfileRepository.NormalizeProfileId(profileName), ct).ConfigureAwait(false);
                            }
                            else
                            {
                                throw new ArgumentException("transactionId, profileName, or fullSnapshot=true is required.");
                            }
                            if (!res.Success)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Backup restore did not succeed." : res.Message);
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:restore-full":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreBackup,
                        "{\"fullSnapshot\":true}",
                        async () =>
                        {
                            var res = await _backupManager.RestoreFullSystemSnapshotAsync(ct).ConfigureAwait(false);
                            if (!res.Success)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Full system restore failed." : res.Message);
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "backup:restore-profile":
                {
                    string name = ProfileRepository.NormalizeProfileId(GetPayloadString(root, "profileName") ?? string.Empty);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreTier,
                        name,
                        async () =>
                        {
                            if (string.IsNullOrWhiteSpace(name))
                                throw new ArgumentException("profileName is required.");
                            var res = await _backupManager.RestoreProfileAsync(name, ct).ConfigureAwait(false);
                            if (!res.Success)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? $"Restore for profile '{name}' failed." : res.Message);
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "backup:restore-snapshot":
                {
                    string? backupId = GetPayloadString(root, "backupId") ?? GetPayloadString(root, "id");
                    string? batchId = GetPayloadString(root, "batchId");
                    if (!string.IsNullOrWhiteSpace(backupId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.RestoreBackup,
                            JsonSerializer.Serialize(new { backupId }),
                            async () =>
                            {
                                var (validSnap, reason, _) = BackupStore.Validate(backupId);
                                if (!validSnap)
                                    throw new InvalidOperationException(reason);
                                await Task.Run(() => BackupStore.Restore(backupId), ct).ConfigureAwait(false);
                                return (object)new { success = true, backupId, message = $"V4 snapshot '{backupId}' restored." };
                            },
                            ct).ConfigureAwait(false);
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(batchId))
                    {
                        await RouteIpcWithFallbackAsync(
                            requestId,
                            IpcMessageType.RestoreBackup,
                            JsonSerializer.Serialize(new { batchId }),
                            async () =>
                            {
                                return await Task.Run(() =>
                                {
                                    bool r = new V4RollbackEngine().RollbackBatch(batchId, out int restoredCount, out int failedCount, out string summaryMsg);
                                    if (!r) throw new InvalidOperationException(string.IsNullOrWhiteSpace(summaryMsg) ? $"V4 rollback failed ({failedCount} failed)." : summaryMsg);
                                    return (object)new { success = true, batchId, restoredCount, message = $"V4 batch '{batchId}' rolled back." };
                                }, ct).ConfigureAwait(false);
                            },
                            ct).ConfigureAwait(false);
                        return;
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.RestoreBackup,
                        "{\"fullSnapshot\":true}",
                        async () =>
                        {
                            var res = await _backupManager.RestoreFullSystemSnapshotAsync(ct).ConfigureAwait(false);
                            if (!res.Success)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Full system restore failed." : res.Message);
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "restorepoint:list":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetRestorePoints,
                        null,
                        () => Task.FromResult<object>(GetCachedRestorePoints()),
                        ct).ConfigureAwait(false);
                    return;

                case "restorepoint:create":
                {
                    string? origin = GetPayloadString(root, "origin");
                    if (!string.Equals(origin, "dashboard", StringComparison.OrdinalIgnoreCase))
                    {
                        ReplyError(requestId, "Windows System Restore Point creation is restricted to the Dashboard CREATE RESTORE POINT action.");
                        return;
                    }

                    string name = GetPayloadString(root, "description") ?? $"ErrorOptimizer_{DateTime.Now:yyyyMMdd_HHmm}";
                    string ipcPayload = JsonSerializer.Serialize(new { description = name, origin = "dashboard" });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CreateRestorePoint,
                        ipcPayload,
                        async () =>
                        {
                            InvalidateSystemRestoreCache();
                            var res = await Task.Run(() => WindowsSystemRestoreEngine.Instance.CreateRestorePoint(name), ct).ConfigureAwait(false);
                            InvalidateSystemRestoreCache();
                            if (!res.Success)
                            {
                                string prefix = res.Status == RestorePointStatus.SkippedByPolicy ? "SKIPPED BY POLICY: " : string.Empty;
                                throw new InvalidOperationException(prefix + (res.ErrorMessage ?? res.StatusMessage ?? "Failed to create Windows restore point."));
                            }
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "restorepoint:status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.CheckSystemRestoreStatus,
                        null,
                        () =>
                        {
                            var srState = GetCachedSystemRestoreSnapshot();
                            return Task.FromResult<object>(new
                            {
                                isAvailable = srState.IsAvailable,
                                isEnabled = srState.IsEnabled,
                                enabled = srState.IsEnabled,
                                protectionEnabled = srState.IsEnabled,
                                drive = srState.Drive,
                                reason = srState.IsEnabled ? srState.ProtectionReason : (srState.IsAvailable ? srState.ProtectionReason : srState.AvailabilityReason)
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "restorepoint:enable":
                {
                    string? drive = GetPayloadString(root, "drive");
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EnableSystemProtection,
                        drive,
                        () =>
                        {
                            InvalidateSystemRestoreCache();
                            var (success, message) = RunOnBoundedMtaThread(
                                () => WindowsSystemRestoreEngine.Instance.EnableSystemProtection(drive),
                                TimeSpan.FromSeconds(50),
                                (false, "Timed out waiting for Windows System Protection to enable."));
                            InvalidateSystemRestoreCache();
                            if (!success)
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "Failed to enable System Protection." : message);
                            var srState = GetCachedSystemRestoreSnapshot(forceRefresh: true);
                            return Task.FromResult<object>(new
                            {
                                success,
                                isEnabled = srState.IsEnabled,
                                enabled = srState.IsEnabled,
                                protectionEnabled = srState.IsEnabled,
                                drive = srState.Drive,
                                message = srState.IsEnabled ? srState.ProtectionReason : message
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "auto:get-state":
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.GetAutoOptimizeState,
                        null,
                        () => Task.FromResult<object>(AutoOptimizeEngine.Instance.GetStateSnapshot()),
                        ct).ConfigureAwait(false);
                    return;

                case "auto:save-config":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    try
                    {
                        using var doc = JsonDocument.Parse(rawPayload);
                    }
                    catch (JsonException ex)
                    {
                        ReplyError(requestId, $"Invalid Auto Optimize config JSON: {ex.Message}");
                        return;
                    }

                    await _settingsGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await RouteAutoOptimizeAsync(
                            requestId,
                            IpcMessageType.SaveAutoOptimizeConfig,
                            rawPayload,
                            () =>
                            {
                                var cfg = JsonSerializer.Deserialize<AutoOptimizeConfig>(rawPayload, JsonOptions) ?? new AutoOptimizeConfig();
                                var sanitized = AutoOptimizeEngine.SanitizeConfig(cfg);
                                if (sanitized.Enabled && sanitized.Tasks.Count == 0)
                                    throw new InvalidOperationException("Select at least one maintenance task before enabling Auto Optimize.");
                                var saved = AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(sanitized, Environment.ProcessPath);
                                var us = UnifiedSettingsStore.LoadSafe();
                                if (saved.RunOnWindowsStartup && saved.Enabled)
                                    StartupRegistrar.Instance.ConfigureStartupTransactional(true, us.StartMinimized, Environment.ProcessPath);
                                else if (!saved.RunOnWindowsStartup && !us.StartWithWindows)
                                    StartupRegistrar.Instance.ConfigureStartupTransactional(false, us.StartMinimized, Environment.ProcessPath);
                                return Task.FromResult<object>(AutoOptimizeEngine.Instance.GetStateSnapshot());
                            },
                            ct,
                            onSuccess: parsed =>
                            {
                                BroadcastGlobalConfig(UnifiedSettingsStore.LoadSafe(), parsed);
                                HostBackgroundSupervisor.Instance.RefreshTrayStatus();
                            }).ConfigureAwait(false);
                    }
                    finally
                    {
                        _settingsGate.Release();
                    }
                    return;
                }

                case "auto:run-now":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"trigger\":\"Manual\"}";
                    string trigger = GetPayloadString(root, "trigger") ?? "Manual";
                    bool recycleConfirmed = TryGetPayload(root, out var p) &&
                                            p.TryGetProperty("recycleConfirmed", out var rc) &&
                                            rc.ValueKind == JsonValueKind.True;
                    var taskList = ReadStringArray(root, "tasks");
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.TriggerAutoOptimizeNow,
                        rawPayload,
                        async () =>
                        {
                            var entry = await AutoOptimizeEngine.Instance
                                .ExecuteAsync(
                                    trigger,
                                    taskList.Count > 0 ? taskList : null,
                                    recycleConfirmed,
                                    ct,
                                    snap => EmitAutoOptimizeProgress(snap))
                                .ConfigureAwait(false);
                            return (object)new { entry, state = AutoOptimizeEngine.Instance.GetStateSnapshot() };
                        },
                        ct,
                        onServiceProgress: resp =>
                        {
                            if (!string.IsNullOrWhiteSpace(resp.Data))
                                EmitAutoOptimizeProgressRaw(resp.Data);
                        }).ConfigureAwait(false);
                    return;
                }

                case "auto:cancel":
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.CancelAutoOptimizeRun,
                        null,
                        () => Task.FromResult<object>(new
                        {
                            cancelled = AutoOptimizeEngine.Instance.CancelActiveRun(),
                            state = AutoOptimizeEngine.Instance.GetStateSnapshot()
                        }),
                        ct).ConfigureAwait(false);
                    return;

                case "auto:pause":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"paused\":true}";
                    bool paused = !TryGetPayload(root, out var p) ||
                                  !p.TryGetProperty("paused", out var pe) ||
                                  pe.ValueKind != JsonValueKind.False;
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.SetAutoOptimizePaused,
                        rawPayload,
                        () =>
                        {
                            var cfg = AutoOptimizeEngine.Instance.LoadConfig();
                            cfg.Paused = paused;
                            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg, Environment.ProcessPath);
                            return Task.FromResult<object>(AutoOptimizeEngine.Instance.GetStateSnapshot());
                        },
                        ct,
                        onSuccess: parsed =>
                        {
                            BroadcastGlobalConfig(UnifiedSettingsStore.LoadSafe(), parsed);
                            HostBackgroundSupervisor.Instance.RefreshTrayStatus();
                        }).ConfigureAwait(false);
                    return;
                }

                case "auto:clear-history":
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.ClearAutoOptimizeHistory,
                        null,
                        () =>
                        {
                            AutoOptimizeEngine.Instance.ClearHistory();
                            return Task.FromResult<object>(AutoOptimizeEngine.Instance.GetStateSnapshot());
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "auto:scan":
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.ScanAutoOptimizeTasks,
                        null,
                        async () => (object)await AutoOptimizeEngine.Instance.ScanTasksAsync(ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "auto:execute":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"trigger\":\"Manual\"}";
                    var tasks = ReadStringArray(root, "tasks");
                    bool recycleConfirmed = TryGetPayload(root, out var p) &&
                                            p.TryGetProperty("recycleConfirmed", out var rc) &&
                                            rc.ValueKind == JsonValueKind.True;
                    await RouteAutoOptimizeAsync(
                        requestId,
                        IpcMessageType.TriggerAutoOptimizeNow,
                        rawPayload,
                        async () => (object)await AutoOptimizeEngine.Instance
                            .ExecuteAsync("Manual", tasks.Count > 0 ? tasks : null, recycleConfirmed, ct, snap => EmitAutoOptimizeProgress(snap))
                            .ConfigureAwait(false),
                        ct,
                        onServiceProgress: resp =>
                        {
                            if (!string.IsNullOrWhiteSpace(resp.Data))
                                EmitAutoOptimizeProgressRaw(resp.Data);
                        }).ConfigureAwait(false);
                    return;
                }

                // ── APEX OPTIMIZATION (Unified Architecture) ──
                case "apex:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApexScan,
                        null,
                        async () => (object)await ApexOptimizationEngine.Instance.ScanAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "apex:plan":
                {
                    string focus = GetPayloadString(root, "workloadFocus") ?? "Universal";
                    string? profile = GetPayloadString(root, "profile") ?? GetPayloadString(root, "selectedProfile");
                    var opts = new ApexExecutionOptions { Profile = profile, WorkloadFocus = focus };
                    string ipcPayload = JsonSerializer.Serialize(opts, JsonOptions);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApexPlan,
                        ipcPayload,
                        async () => (object)await ApexOptimizationEngine.Instance.PlanAsync(opts).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "apex:execute":
                {
                    string focus = GetPayloadString(root, "workloadFocus") ?? "Universal";
                    string? profile = GetPayloadString(root, "profile") ?? GetPayloadString(root, "selectedProfile");
                    var selected = ReadStringArray(root, "selectedCandidateIds");
                    if (selected.Count == 0)
                    {
                        selected = ReadStringArray(root, "selectedIds");
                    }
                    bool hasIsCustom = TryGetPayload(root, out var pElem) && pElem.TryGetProperty("isCustomSelection", out var custProp) && custProp.ValueKind is JsonValueKind.True or JsonValueKind.False;
                    bool isCustom = hasIsCustom ? pElem.GetProperty("isCustomSelection").GetBoolean() : selected.Count > 0;
                    bool createRestore = false;
                    if (pElem.ValueKind == JsonValueKind.Object && pElem.TryGetProperty("createRestorePoint", out var rpProp) && rpProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        createRestore = rpProp.GetBoolean();
                    }
                    int maxPasses = 4;
                    if (pElem.ValueKind == JsonValueKind.Object && pElem.TryGetProperty("maxPasses", out var mpProp) && mpProp.TryGetInt32(out int mpVal))
                    {
                        maxPasses = mpVal;
                    }
                    bool wuConfirmed = false;
                    if (pElem.ValueKind == JsonValueKind.Object && pElem.TryGetProperty("windowsUpdateConfirmed", out var wuProp) && wuProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        wuConfirmed = wuProp.GetBoolean();
                    }
                    var opts = new ApexExecutionOptions
                    {
                        Profile = profile,
                        WorkloadFocus = focus,
                        MaxPasses = maxPasses,
                        CreateRestorePoint = createRestore,
                        IsCustomSelection = isCustom,
                        SelectedCandidateIds = selected.Count > 0 ? selected : null,
                        WindowsUpdateConfirmed = wuConfirmed
                    };
                    string ipcPayload = JsonSerializer.Serialize(opts, JsonOptions);
                    EmitApexProgress(new ApexProgressDto
                    {
                        Percent = 2,
                        StageName = "ANALYZING",
                        Status = "Dispatching APEX Optimization batch...",
                        CurrentOperation = "Initializing APEX Engine",
                        TotalCount = selected.Count,
                        RemainingCount = selected.Count
                    });
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApexExecute,
                        ipcPayload,
                        async () => (object)await ApexOptimizationEngine.Instance.ExecuteAsync(opts, ct, null, EmitApexProgress).ConfigureAwait(false),
                        ct,
                        onServiceProgress: EmitApexProgressFromIpc).ConfigureAwait(false);
                    return;
                }

                case "apex:rollback":
                {
                    string batchId = GetPayloadString(root, "batchId") ?? string.Empty;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApexRollback,
                        batchId,
                        async () =>
                        {
                            return await Task.Run(() =>
                            {
                                bool ok = ApexOptimizationEngine.Instance.Rollback(batchId, out string msg);
                                return (object)new { success = ok, batchId, message = msg };
                            }, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "apex:status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApexGetStatus,
                        null,
                        async () => (object)await ApexOptimizationEngine.Instance.GetStatusAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                // ── Core Optimization & Legacy Maximum Performance ──
                case "core-optimization:scan":
                case "v4:maxperf-scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.V4ScanProcessIntelligence,
                        null,
                        async () => (object)await V4MaximumPerformanceCoordinator.Instance.ScanProcessesAsync().ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "core-optimization:plan":
                case "v4:maxperf-plan":
                {
                    string profile = GetPayloadString(root, "workloadProfile") ?? "Gaming";
                    string ipcPayload = JsonSerializer.Serialize(new { pass = 1, workloadProfile = profile }, JsonOptions);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.V4GetMaximumPerformancePlan,
                        ipcPayload,
                        async () => (object)await V4MaximumPerformanceCoordinator.Instance.GeneratePlanAsync(1, profile).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;
                }

                case "core-optimization:execute":
                case "v4:maxperf-execute":
                {
                    string profile = GetPayloadString(root, "workloadProfile") ?? "Gaming";
                    var selected = ReadStringArray(root, "selectedIds");
                    var approvedHighRiskIds = ReadStringArray(root, "approvedHighRiskIds");
                    bool hasCoreConvergence = selected.Count == 0 || selected.Contains("core", StringComparer.OrdinalIgnoreCase);
                    int passes = hasCoreConvergence ? 4 : 1;
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string ipcPayload = JsonSerializer.Serialize(new
                    {
                        MaxPasses = passes,
                        WorkloadProfile = profile,
                        IsCustomSelection = selected.Count > 0,
                        SelectedCandidateIds = selected,
                        ApprovedHighRiskCandidateIds = approvedHighRiskIds,
                        CallerIsElevated = callerElevated
                    }, JsonOptions);
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.V4ExecuteFullOptimization,
                        ipcPayload,
                        async () =>
                        {
                            var res = await V4MaximumPerformanceCoordinator.Instance.ExecuteFullOptimizationAsync(
                                maxPasses: passes,
                                workloadProfile: profile,
                                isCustomSelection: selected.Count > 0,
                                selectedCandidateIds: selected.Count > 0 ? selected : null,
                                ct: ct,
                                callerIsElevated: callerElevated,
                                approvedHighRiskCandidateIds: approvedHighRiskIds.Count > 0 ? approvedHighRiskIds : null).ConfigureAwait(false);
                            if (!res.Success && string.Equals(res.ResultState, "ABORTED", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.StopReason) ? "Core Optimization execution aborted by safety invariant." : res.StopReason);
                            return (object)res;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "core-optimization:rollback":
                case "v4:maxperf-rollback":
                {
                    string batchId = GetPayloadString(root, "batchId") ?? string.Empty;
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.V4RollbackMaximumPerformance,
                        batchId,
                        async () =>
                        {
                            return await Task.Run(() =>
                            {
                                var coordinator = V4MaximumPerformanceCoordinator.Instance;
                                bool ok = coordinator.RollbackOptimization(batchId, out int restored, out int failed, out string msg);
                                if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? $"Core Optimization rollback failed ({failed} failed)." : msg);
                                return (object)new { success = true, batchId, restoredCount = restored, failedCount = failed, message = msg };
                            }, ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "v4:recommendations-scan":
                    ReplyOk(requestId, await MasterRecommendationEngine.Instance.GenerateRecommendationsAsync(forceRescan: true, ct: ct).ConfigureAwait(false));
                    return;

                case "v4:recommendations-execute":
                {
                    string recId = GetPayloadString(root, "id") ?? string.Empty;
                    ReplyOk(requestId, await MasterExecutionCoordinator.Instance.ExecuteRecommendationAsync(recId, ct).ConfigureAwait(false));
                    return;
                }

                default:
                    if (requestId != null)
                        ReplyError(requestId, $"Unsupported host bridge action '{action}'.");
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            if (requestId != null)
                ReplyError(requestId, $"Operation '{action}' cancelled.");
        }
        catch (Exception ex)
        {
            if (requestId != null)
                ReplyError(requestId, ex.Message);
        }
    }

    private static (bool IsAvailable, string StatusReason, DateTime CheckedAt) _cachedSysRestore = (false, "", DateTime.MinValue);
    private static readonly object _srLock = new();

    private static (bool IsAvailable, string StatusReason) GetCachedSystemRestoreAvailability()
    {
        lock (_srLock)
        {
            if (DateTime.UtcNow - _cachedSysRestore.CheckedAt < TimeSpan.FromSeconds(60))
            {
                return (_cachedSysRestore.IsAvailable, _cachedSysRestore.StatusReason);
            }
        }

        try
        {
            // Fast registry preflight check first: if DisableSR is set in Group Policy or CurrentVersion, we know it's disabled in <1ms without WMI
            using (var polKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore"))
            {
                if (polKey != null && polKey.GetValue("DisableSR") is int d && d == 1)
                {
                    lock (_srLock)
                    {
                        _cachedSysRestore = (false, "System Protection is disabled by Windows Group Policy (DisableSR = 1).", DateTime.UtcNow);
                        return (_cachedSysRestore.IsAvailable, _cachedSysRestore.StatusReason);
                    }
                }
            }

            var sr = WindowsSystemRestoreEngine.Instance.CheckSystemRestoreAvailability();
            lock (_srLock)
            {
                _cachedSysRestore = (sr.IsAvailable, sr.StatusReason, DateTime.UtcNow);
                return (sr.IsAvailable, sr.StatusReason);
            }
        }
        catch (Exception ex)
        {
            return (false, $"System Restore check failed: {ex.Message}");
        }
    }

    private static bool TryProbeLocalMachineSubKey(string subKey)
    {
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, false);
            return key != null;
        }
        catch { return false; }
    }

    private static bool TryProbeCurrentUserSubKey(string subKey)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, false);
            return key != null;
        }
        catch { return false; }
    }

    private static string InjectJsonPropertyIfMissing(string rawJson, string propName, bool value)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson) as System.Text.Json.Nodes.JsonObject
                       ?? new System.Text.Json.Nodes.JsonObject();
            if (!node.ContainsKey(propName))
                node[propName] = value;
            return node.ToJsonString();
        }
        catch
        {
            return rawJson;
        }
    }

    private static bool HasStructuredPerOpReport(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return doc.RootElement.TryGetProperty("operations", out var ops) && ops.ValueKind == JsonValueKind.Array
                || doc.RootElement.TryGetProperty("Operations", out var opsP) && opsP.ValueKind == JsonValueKind.Array
                || doc.RootElement.TryGetProperty("completedActions", out var ca) && ca.ValueKind == JsonValueKind.Array
                || doc.RootElement.TryGetProperty("CompletedActions", out var caP) && caP.ValueKind == JsonValueKind.Array
                || doc.RootElement.TryGetProperty("tasks", out var t) && t.ValueKind == JsonValueKind.Array
                || doc.RootElement.TryGetProperty("Tasks", out var tP) && tP.ValueKind == JsonValueKind.Array
                || (doc.RootElement.TryGetProperty("operationId", out _) && doc.RootElement.TryGetProperty("finalState", out _))
                || (doc.RootElement.TryGetProperty("OperationId", out _) && doc.RootElement.TryGetProperty("FinalState", out _));
        }
        catch { return false; }
    }

    private static string? TryExtractJsonErrorMessage(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var prop in new[] { "error", "Error", "errorMessage", "ErrorMessage", "abortReason", "AbortReason", "message", "Message" })
            {
                if (doc.RootElement.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
        }
        catch { }
        return null;
    }

    private async Task<object> BuildHostHandshakePayloadAsync(CancellationToken ct, string? reconnectDiagnostic = null)
    {
        var sw = Stopwatch.StartNew();
        var snap = await _ipc.CheckHealthAsync(ct).ConfigureAwait(false);
        bool isElevated = SystemPowerOperations.IsCurrentProcessElevated();
        bool canMutateSystem = snap.Healthy || isElevated;

        bool coreReady = false;
        bool backupReady = false;
        bool settingsReady = false;
        bool autoReady = false;
        bool sysRestoreAvail = false;
        string sysRestoreReason = string.Empty;
        bool ramHiveReadable = false;
        bool ramHardwareDetected = false;
        bool gpuDetected = false;
        bool inputHiveReadable = false;
        bool powerSchemesReadable = false;
        bool storageDrivesReady = false;
        string? probeError = null;

        try
        {
            coreReady = Directory.Exists(ResolveProfilesDirectory()) || typeof(OneClickOptimizationEngine) != null;
            _ = _backupManager.GetSummaryStats();
            backupReady = true;
            _ = UnifiedSettingsStore.LoadSafe();
            settingsReady = true;
            _ = AutoOptimizeEngine.Instance.GetStateSnapshot();
            autoReady = true;
            var sr = GetCachedSystemRestoreAvailability();
            sysRestoreAvail = sr.IsAvailable;
            sysRestoreReason = sr.StatusReason;

            ramHiveReadable = TryProbeLocalMachineSubKey(@"SYSTEM\CurrentControlSet\Control");
            ramHardwareDetected = MachineRegistryValueEngine.Instance.TryResolveCurrentRamTier(out _, out _, out _, out _);
            var gpuHw = GpuRegistryValueEngine.Instance.DetectGpuHardware();
            gpuDetected = gpuHw != null && (!string.IsNullOrWhiteSpace(gpuHw.Name) || !string.IsNullOrWhiteSpace(gpuHw.VendorName));
            inputHiveReadable = TryProbeCurrentUserSubKey(@"Control Panel\Mouse") || TryProbeCurrentUserSubKey(@"Control Panel\Keyboard");
            powerSchemesReadable = TryProbeLocalMachineSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes");
            storageDrivesReady = DriveInfo.GetDrives().Any(d => d.IsReady) && Directory.Exists(Path.GetTempPath());
        }
        catch (Exception ex)
        {
            probeError = ex.Message;
        }

        sw.Stop();
        bool hostEngineReady = coreReady && backupReady && settingsReady && autoReady;
        bool overallHealthy = snap.Healthy || hostEngineReady;
        string hostVersion = typeof(OperationsBridgeHandler).Assembly.GetName().Version?.ToString() ?? "4.0.1";
        string reportedVersion = !string.IsNullOrWhiteSpace(snap.ServiceVersion) ? snap.ServiceVersion : hostVersion;
        string mode = snap.Healthy ? "windows-service" : "desktop-host-engine";
        string baseMsg = snap.Healthy
            ? snap.Message
            : overallHealthy
                ? (isElevated
                    ? "Desktop Host Backend online (elevated in-process Core Optimization engines active; background service pipe offline)"
                    : "Desktop Host Backend online (in-process Core Optimization engines active; service pipe offline — admin-only actions require elevation)")
                : $"Backend subsystem initialization failed: {probeError ?? "unknown error"}";
        string message = !string.IsNullOrWhiteSpace(reconnectDiagnostic) && !snap.Healthy
            ? $"{baseMsg} · Reconnect check: {reconnectDiagnostic}"
            : baseMsg;

        bool interactiveDesktop = Environment.UserInteractive;
        string writeMode = snap.Healthy ? "windows-service" : isElevated ? "host-elevated" : "elevation-required";

        var features = new Dictionary<string, object>
        {
            ["windowsServicePipe"] = new { available = snap.Healthy, mode = snap.Healthy ? "connected" : "offline", reason = snap.Message },
            ["ramRegistry"] = new
            {
                available = ramHiveReadable && ramHardwareDetected && canMutateSystem,
                mode = !ramHiveReadable ? "registry-inaccessible" : !ramHardwareDetected ? "hardware-unverified" : writeMode,
                reason = !ramHiveReadable
                    ? "HKLM SYSTEM Control registry key is inaccessible."
                    : !ramHardwareDetected
                        ? "HARDWARE DETECTION UNAVAILABLE — Physical RAM size could not be verified or matched to a supported tier."
                        : !canMutateSystem
                            ? "Background service offline and host lacks Administrator elevation."
                            : "Verified HKLM Control registry and RAM hardware probes active."
            },
            ["gpuRegistry"] = new
            {
                available = gpuDetected && canMutateSystem,
                mode = !gpuDetected ? "hardware-unavailable" : writeMode,
                reason = !gpuDetected
                    ? "No compatible GPU display adapter detected."
                    : !canMutateSystem
                        ? "Background service offline and host lacks Administrator elevation."
                        : "GPU display hardware and driver registry provider ready."
            },
            ["inputOptimizer"] = new
            {
                available = interactiveDesktop && inputHiveReadable,
                mode = interactiveDesktop && inputHiveReadable ? "interactive-hkcu" : "session-unavailable",
                reason = !interactiveDesktop ? "Requires interactive Windows desktop session." : inputHiveReadable ? "HKCU Mouse/Keyboard and Win32 raw input ready." : "HKCU Control Panel keys unavailable."
            },
            ["registryTweaks"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "Registry optimization provider ready." : "Requires background service or elevation." },
            ["startupManager"] = new { available = interactiveDesktop || snap.Healthy, mode = snap.Healthy ? "service-merged" : "host-hkcu" },
            ["serviceManager"] = new { available = canMutateSystem, mode = snap.Healthy ? "windows-service" : isElevated ? "host-elevated" : "read-only", reason = canMutateSystem ? "Service Control Manager read/write ready." : "Read-only; requires background service or elevation to mutate services." },
            ["networkOptimizer"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "Network stack optimizer ready." : "Requires background service or elevation." },
            ["storageCleaner"] = new { available = storageDrivesReady, mode = canMutateSystem ? writeMode : "user-temp-only", reason = storageDrivesReady ? "Storage drives and cleanup targets accessible." : "No ready fixed drives found." },
            ["debloatCenter"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "AppX & Debloat provider ready." : "Requires background service or elevation." },
            ["emulatorDebloater"] = new { available = true, mode = snap.Healthy ? "windows-service" : "host-adb", reason = "ADB and emulator instance scanner ready." },
            ["aiProcessKiller"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "Adaptive process manager ready." : "Requires background service or elevation." },
            ["workloadMonitor"] = new { available = interactiveDesktop, mode = interactiveDesktop ? "foreground-etw" : "session-blocked" },
            ["biosSafe"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "BIOS Safe & firmware guidance engine ready." : "Requires background service or elevation." },
            ["apex"] = new { available = coreReady && canMutateSystem, mode = writeMode, reason = coreReady && canMutateSystem ? "APEX multi-profile engine ready." : "Requires profiles & service/elevation." },
            ["coreOptimization"] = new { available = coreReady && canMutateSystem, mode = writeMode, reason = coreReady && canMutateSystem ? "Core Optimization coordinator ready." : "Requires profiles & service/elevation." },
            ["oneClick"] = new { available = coreReady && canMutateSystem, mode = writeMode, reason = coreReady && canMutateSystem ? "One-Click optimizer ready." : "Requires profiles & service/elevation." },
            ["backupAndRestore"] = new { available = backupReady, mode = snap.Healthy ? "service" : "host" },
            ["systemRestore"] = new { available = sysRestoreAvail, mode = isElevated ? "enabled" : "elevation-required", reason = sysRestoreReason },
            ["rawInputLatency"] = new { available = interactiveDesktop, mode = interactiveDesktop ? "win32-wm-input" : "session0-blocked" },
            ["etwDpcTelemetry"] = new { available = isElevated, mode = isElevated ? "kernel-etw" : "partial-non-elevated" },
            ["presentMonBenchmark"] = new { available = interactiveDesktop, mode = interactiveDesktop ? "etw-dxgi-orchestrator" : "session0-blocked" },
            ["uefiReboot"] = new { available = isElevated, mode = isElevated ? "bcdedit-firmware" : "elevation-required" },
            ["powerPlans"] = new { available = powerSchemesReadable && canMutateSystem, mode = powerSchemesReadable ? "powercfg-engine" : "registry-unavailable", reason = powerSchemesReadable ? "Windows PowerSchemes provider ready." : "PowerSchemes registry hive unavailable." },
            ["autoOptimizeScheduler"] = new { available = autoReady, mode = "persistent-engine" },
            ["unifiedSettings"] = new { available = settingsReady, mode = "programdata-store" },
            ["systemTools"] = new { available = canMutateSystem, mode = writeMode, reason = canMutateSystem ? "System tools orchestrator ready." : "Requires background service or elevation." }
        };

        return new
        {
            healthy = overallHealthy,
            hostConnected = true,
            hostEngineReady,
            serviceConnected = snap.Healthy,
            backendMode = mode,
            state = overallHealthy ? (snap.Healthy ? "connected" : "host_connected") : "disconnected",
            protocolVersion = "v2",
            version = reportedVersion,
            serviceVersion = snap.ServiceVersion,
            hostVersion,
            pipeName = snap.PipeName,
            isElevated,
            message,
            latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            capabilities = snap.Handshake?.Capabilities ?? new List<string>(features.Keys),
            features
        };
    }

    private async Task ReplyServiceHealthAsync(string requestId, CancellationToken ct)
    {
        var payload = await BuildHostHandshakePayloadAsync(ct).ConfigureAwait(false);
        _postJson(JsonSerializer.Serialize(new
        {
            id = requestId,
            ok = true,
            result = payload
        }, JsonOptions));
    }

    private async Task RouteAutoOptimizeAsync(
        string? requestId,
        IpcMessageType ipcType,
        string? ipcPayload,
        Func<Task<object>> portableFallback,
        CancellationToken ct,
        Action<IpcResponse>? onServiceProgress = null,
        Action<object?>? onSuccess = null)
    {
        var scmState = ServiceIpcClient.InspectScmState();
        var outcome = await _ipc.SendDetailedAsync(ipcType, ipcPayload, null, onServiceProgress, ct).ConfigureAwait(false);
        if (outcome.PipeReachable || outcome.MayHaveMutated)
        {
            if (outcome.Response.Success)
            {
                object? parsed = string.IsNullOrWhiteSpace(outcome.Response.Data)
                    ? new { ok = true, success = true }
                    : TryParseRawJsonOrString(outcome.Response.Data);
                try { onSuccess?.Invoke(parsed); } catch { }
                ReplyOk(requestId, parsed);
            }
            else
            {
                string err = outcome.Response.ErrorMessage
                    ?? TryExtractJsonErrorMessage(outcome.Response.Data)
                    ?? $"Auto Optimize operation '{ipcType}' failed.";
                ReplyError(requestId, err);
            }
            return;
        }

        // Strict service ownership when BiosOptimizer.Service is installed (never silently fall back to duplicate/local scheduling)
        if (scmState != ServiceScmState.NotInstalled)
        {
            ReplyError(requestId, $"The background engine is unavailable ({scmState}). Cannot execute '{ipcType}'.");
            return;
        }

        try
        {
            object directResult = await portableFallback().ConfigureAwait(false);
            try { onSuccess?.Invoke(directResult); } catch { }
            ReplyOk(requestId, directResult);
        }
        catch (Exception ex)
        {
            ReplyError(requestId, ex.Message);
        }
    }

    private void EmitAutoOptimizeProgress(AutoOptimizeStateSnapshot snap)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "auto:progress",
                state = snap
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void EmitAutoOptimizeProgressRaw(string snapshotJson)
    {
        try
        {
            var parsed = TryParseRawJsonOrString(snapshotJson);
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "auto:progress",
                state = parsed
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private async Task RouteIpcWithFallbackAsync(
        string? requestId,
        IpcMessageType ipcType,
        string? ipcPayload,
        Func<Task<object>> directFallback,
        CancellationToken ct,
        Action<IpcResponse>? onServiceProgress = null)
    {
        var outcome = await _ipc.SendDetailedAsync(ipcType, ipcPayload, null, onServiceProgress, ct).ConfigureAwait(false);
        if (!outcome.PipeReachable && outcome.MayHaveMutated)
        {
            // Never fall back to in-process execution or report success after transmitting a potentially mutating request.
            string rawErr = outcome.Response.ErrorMessage
                ?? TryExtractJsonErrorMessage(outcome.Response.Data)
                ?? "Named pipe closed before completion confirmation was received.";
            ReplyError(
                requestId,
                $"IPC_DISCONNECTED_UNCERTAIN: The background engine did not finish in time for '{ipcType}' after transmitting request; target state may be partially updated. Reconnect and refresh before retrying. ({rawErr})");
            return;
        }
        if (outcome.PipeReachable || outcome.MayHaveMutated)
        {
            if (outcome.Response.Success)
            {
                object? parsed = string.IsNullOrWhiteSpace(outcome.Response.Data)
                    ? new { ok = true, success = true }
                    : TryParseRawJsonOrString(outcome.Response.Data);
                ReplyOk(requestId, parsed);
            }
            else if (!string.IsNullOrWhiteSpace(outcome.Response.Data) && HasStructuredPerOpReport(outcome.Response.Data))
            {
                // Service returned structured multi-operation accounting; preserve per-op outcomes for ResultModal
                object? parsed = TryParseRawJsonOrString(outcome.Response.Data);
                ReplyOk(requestId, parsed);
            }
            else if (!outcome.MayHaveMutated &&
                     ((outcome.Response.ErrorMessage ?? string.Empty).Contains("Session 0", StringComparison.OrdinalIgnoreCase) ||
                      (outcome.Response.ErrorMessage ?? string.Empty).Contains("interactive user", StringComparison.OrdinalIgnoreCase)))
            {
                // Only fall back for explicit Session-0 / interactive HKCU desktop isolation
                try
                {
                    object directResult = await directFallback().ConfigureAwait(false);
                    ReplyOk(requestId, directResult);
                }
                catch (Exception ex)
                {
                    ReplyError(requestId, ex.Message);
                }
            }
            else
            {
                string err = outcome.Response.ErrorMessage
                    ?? TryExtractJsonErrorMessage(outcome.Response.Data)
                    ?? $"Service operation '{ipcType}' failed without confirmed completion.";
                ReplyError(requestId, err);
            }
            return;
        }

        try
        {
            object directResult = await directFallback().ConfigureAwait(false);
            ReplyOk(requestId, directResult);
        }
        catch (Exception ex)
        {
            ReplyError(requestId, ex.Message);
        }
    }

    private async Task<object> ResolveAuthoritativeAutoOptSnapshotAsync(CancellationToken ct = default)
    {
        if (ServiceIpcClient.InspectScmState() != ServiceScmState.NotInstalled)
        {
            try
            {
                var aoOutcome = await _ipc.SendDetailedAsync(IpcMessageType.GetAutoOptimizeState, null, 3500, null, ct).ConfigureAwait(false);
                if (aoOutcome.PipeReachable && aoOutcome.Response.Success && !string.IsNullOrWhiteSpace(aoOutcome.Response.Data))
                {
                    return TryParseRawJsonOrString(aoOutcome.Response.Data);
                }
            }
            catch { }
        }
        return AutoOptimizeEngine.Instance.GetStateSnapshot();
    }

    private static bool PayloadChangesAutoOptimize(string rawPayload)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawPayload);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("autoOptimizationEnabled", out _);
        }
        catch
        {
            return false;
        }
    }

    private async Task SyncHostBridgesToSavedPoliciesAsync(bool broadcast = false, CancellationToken ct = default)
    {
        try
        {
            var s = UnifiedSettingsStore.LoadSafe();
            if (ServiceIpcClient.InspectScmState() == ServiceScmState.NotInstalled)
                AutoOptimizeEngine.Instance.SyncWithGlobalConfig(s);
            if (!s.AiEnabled || !s.AiFeatures.Workload || !s.Policies.Workload)
                await _workload.StopAndRevertAllAsync().ConfigureAwait(false);
            bool pkEnabled = s.AiOptimizationEnabled && s.AiFeatures.ProcessKiller;
            _adaptiveProcessManager.SetManualSessionOverride(pkEnabled);
            _adaptiveProcessManager.SetRuntimePausedByMaster(!pkEnabled);
            if (pkEnabled)
                BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("PolicySync");
            HostBackgroundSupervisor.Instance.RefreshTrayStatus();
            if (broadcast)
            {
                object aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                BroadcastGlobalConfig(s, aoSnap);
                var pkPayload = JsonSerializer.Serialize(new
                {
                    type = "event",
                    @event = "ai-process-killer:status-changed",
                    status = _adaptiveProcessManager.GetStatus()
                }, JsonOptions);
                _postJson(pkPayload);
            }
        }
        catch { }
    }

    private TierEngine CreateTierEngine()
    {
        var services = new ServiceCollection();

        services.AddSingleton<IWorkloadDetector, EmulatorWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, AdobeWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, TopazWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, GameWorkloadDetector>();

        services.AddSingleton<IProfileRepository>(_ => new ProfileRepository(ResolveProfilesDirectory()));
        services.AddSingleton<IEnvironmentDetector>(sp => new EnvironmentDetector(sp.GetServices<IWorkloadDetector>()));
        services.AddSingleton<IProcessSnapshot, ProcessSnapshot>();
        services.AddSingleton<ISafetyPolicy, ProtectedTargetsPolicy>();
        services.AddSingleton<IVerificationEngine, VerificationEngine>();

        services.AddSingleton<IServiceManager, BiosOptimizer.CLI.Adapters.WindowsServiceManager>();
        services.AddSingleton<IRegistryManager, BiosOptimizer.CLI.Adapters.WindowsRegistryManager>();
        services.AddSingleton<IScheduledTaskManager, BiosOptimizer.CLI.Adapters.WindowsScheduledTaskManager>();
        services.AddSingleton<IStartupManager, BiosOptimizer.CLI.Adapters.WindowsStartupManager>();
        services.AddSingleton<IPackageManager, BiosOptimizer.CLI.Adapters.WindowsPackageManager>();
        services.AddSingleton<IAcpiEvaluator, NullAcpiEvaluator>();
        services.AddSingleton<IProviderManager, ProviderManager>();
        services.AddSingleton<IBackupManager>(_backupManager);

        List<Type> handlerTypes = typeof(IActionHandler).Assembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(IActionHandler).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        foreach (Type handlerType in handlerTypes)
        {
            services.AddSingleton(typeof(IActionHandler), handlerType);
        }

        services.AddSingleton<IActionRegistry>(sp =>
        {
            var registry = new ActionRegistry();
            foreach (var handler in sp.GetServices<IActionHandler>())
            {
                registry.RegisterHandler(handler);
            }
            return registry;
        });

        services.AddSingleton<TierEngine>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var actionRegistry = provider.GetRequiredService<IActionRegistry>();
        int registeredCount = provider.GetServices<IActionHandler>().Count();
        if (registeredCount != handlerTypes.Count)
        {
            throw new InvalidOperationException(
                $"Host fallback DI registration incomplete: expected {handlerTypes.Count} IActionHandler implementations, registered {registeredCount}.");
        }

        return provider.GetRequiredService<TierEngine>();
    }

    private UniversalEligibilityEngine CreateUniversalEligibilityEngine()
    {
        var services = new ServiceCollection();

        services.AddSingleton<IWorkloadDetector, EmulatorWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, AdobeWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, TopazWorkloadDetector>();
        services.AddSingleton<IWorkloadDetector, GameWorkloadDetector>();

        services.AddSingleton<IProfileRepository>(_ => new ProfileRepository(ResolveProfilesDirectory()));
        services.AddSingleton<IEnvironmentDetector>(sp => new EnvironmentDetector(sp.GetServices<IWorkloadDetector>()));
        services.AddSingleton<IProcessSnapshot, ProcessSnapshot>();
        services.AddSingleton<ISafetyPolicy, ProtectedTargetsPolicy>();
        services.AddSingleton<IVerificationEngine, VerificationEngine>();

        services.AddSingleton<IServiceManager, BiosOptimizer.CLI.Adapters.WindowsServiceManager>();
        services.AddSingleton<IRegistryManager, BiosOptimizer.CLI.Adapters.WindowsRegistryManager>();
        services.AddSingleton<IScheduledTaskManager, BiosOptimizer.CLI.Adapters.WindowsScheduledTaskManager>();
        services.AddSingleton<IStartupManager, BiosOptimizer.CLI.Adapters.WindowsStartupManager>();
        services.AddSingleton<IPackageManager, BiosOptimizer.CLI.Adapters.WindowsPackageManager>();
        services.AddSingleton<IAcpiEvaluator, NullAcpiEvaluator>();
        services.AddSingleton<IProviderManager, ProviderManager>();
        services.AddSingleton<IBackupManager>(_backupManager);

        List<Type> handlerTypes = typeof(IActionHandler).Assembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(IActionHandler).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        foreach (Type handlerType in handlerTypes)
        {
            services.AddSingleton(typeof(IActionHandler), handlerType);
        }

        services.AddSingleton<IActionRegistry>(sp =>
        {
            var registry = new ActionRegistry();
            foreach (var handler in sp.GetServices<IActionHandler>())
            {
                registry.RegisterHandler(handler);
            }
            return registry;
        });

        services.AddSingleton<TierEngine>();
        services.AddSingleton<UniversalEligibilityEngine>();

        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<UniversalEligibilityEngine>();
    }

    private static object BuildStructuredSystemInfoPayload()
    {
        var hw = HardwareDetectionService.Instance.GetSnapshot(forceRefresh: false);
        var quick = HardwareProfiler.GetQuickProfile(forceRefresh: false);
        var gpus = DxgiGpuReader.EnumerateAdapters();
        var diag = new SystemDiagnosticsReader().ReadCompleteDiagnostics();
        var kernel = HardwareTelemetryCollector.Instance.CollectSnapshot();

        var primaryGpu = hw.PrimaryGpu;
        var primaryDxgi = gpus.Find(g => g.IsDedicatedGpu) ?? gpus.FirstOrDefault();

        bool? virtEnabled = null;
        if (!string.IsNullOrWhiteSpace(diag.Cpu.Virtualization) &&
            !diag.Cpu.Virtualization.Equals("Unavailable", StringComparison.OrdinalIgnoreCase))
        {
            virtEnabled = diag.Cpu.Virtualization.Contains("Enabled", StringComparison.OrdinalIgnoreCase);
        }

        bool? secureBoot = diag.Security.SecureBootStatus switch
        {
            "GOOD" => true,
            "WARNING" => false,
            _ => (bool?)null
        };
        bool? tpmEnabled = diag.Security.TpmStatus switch
        {
            "GOOD" => true,
            "WARNING" => false,
            _ => (bool?)null
        };
        bool? defenderEnabled = diag.Security.DefenderStatus switch
        {
            "GOOD" => true,
            "WARNING" => false,
            _ => (bool?)null
        };
        bool? hvciEnabled = !string.IsNullOrWhiteSpace(diag.Security.CoreIsolationDetail) &&
                            !diag.Security.CoreIsolationDetail.Equals("Unavailable", StringComparison.OrdinalIgnoreCase)
            ? diag.Security.CoreIsolationDetail.Contains("Active", StringComparison.OrdinalIgnoreCase)
            : (bool?)null;

        string ramSpec = !string.IsNullOrWhiteSpace(hw.Memory.SpecFormatted) &&
                         !hw.Memory.SpecFormatted.Equals("System Memory", StringComparison.OrdinalIgnoreCase)
            ? hw.Memory.SpecFormatted
            : string.Join(" ", new[] { diag.Memory.MemoryType, diag.Memory.SpeedText }.Where(x => !string.IsNullOrWhiteSpace(x) && x != "Unknown"));
        if (string.IsNullOrWhiteSpace(ramSpec)) ramSpec = "Unavailable";

        string powerSource = diag.Power.HasBattery
            ? (diag.Power.AcConnected ? "AC Power (Charging / Plugged)" : $"Battery ({diag.Power.BatteryPercentage}%)")
            : (diag.Power.AcConnected ? "AC Power (Desktop)" : diag.Power.BatteryStatus);

        string cpuFreqText = !string.IsNullOrWhiteSpace(diag.Cpu.BaseClock) && diag.Cpu.BaseClock != "Standard Frequency"
            ? $"{diag.Cpu.BaseClock} / {diag.Cpu.MaxClock}"
            : (kernel.CpuClockMhz.HasValue ? $"{kernel.CpuClockMhz.Value:F0} MHz / {(kernel.CpuMaxClockMhz ?? kernel.CpuClockMhz.Value):F0} MHz" : "Unavailable");

        string canonicalOsBuild = hw.Windows.Ubr > 0
            ? $"{hw.Windows.BuildNumber}.{hw.Windows.Ubr}"
            : (!string.IsNullOrWhiteSpace(diag.Windows.OsBuild) ? diag.Windows.OsBuild : hw.Windows.BuildNumber);

        var flatHardware = new
        {
            cpuName = hw.Cpu.Name,
            physicalCores = hw.Cpu.PhysicalCores,
            logicalProcessors = hw.Cpu.LogicalProcessors,
            pCores = hw.Cpu.PerformanceCores,
            eCores = hw.Cpu.EfficientCores,
            isHybridCpu = hw.Cpu.IsHybridCpu,
            cpuTopology = hw.Cpu.TopologySummary,
            cpuFrequency = cpuFreqText,
            cpuMaxClock = diag.Cpu.MaxClock,
            cpuL3Cache = diag.Cpu.L3Cache,
            virtualizationEnabled = virtEnabled,
            ramInstalledGb = hw.Memory.InstalledPhysicalGb,
            ramUsableGb = hw.Memory.UsablePhysicalGb,
            ramReservedGb = hw.Memory.HardwareReservedGb,
            ramSpec,
            ramChannels = !string.IsNullOrWhiteSpace(hw.Memory.ChannelMode) && hw.Memory.ChannelMode != "Unknown"
                ? hw.Memory.ChannelMode
                : diag.Memory.ChannelConfig,
            virtualMemoryAvailable = diag.Memory.VirtualMemoryText,
            gpuName = primaryDxgi?.Description ?? primaryGpu.Name,
            vendorName = primaryGpu.VendorName,
            gpuDriverVersion = primaryGpu.DriverVersion,
            driverVersion = primaryGpu.DriverVersion,
            driverDate = primaryGpu.DriverDate,
            wddmVersion = diag.Graphics.WddmVersion,
            osName = hw.Windows.FullDisplayString,
            osVersion = hw.Windows.EditionAndVersion,
            osFamily = hw.Windows.OsFamily,
            osEdition = hw.Windows.Edition,
            osDisplayVersion = hw.Windows.DisplayVersion,
            osBuild = canonicalOsBuild,
            windowsVersion = hw.Windows.EditionAndVersion,
            motherboard = string.IsNullOrWhiteSpace(hw.Motherboard)
                ? $"{diag.Motherboard.Manufacturer} {diag.Motherboard.Model}".Trim()
                : hw.Motherboard,
            baseBoard = $"{diag.Motherboard.Manufacturer} {diag.Motherboard.Model}".Trim(),
            biosVersion = string.IsNullOrWhiteSpace(diag.Motherboard.BiosVendor)
                ? hw.BiosVersion
                : $"{diag.Motherboard.BiosVersion} ({diag.Motherboard.BiosVendor})".Trim(),
            firmwareType = diag.Motherboard.FirmwareType,
            tpmStatus = diag.Motherboard.TpmStatus,
            tpmEnabled,
            secureBoot,
            defenderEnabled,
            hvciEnabled,
            powerSource,
            batteryHealth = diag.Power.HasBattery ? diag.Power.BatteryHealth : "Desktop / No Battery",
            powerPlan = diag.Windows.PowerPlan,
            networkAdapter = diag.Network.ActiveAdapterName,
            networkSpeed = !string.IsNullOrWhiteSpace(diag.Network.LinkSpeed) && diag.Network.LinkSpeed != "Unavailable"
                ? $"{diag.Network.ConnectionType} · {diag.Network.LinkSpeed}"
                : diag.Network.ConnectionType,
            ipv4Address = diag.Network.Ipv4Address,
            storageModel = diag.Storage.PrimaryStorageModel,
            windows = hw.Windows,
            memory = hw.Memory,
            cpu = hw.Cpu
        };

        return new
        {
            hardware = flatHardware,
            snapshot = hw,
            quick,
            gpus,
            diagnostics = diag
        };
    }

    private static string ResolveProfilesDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "profiles"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "profiles")),
            Path.Combine(Directory.GetCurrentDirectory(), "profiles"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ErrorOptimizer", "profiles")
        };

        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir))
                return dir;
        }
        return candidates[0];
    }

    private static object? TryParseRawJsonOrString(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
        catch
        {
            return raw;
        }
    }

    private static bool TryGetPayload(JsonElement root, out JsonElement payload)
    {
        if (root.TryGetProperty("payload", out payload) && payload.ValueKind == JsonValueKind.Object)
            return true;
        payload = default;
        return false;
    }

    private static string? GetPayloadString(JsonElement root, string propName)
    {
        if (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty(propName, out var val) && val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }
        return root.TryGetProperty(propName, out var top) && top.ValueKind == JsonValueKind.String
            ? top.GetString()
            : null;
    }

    private static string? ExtractPayloadJson(JsonElement root) =>
        root.TryGetProperty("payload", out var p) ? p.GetRawText() : null;

    private static List<string> ReadStringArray(JsonElement root, string propName)
    {
        var list = new List<string>();
        JsonElement target = default;
        if (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object && p.TryGetProperty(propName, out var arr))
            target = arr;
        else if (root.TryGetProperty(propName, out var topArr))
            target = topArr;

        if (target.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in target.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
        }
        return list;
    }

    private void ReplyOk(string? requestId, object? result)
    {
        if (requestId == null || _disposed) return;
        _postJson(JsonSerializer.Serialize(new { id = requestId, ok = true, result }, JsonOptions));
    }

    private void ReplyError(string? requestId, string error)
    {
        if (requestId == null || _disposed) return;
        _postJson(JsonSerializer.Serialize(new { id = requestId, ok = false, error }, JsonOptions));
    }

    private sealed record CachedSystemRestoreState(
        DateTime CapturedUtc,
        bool IsAvailable,
        string AvailabilityReason,
        bool IsEnabled,
        string Drive,
        string ProtectionReason);

    private readonly object _srCacheLock = new();
    private CachedSystemRestoreState? _srStatusCache;
    private (DateTime CapturedUtc, List<SystemRestorePointItem> Items)? _srPointsCache;

    private void InvalidateSystemRestoreCache()
    {
        lock (_srCacheLock)
        {
            _srStatusCache = null;
            _srPointsCache = null;
        }
    }

    private CachedSystemRestoreState GetCachedSystemRestoreSnapshot(bool forceRefresh = false)
    {
        lock (_srCacheLock)
        {
            if (!forceRefresh && _srStatusCache != null && (DateTime.UtcNow - _srStatusCache.CapturedUtc) < TimeSpan.FromSeconds(60))
                return _srStatusCache;

            var probed = RunOnBoundedMtaThread(
                () =>
                {
                    var (avail, reason) = WindowsSystemRestoreEngine.Instance.CheckSystemRestoreAvailability();
                    var (enabled, drive, protReason) = WindowsSystemRestoreEngine.Instance.CheckSystemProtectionStatus();
                    return new CachedSystemRestoreState(DateTime.UtcNow, avail, reason, enabled, drive, protReason);
                },
                TimeSpan.FromSeconds(10),
                new CachedSystemRestoreState(
                    DateTime.UtcNow,
                    false,
                    "Timed out querying Windows System Restore availability.",
                    false,
                    Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:",
                    "Timed out querying System Protection status."));

            _srStatusCache = probed;
            return probed;
        }
    }

    private List<SystemRestorePointItem> GetCachedRestorePoints(bool forceRefresh = false)
    {
        lock (_srCacheLock)
        {
            if (!forceRefresh && _srPointsCache.HasValue && (DateTime.UtcNow - _srPointsCache.Value.CapturedUtc) < TimeSpan.FromSeconds(60))
                return _srPointsCache.Value.Items;

            var list = RunOnBoundedMtaThread(
                () => WindowsSystemRestoreEngine.Instance.EnumerateRestorePoints(),
                TimeSpan.FromSeconds(12),
                new List<SystemRestorePointItem>());

            _srPointsCache = (DateTime.UtcNow, list);
            return list;
        }
    }

    private static T RunOnBoundedMtaThread<T>(Func<T> work, TimeSpan timeout, T fallbackOnTimeout)
    {
        T result = fallbackOnTimeout;
        Exception? captured = null;
        var done = new ManualResetEventSlim(false);
        int remainingOwners = 2;

        void ReleaseOwner()
        {
            if (Interlocked.Decrement(ref remainingOwners) == 0)
            {
                try { done.Dispose(); } catch { }
            }
        }

        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                try { done.Set(); } catch (ObjectDisposedException) { }
                ReleaseOwner();
            }
        })
        {
            IsBackground = true,
            Name = "EO-MtaWorker"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();

        bool signaled = false;
        try
        {
            signaled = done.Wait(timeout);
        }
        finally
        {
            ReleaseOwner();
        }

        if (!signaled)
        {
            return fallbackOnTimeout;
        }

        if (captured != null)
            throw new InvalidOperationException(captured.Message, captured);
        return result;
    }

    public void PauseBackgroundUiStreams()
    {
        if (_disposed) return;
        _telemetry.ResetSubscriptions();
    }

    private void EmitApexProgress(ApexProgressDto dto)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "apex:progress",
                percent = dto.Percent,
                stageName = dto.StageName,
                status = dto.Status,
                currentOperation = dto.CurrentOperation,
                completedCount = dto.CompletedCount,
                remainingCount = dto.RemainingCount,
                totalCount = dto.TotalCount,
                succeededCount = dto.SucceededCount,
                failedCount = dto.FailedCount,
                skippedCount = dto.SkippedCount,
                alreadyOptimalCount = dto.AlreadyOptimalCount,
                protectedCount = dto.ProtectedCount
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void EmitApexProgressFromIpc(IpcResponse resp)
    {
        if (string.IsNullOrWhiteSpace(resp.Data)) return;
        try
        {
            var dto = JsonSerializer.Deserialize<ApexProgressDto>(resp.Data, JsonOptions);
            if (dto != null)
            {
                EmitApexProgress(dto);
            }
        }
        catch { }
    }

    private void EmitOneClickProgress(OneClickProgressReport report)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "oneclick:progress",
                runId = report.RunId,
                stage = report.Stage,
                result = report.Result,
                operationId = report.OperationId,
                operationName = report.OperationName,
                currentAction = report.CurrentAction,
                actionStatus = report.ActionStatus,
                currentIndex = report.CurrentIndex,
                progressPercent = report.ProgressPercent,
                percent = report.ProgressPercent,
                completedCount = report.CompletedCount,
                remainingCount = report.RemainingCount,
                totalCount = report.TotalCount,
                succeededCount = report.SucceededCount,
                appliedCount = report.AppliedCount,
                verifiedCount = report.VerifiedCount,
                alreadyOptimalCount = report.AlreadyOptimalCount,
                failedCount = report.FailedCount,
                skippedCount = report.SkippedCount,
                requiresAdminCount = report.RequiresAdminCount,
                unsupportedCount = report.UnsupportedCount,
                bytesRecovered = report.BytesRecovered,
                operationStartedAtUtc = report.OperationStartedAtUtc,
                operationCompletedAtUtc = report.OperationCompletedAtUtc,
                readbackVerified = report.ReadbackVerified,
                failureReason = report.FailureReason,
                beforeState = report.BeforeState,
                afterState = report.AfterState,
                isRunning = report.IsRunning,
                isCompleted = report.IsCompleted,
                timestampUtc = report.TimestampUtc,
                operations = report.Operations
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void EmitOneClickProgressFromIpc(IpcResponse resp)
    {
        if (string.IsNullOrWhiteSpace(resp.Data)) return;
        try
        {
            var report = JsonSerializer.Deserialize<OneClickProgressReport>(resp.Data, JsonOptions);
            if (report != null)
            {
                EmitOneClickProgress(report);
            }
        }
        catch { }
    }

    private void EmitEmulatorDebloatProgress(int percent, string status)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "emulator-debloater:progress",
                percent,
                status
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private InstalledApplicationsService ResolveInstalledAppsService()
    {
        _installedApps ??= new InstalledApplicationsService(
            new BiosOptimizer.CLI.Adapters.WindowsPackageManager(),
            host: null,
            backupManager: _backupManager);
        return _installedApps;
    }

    private UnifiedDebloatService ResolveUnifiedDebloatService()
    {
        _unifiedDebloat ??= new UnifiedDebloatService(
            CreateUniversalEligibilityEngine(),
            ResolveInstalledAppsService());
        return _unifiedDebloat;
    }

    private void EmitDebloatProgress(int percent, string status)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "debloat:progress",
                percent,
                status
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void EmitDebloatProgressFromIpc(IpcResponse resp)
    {
        if (string.IsNullOrWhiteSpace(resp.Data)) return;
        try
        {
            using var doc = JsonDocument.Parse(resp.Data);
            int pct = doc.RootElement.TryGetProperty("percent", out var pEl) ? pEl.GetInt32() : 0;
            string st = doc.RootElement.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "" : "";
            EmitDebloatProgress(pct, st);
        }
        catch { }
    }

    private static object ToNetworkOperationDto(NetworkOperationResult r) => new
    {
        operationId = r.OperationId,
        targetId = r.TargetId,
        id = r.TargetId,
        name = r.TargetName,
        success = r.Success,
        errorCode = r.ErrorCode,
        errorMessage = r.ErrorMessage,
        message = r.Message,
        verifiedState = r.ReadBackResult,
        readBackResult = r.ReadBackResult,
        finalState = r.FinalState,
        rollbackAvailable = r.RollbackAvailable,
        requiresAdmin = r.RequiresAdmin,
        timestamp = r.Timestamp
    };

    private static object ToPowerOperationDto(PowerPlanOperationResult res) => new
    {
        success = res.Success,
        alreadyActive = res.AlreadyActive,
        name = res.ActiveSchemeName,
        guid = res.ActiveSchemeGuid,
        activeSchemeName = res.ActiveSchemeName,
        activeSchemeGuid = res.ActiveSchemeGuid,
        targetSchemeGuid = res.TargetSchemeGuid,
        beforeSchemeGuid = res.BeforeSchemeGuid,
        readbackSchemeGuid = res.ReadbackSchemeGuid,
        requestedSchemeName = res.RequestedSchemeName,
        win32ErrorCode = res.Win32ErrorCode,
        powercfgExitCode = res.PowercfgExitCode,
        powercfgStdErr = res.PowercfgStdErr,
        message = res.Message,
        verified = res.Verified,
        activeSchemeVerified = res.ActiveSchemeVerified,
        activationStatus = res.ActivationStatus,
        settingsTotal = res.SettingsTotal,
        settingsVerified = res.SettingsVerified,
        settingsUnsupported = res.SettingsUnsupported,
        settingsPlatformConstrained = res.SettingsPlatformConstrained,
        settingsFailed = res.SettingsFailed,
        verifiedSettingNames = res.VerifiedSettingNames,
        unsupportedSettingNames = res.UnsupportedSettingNames,
        platformConstrainedSettingNames = res.PlatformConstrainedSettingNames,
        failedSettingNames = res.FailedSettingNames,
        baseScheme = res.BaseSchemeUsed,
        modernStandby = res.ModernStandbyDetected,
        verifiedSettings = res.VerifiedSettings
    };

    private static object? ApplyInteractiveInputSpiIfNeeded(string rawJson)
    {
        try
        {
            var rootNode = System.Text.Json.Nodes.JsonNode.Parse(rawJson) as System.Text.Json.Nodes.JsonObject;
            if (rootNode == null) return TryParseRawJsonOrString(rawJson);

            var opsArray = rootNode["operations"] as System.Text.Json.Nodes.JsonArray;
            if (opsArray == null || opsArray.Count == 0)
                return TryParseRawJsonOrString(rawJson);

            bool anySpiFailure = false;
            int spiSuccessDelta = 0;
            int spiFailureDelta = 0;

            foreach (var itemNode in opsArray)
            {
                if (itemNode is not System.Text.Json.Nodes.JsonObject opObj) continue;

                bool applied = opObj["applied"]?.GetValue<bool>() == true;
                string canonicalId = opObj["canonicalId"]?.GetValue<string>() ?? opObj["id"]?.GetValue<string>() ?? string.Empty;
                string apiResult = opObj["apiResult"]?.GetValue<string>() ?? string.Empty;
                string targetVal = opObj["targetValue"]?.GetValue<string>() ?? string.Empty;

                if (!applied || string.IsNullOrWhiteSpace(canonicalId)) continue;
                if (!string.Equals(apiResult, "DEFERRED_TO_INTERACTIVE_SESSION", StringComparison.OrdinalIgnoreCase)) continue;
                if (!InputOptimizerEngine.SupportsLiveInteractiveSpi(canonicalId)) continue;

                bool wasPartiallyVerified = opObj["verified"]?.GetValue<bool>() != true;
                var (spiOk, spiStatus, spiErr) = InputOptimizerEngine.TryApplyAndVerifyItemInteractiveSpi(canonicalId, targetVal);
                opObj["apiResult"] = spiStatus;

                if (spiOk)
                {
                    if (wasPartiallyVerified) spiSuccessDelta++;
                    opObj["status"] = "succeeded";
                    opObj["ok"] = true;
                    opObj["verified"] = true;
                    opObj["readbackVerified"] = true;
                    opObj["mandatoryVerificationPassed"] = true;
                    opObj["canonicalStatus"] = "VERIFIED";
                    opObj["verificationOutcome"] = "VERIFIED";
                    opObj["detail"] = "VERIFIED";
                    opObj["reason"] = "Optimization applied and independently verified";
                    opObj["missingVerificationChecks"] = new System.Text.Json.Nodes.JsonArray();

                    string existingVerif = opObj["independentVerificationResult"]?.GetValue<string>() ?? string.Empty;
                    string combinedVerif = string.IsNullOrWhiteSpace(existingVerif)
                        ? spiStatus
                        : $"{existingVerif} · Interactive {spiStatus}";
                    opObj["independentVerificationResult"] = combinedVerif;
                    opObj["verification"] = combinedVerif;
                }
                else
                {
                    anySpiFailure = true;
                    spiFailureDelta++;
                    opObj["status"] = "failed";
                    opObj["ok"] = false;
                    opObj["verified"] = false;
                    opObj["readbackVerified"] = false;
                    opObj["mandatoryVerificationPassed"] = false;
                    opObj["canonicalStatus"] = "VERIFICATION_FAILED";
                    opObj["verificationOutcome"] = "VERIFICATION_FAILED";
                    opObj["detail"] = "VERIFICATION_FAILED";
                    opObj["failureReason"] = spiErr;
                    opObj["reason"] = spiErr;
                    opObj["verification"] = spiErr;
                    opObj["independentVerificationResult"] = spiErr;
                }
            }

            if (spiSuccessDelta > 0 && rootNode["executionSummary"] is System.Text.Json.Nodes.JsonObject sumOkObj)
            {
                int curVer = sumOkObj["appliedAndVerified"]?.GetValue<int>() ?? 0;
                int curPart = sumOkObj["partiallyVerified"]?.GetValue<int>() ?? 0;
                sumOkObj["appliedAndVerified"] = curVer + spiSuccessDelta;
                sumOkObj["partiallyVerified"] = Math.Max(0, curPart - spiSuccessDelta);
            }

            if (anySpiFailure)
            {
                rootNode["success"] = false;
                rootNode["aggregateState"] = "PARTIALLY_COMPLETED";
                if (rootNode["executionSummary"] is System.Text.Json.Nodes.JsonObject sumObj)
                {
                    int curVer = sumObj["appliedAndVerified"]?.GetValue<int>() ?? 0;
                    int curPart = sumObj["partiallyVerified"]?.GetValue<int>() ?? 0;
                    int curFail = sumObj["verificationFailed"]?.GetValue<int>() ?? 0;
                    int decFromPartial = Math.Min(curPart, spiFailureDelta);
                    sumObj["partiallyVerified"] = curPart - decFromPartial;
                    sumObj["appliedAndVerified"] = Math.Max(0, curVer - (spiFailureDelta - decFromPartial));
                    sumObj["verificationFailed"] = curFail + spiFailureDelta;
                }
            }
            else if (spiSuccessDelta > 0)
            {
                bool anyRemainingFailure = opsArray.OfType<System.Text.Json.Nodes.JsonObject>()
                    .Any(o => string.Equals(o["status"]?.GetValue<string>(), "failed", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(o["canonicalStatus"]?.GetValue<string>(), "PARTIALLY_VERIFIED", StringComparison.OrdinalIgnoreCase));
                if (!anyRemainingFailure)
                {
                    rootNode["success"] = true;
                    bool anyPendingReboot = opsArray.OfType<System.Text.Json.Nodes.JsonObject>()
                        .Any(o => o["requiresRestart"]?.GetValue<bool>() == true);
                    rootNode["aggregateState"] = anyPendingReboot ? "PENDING_REBOOT" : "COMPLETED";
                }
            }

            return rootNode;
        }
        catch
        {
            return TryParseRawJsonOrString(rawJson);
        }
    }

    public void Dispose()
    {
        if (ActiveInstance == this) ActiveInstance = null;
        if (_disposed) return;
        _disposed = true;
        try { _lifetimeCts.Cancel(); } catch { }
        _telemetry.Dispose();
        _workload.Dispose();
        _adaptiveProcessManager.Dispose();
        _inputSampler.Dispose();
        _ipc.Dispose();
        _lifetimeCts.Dispose();
    }
}
