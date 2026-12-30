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
using BiosOptimizer.Service;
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
    private readonly BiosOptimizer.Core.V4.AIProcessKiller.AIProcessKillerEngine _aiProcessEngine = BiosOptimizer.Core.V4.AIProcessKiller.AIProcessKillerEngine.Instance;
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
        _aiProcessEngine.StatusChanged += OnAiProcessStatusChanged;
        InProcessBackend.Instance.LicenseStateChanged += OnBackendLicenseStateChanged;
        InProcessBackend.Instance.UpdateStateChanged += OnBackendUpdateStateChanged;
        if (InProcessBackend.Instance.IsLicenseActive && _aiProcessEngine.ConfigManager.IsEffectiveMonitoringEnabled())
        {
            _aiProcessEngine.StartMonitoring();
        }
        EnsureApexRuntimeConfigured();
        ActiveInstance = this;
    }

    private void EnsureApexRuntimeConfigured()
    {
        try
        {
            _ = CreateUniversalEligibilityEngine();
        }
        catch { }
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

        if (!IsLicensingExemptBridgeAction(action) &&
            !InProcessBackend.Instance.TryAuthorizeProtectedOperation(out string licenseDenyReason))
        {
            if (requestId != null)
                ReplyError(requestId, $"{licenseDenyReason} (blocked action '{action}')");
            return;
        }

        try
        {
            switch (action)
            {
                // ── Centralized PWF Auth Licensing (delegated strictly via ServiceIpcClient -> ILicensingService) ──
                case "license:status":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.GetLicenseStatus, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to retrieve license status.");
                    return;
                }

                case "license:activate":
                {
                    string licenseKey = GetPayloadString(root, "licenseKey")
                        ?? GetPayloadString(root, "key")
                        ?? string.Empty;
                    bool rememberKey = !TryGetPayload(root, out var payload) ||
                        !payload.TryGetProperty("rememberKey", out var remEl) ||
                        remEl.ValueKind != JsonValueKind.False;

                    bool useSavedKey = TryGetPayload(root, out var payloadObj) &&
                        payloadObj.TryGetProperty("useSavedKey", out var savedEl) &&
                        savedEl.ValueKind == JsonValueKind.True;

                    string reqJson = JsonSerializer.Serialize(new LicenseActivationRequest
                    {
                        LicenseKey = licenseKey,
                        RememberKey = rememberKey,
                        UseSavedKey = useSavedKey
                    }, JsonOptions);

                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.ActivateLicense, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "License activation failed.");
                    return;
                }

                case "license:logout":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.DeactivateLocalLicense, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "License logout failed.");
                    return;
                }

                case "license:reset-device":
                {
                    string licenseKey = GetPayloadString(root, "licenseKey")
                        ?? GetPayloadString(root, "key")
                        ?? string.Empty;
                    string reason = GetPayloadString(root, "reason") ?? "Reset from app";
                    bool confirmed = TryGetPayload(root, out var resetPayload) &&
                        resetPayload.TryGetProperty("confirmed", out var confEl) &&
                        confEl.ValueKind == JsonValueKind.True;

                    string reqJson = JsonSerializer.Serialize(new LicenseDeviceResetRequest
                    {
                        LicenseKey = licenseKey,
                        Reason = reason,
                        Confirmed = confirmed
                    }, JsonOptions);

                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.ResetLicenseDevice, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Hardware ID reset failed.");
                    return;
                }

                case "license:refresh-ecosystem":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.RefreshPwfEcosystem, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to synchronize PWF Auth configuration.");
                    return;
                }

                case "license:track-social-click":
                {
                    int linkId = TryGetPayload(root, out var tp) && tp.TryGetProperty("linkId", out var idEl) && idEl.TryGetInt32(out int lid)
                        ? lid
                        : 0;
                    string reqJson = JsonSerializer.Serialize(new { linkId }, JsonOptions);
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.TrackPwfSocialClick, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to track social click.");
                    return;
                }

                case "license:resource-metadata":
                {
                    string resourceName = GetPayloadString(root, "resourceName") ?? string.Empty;
                    string reqJson = JsonSerializer.Serialize(new { resourceName }, JsonOptions);
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.FetchProtectedResourceMetadata, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to retrieve protected resource metadata.");
                    return;
                }

                // ── Centralized Auto-Update Engine (delegated strictly via ServiceIpcClient -> IUpdateService) ──
                case "update:status":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.GetUpdateStatus, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to retrieve update status.");
                    return;
                }

                case "update:check":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.CheckForUpdates, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to check for updates.");
                    return;
                }

                case "update:download":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.DownloadUpdate, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to download update package.");
                    return;
                }

                case "update:install":
                {
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.InstallUpdate, null, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to start update installation.");
                    if (outcome.Response.Success && !string.IsNullOrWhiteSpace(outcome.Response.Data))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(outcome.Response.Data);
                            bool launchDetached =
                                (doc.RootElement.TryGetProperty("launchUpdaterDetached", out var l1) && l1.ValueKind == JsonValueKind.True) ||
                                (doc.RootElement.TryGetProperty("LaunchUpdaterDetached", out var l2) && l2.ValueKind == JsonValueKind.True);
                            if (launchDetached)
                            {
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(250).ConfigureAwait(false);
                                    try { _ownerWindow.Dispatcher.BeginInvoke(() => App.RequestExplicitExit()); } catch { }
                                });
                            }
                        }
                        catch { }
                    }
                    return;
                }

                case "update:skip":
                {
                    string version = GetPayloadString(root, "version") ?? string.Empty;
                    string reqJson = JsonSerializer.Serialize(new { version }, JsonOptions);
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.SkipUpdateVersion, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to skip update version.");
                    return;
                }

                case "update:set-channel":
                {
                    string channel = GetPayloadString(root, "channel") ?? "stable";
                    string reqJson = JsonSerializer.Serialize(new { channel }, JsonOptions);
                    var outcome = await _ipc.SendDetailedAsync(IpcMessageType.SetUpdateChannel, reqJson, null, null, ct).ConfigureAwait(false);
                    ReplyLicenseIpcOutcome(requestId, outcome, "Failed to switch update channel.");
                    return;
                }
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
                    var pickRes = await _workload.PickExecutableDetailsAsync().ConfigureAwait(false);
                    if (pickRes.Success)
                    {
                        ReplyOk(requestId, new
                        {
                            cancelled = pickRes.Cancelled,
                            path = pickRes.Path,
                            exe = pickRes.Exe,
                            displayName = pickRes.DisplayName,
                            category = pickRes.Category,
                            version = pickRes.Version
                        });
                    }
                    else
                    {
                        ReplyError(requestId, pickRes.Error ?? "Failed to select executable.");
                    }
                    return;
                }

                case "workload:custom-add":
                case "workload:custom-update":
                {
                    string? id = GetPayloadString(root, "id");
                    string name = GetPayloadString(root, "name") ?? string.Empty;
                    string path = GetPayloadString(root, "path") ?? string.Empty;
                    string category = GetPayloadString(root, "category") ?? "GAMES";
                    bool isUpdate = action.Equals("workload:custom-update", StringComparison.OrdinalIgnoreCase);

                    var (ok, app, error) = await _workload.RegisterCustomAppAsync(id, name, path, category, isUpdate).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, app);
                    else ReplyError(requestId, error ?? "Failed to save custom application.");
                    return;
                }

                case "workload:custom-remove":
                {
                    string? id = GetPayloadString(root, "id");
                    string? path = GetPayloadString(root, "path");
                    string? name = GetPayloadString(root, "name");
                    var (ok, error) = await _workload.RemoveCustomAppAsync(id, path, name).ConfigureAwait(false);
                    if (ok) ReplyOk(requestId, new { removed = true });
                    else ReplyError(requestId, error ?? "Failed to remove custom application.");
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

                    var res = await _workload.ApplyPlanAsync(pid, planEl).ConfigureAwait(false);
                    if (res.Ok)
                    {
                        ReplyOk(requestId, new
                        {
                            applied = res.Applied,
                            failed = res.Failed,
                            verified = res.Verified,
                            status = res.Status,
                            error = res.Error
                        });
                    }
                    else
                    {
                        ReplyError(requestId, res.Error ?? "Failed to apply workload optimization.");
                    }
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

                // ── Modular AI Process Killer routes (Service IPC first, direct AIProcessKillerEngine fallback if offline) ──
                case "ai-process-killer:get-status":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessStatus,
                        null,
                        () => Task.FromResult<object>(_aiProcessEngine.GetStatusSnapshot()),
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:scan":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanAdaptiveProcess,
                        null,
                        async () =>
                        {
                            await _aiProcessEngine.RunScanOnlyAsync("ManualHostScan", ct).ConfigureAwait(false);
                            return (object)_aiProcessEngine.GetStatusSnapshot();
                        },
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:run-cleanup":
                case "ai-process-killer:enforce-universal-lifecycle":
                {
                    List<string>? selectedKeys = null;
                    if (TryGetPayload(root, out var payload) &&
                        payload.TryGetProperty("componentKeys", out var keysEl) &&
                        keysEl.ValueKind == JsonValueKind.Array)
                    {
                        selectedKeys = keysEl.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString() ?? string.Empty)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .ToList();
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EnforceUniversalLifecycle,
                        selectedKeys is { Count: > 0 } ? JsonSerializer.Serialize(new { componentKeys = selectedKeys }) : null,
                        async () =>
                        {
                            var cycle = await _aiProcessEngine.RunCycleAsync(
                                executeCleanup: true,
                                trigger: "ManualCleanup",
                                selectedComponentKeys: selectedKeys,
                                ct: ct).ConfigureAwait(false);
                            var status = _aiProcessEngine.GetStatusSnapshot();
                            return new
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
                            };
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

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
                                _aiProcessEngine.SetEnabled(enabled);
                                if (enabled)
                                    BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("ManualActivation");
                                return Task.FromResult<object>(_aiProcessEngine.GetStatusSnapshot());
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

                case "ai-process-killer:toggle-startup-monitoring":
                case "ai-process-killer:toggle-auto-activation":
                {
                    bool enabled = TryGetPayload(root, out var payload) &&
                                   payload.TryGetProperty("enabled", out var el) &&
                                   el.GetBoolean();
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "toggle-startup-monitoring", enabled }),
                        () =>
                        {
                            _aiProcessEngine.SetStartMonitoringOnLogin(enabled);
                            return Task.FromResult<object>(_aiProcessEngine.GetStatusSnapshot());
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "ai-process-killer:set-scan-interval":
                {
                    ReplyError(requestId, "AI Process Killer scan interval is fixed at 60 seconds and is not user-configurable.");
                    return;
                }

                case "ai-process-killer:get-sessions":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessSessions,
                        null,
                        () => Task.FromResult<object>(_aiProcessEngine.GetStatusSnapshot().ActiveSessions),
                        ct).ConfigureAwait(false);
                    return;

                case "ai-process-killer:get-audit-logs":
                case "ai-process-killer:get-logs":
                {
                    int limit = 100;
                    if (TryGetPayload(root, out var p) && p.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int l))
                    {
                        limit = Math.Clamp(l, 1, 500);
                    }
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.GetAdaptiveProcessAuditLogs,
                        JsonSerializer.Serialize(new { limit }),
                        () => Task.FromResult<object>(_aiProcessEngine.Logger.GetRecentLogs(limit)),
                        ct).ConfigureAwait(false);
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
                    string tierId = ProfileRepository.NormalizeProfileId(GetPayloadString(root, "tier") ?? GetPayloadString(root, "tierId") ?? "");
                    if (tierId.Equals("Apex", StringComparison.OrdinalIgnoreCase))
                    {
                        var opts = new ApexExecutionOptions { WorkloadFocus = "Universal" };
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
                    string tierId = ProfileRepository.NormalizeProfileId(GetPayloadString(root, "tierId") ?? GetPayloadString(root, "tier") ?? "");
                    var selected = ReadStringArray(root, "selectedItemIds");
                    if (tierId.Equals("Apex", StringComparison.OrdinalIgnoreCase))
                    {
                        var opts = new ApexExecutionOptions
                        {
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

                case "emulator-debloater:ff-boost-inspect":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorFreeFireFpsBoostInspect,
                        null,
                        async () => (object)await _emulatorDebloater.InspectFpsBoostAsync(
                            EmitEmulatorDebloatProgress,
                            ct).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                    return;

                case "emulator-debloater:ff-boost-apply":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorFreeFireFpsBoostApply,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<FreeFireFpsBoostApplyRequest>(rawPayload, JsonOptions) ?? new FreeFireFpsBoostApplyRequest();
                            return (object)await _emulatorDebloater.ApplyFpsBoostAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "emulator-debloater:ff-boost-remove":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.EmulatorFreeFireFpsBoostRemove,
                        rawPayload,
                        async () =>
                        {
                            var req = JsonSerializer.Deserialize<FreeFireFpsBoostApplyRequest>(rawPayload, JsonOptions) ?? new FreeFireFpsBoostApplyRequest();
                            return (object)await _emulatorDebloater.RemoveFpsBoostAsync(
                                req,
                                EmitEmulatorDebloatProgress,
                                ct).ConfigureAwait(false);
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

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
                    string? profile = GetPayloadString(root, "profile");
                    var selectedIds = ReadStringArray(root, "selectedIds");
                    bool callerElevated = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated();
                    string payloadJson = JsonSerializer.Serialize(new { riskLevel = risk, profile, selectedIds, callerIsElevated = callerElevated });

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
                        var planBefore = await engine.PlanInputOptimizationAsync(callerElevated, profile).ConfigureAwait(false);
                        var res = await engine.ApplyInputOptimizationAsync(payloadJson).ConfigureAwait(false);
                        var txAfter = engine.GetLatestTransaction();
                        var planAfter = await engine.PlanInputOptimizationAsync(callerElevated, profile).ConfigureAwait(false);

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
                            var hw = GpuRegistryValueEngine.Instance.DetectGpuHardware(forceRescan: true);
                            var items = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations(profile, forceRescan: true);
                            var plan = GpuRegistryValueEngine.Instance.EvaluateGpuOptimizationPlan(profile, forceRescan: false);
                            bool hasNvidia = hw.VendorType == GpuVendorType.Nvidia || hw.Name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool hasAmd = hw.VendorType == GpuVendorType.Amd || hw.Name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 || hw.Name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0;
                            return Task.FromResult<object>(new
                            {
                                hardware = hw,
                                items,
                                hasNvidia,
                                hasAmd,
                                moduleId = plan.ModuleId,
                                moduleTitle = plan.ModuleTitle,
                                hardwareSummary = plan.HardwareSummary,
                                planItems = plan.Items,
                                excludedItems = plan.ExcludedItems,
                                totalCatalogCount = plan.TotalCatalogCount,
                                eligibleCount = plan.EligibleCount,
                                alreadyOptimizedCount = plan.AlreadyOptimizedCount,
                                ineligibleCount = plan.IneligibleCount,
                                optimizedCount = plan.OptimizedCount
                            });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "registry:gpu-batch-apply":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "{\"batch\":true,\"selectedIds\":[]}";
                    if (string.IsNullOrWhiteSpace(rawPayload) || rawPayload.Trim() == "{}")
                        rawPayload = "{\"batch\":true,\"selectedIds\":[]}";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyGpuRegistryValue,
                        rawPayload,
                        async () =>
                        {
                            var selectedList = ReadStringArray(root, "selectedIds");
                            if (selectedList.Count == 0)
                                selectedList = ReadStringArray(root, "ids");
                            var selectedSet = selectedList.Count > 0
                                ? new HashSet<string>(selectedList, StringComparer.OrdinalIgnoreCase)
                                : null;
                            return (object)await GpuRegistryValueEngine.Instance
                                .ExecuteGpuPlanAsync(selectedSet, dryRun: false, backupManager: _backupManager, ct: ct)
                                .ConfigureAwait(false);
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
                        async () =>
                        {
                            var selectedList = ReadStringArray(root, "selectedIds");
                            if (selectedList.Count == 0)
                                selectedList = ReadStringArray(root, "ids");
                            if (selectedList.Count > 0)
                            {
                                var selectedSet = new HashSet<string>(selectedList, StringComparer.OrdinalIgnoreCase);
                                return (object)await GpuRegistryValueEngine.Instance
                                    .ExecuteGpuPlanAsync(selectedSet, dryRun: false, backupManager: _backupManager, ct: ct)
                                    .ConfigureAwait(false);
                            }

                            string id = GetPayloadString(root, "id") ?? string.Empty;
                            string profile = GetPayloadString(root, "profile") ?? "Normal";
                            var item = GpuRegistryValueEngine.Instance.FindOptimization(id, profile);
                            if (item == null)
                                return (object)new { success = false, message = $"GPU registry entry '{id}' not found.", status = "NOT_FOUND" };
                            if (item.AccessDenied)
                                return (object)new { success = false, item, message = item.WhyApplicable ?? "Registry access denied (REQUIRES_ADMIN).", status = "REQUIRES_ADMIN" };
                            if (!item.IsApplicable)
                                return (object)new { success = false, item, message = item.WhyApplicable ?? "Not applicable on this hardware.", status = "NOT_APPLICABLE" };
                            if (item.Risk == GpuOptimizationRisk.DiagnosticOnly || item.Category == GpuRegistryCategory.Diagnostic)
                                return (object)new { success = false, item, message = "Diagnostic GPU entry is read-only (NO_CHANGE).", status = "READ_ONLY" };
                            if (item.Status == RegistryValueStatus.AlreadyConfigured)
                                return (object)new { success = true, item, message = "Setting is already optimal (NO_CHANGE).", status = "ALREADY_OPTIMAL" };
                            var (ok, msg) = GpuRegistryValueEngine.Instance.ApplyOptimization(item);
                            if (!ok) return (object)new { success = false, item, message = msg, status = "FAILED" };
                            var refreshed = GpuRegistryValueEngine.Instance.FindOptimization(id, profile) ?? item;
                            return (object)new { success = true, item = refreshed, message = msg, status = item.RequiresRestart ? "RESTART_REQUIRED" : "SUCCESS" };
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
                            var (ok, msg) = GpuRegistryValueEngine.Instance.RestoreById(id);
                            if (!ok) throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "GPU registry restore failed." : msg);
                            var refreshed = GpuRegistryValueEngine.Instance.FindOptimization(id, profile);
                            return Task.FromResult<object>(new { success = true, itemId = id, item = refreshed, message = msg, status = "RESTORED" });
                        },
                        ct).ConfigureAwait(false);
                    return;
                }

                case "startup:scan":
                {
                    var hostItems = await Task.Run(() => new StartupMgr().GetStartupEntries(), ct).ConfigureAwait(false);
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
                        () => Task.Run<object>(() =>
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
                            return (object)new {
                                ok = true,
                                success = true,
                                id,
                                state = enable ? "Enabled" : "Disabled",
                                isEnabled = enable,
                                verified = true,
                                name = string.IsNullOrEmpty(name) ? valueName : name,
                                message = $"Successfully {(enable ? "enabled" : "disabled")} startup item."
                            };
                        }, ct),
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
                        () => Task.Run<object>(() => new StorageEngine().GetDrives(), ct),
                        ct).ConfigureAwait(false);
                    return;

                case "storage:scan-cleanup":
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ScanStorageCategories,
                        ExtractPayloadJson(root),
                        () => Task.Run<object>(() =>
                        {
                            var cleaner = new StorageCleanerEngine();
                            var categories = StorageCleanerEngine.BuildCategories();
                            foreach (var cat in categories)
                            {
                                if (ct.IsCancellationRequested) break;
                                cleaner.ScanCategory(cat);
                            }
                            var drives = new StorageEngine().GetDrives();
                            return (object)new
                            {
                                drives,
                                categories,
                                totalReclaimableBytes = categories.Sum(c => c.DetectedBytes),
                                totalFilesFound = categories.Sum(c => c.FileCount)
                            };
                        }, ct),
                        ct).ConfigureAwait(false);
                    return;

                case "storage:run-cleanup":
                {
                    string rawPayload = ExtractPayloadJson(root) ?? "[]";
                    await RouteIpcWithFallbackAsync(
                        requestId,
                        IpcMessageType.ApplyStorageCleanup,
                        rawPayload,
                        () => Task.Run<object>(() =>
                        {
                            var ids = ReadStringArray(root, "categoryIds");
                            if (ids.Count == 0)
                                ids = ReadStringArray(root, "categories");
                            if (ids.Count == 0)
                                throw new InvalidOperationException("No storage cleanup categories were selected.");

                            var cleaner = new StorageCleanerEngine();
                            var allCategories = StorageCleanerEngine.BuildCategories();
                            var targetCategories = allCategories
                                .Where(c => ids.Contains(c.Id, StringComparer.OrdinalIgnoreCase))
                                .ToList();
                            if (targetCategories.Count == 0)
                                throw new InvalidOperationException("None of the requested storage cleanup categories are valid or eligible.");

                            foreach (var cat in targetCategories)
                            {
                                if (ct.IsCancellationRequested) break;
                                cleaner.ScanCategory(cat);
                            }

                            string driveLetter = GetPayloadString(root, "driveLetter") ?? "C";
                            var result = cleaner.CleanCategories(targetCategories, driveLetter, null, ct);
                            return (object)new
                            {
                                result.Success,
                                bytesReclaimed = result.BytesReclaimed,
                                reclaimedBytes = result.BytesReclaimed,
                                formattedReclaimed = result.FormattedReclaimed,
                                result.FilesRemoved,
                                result.FilesSkipped,
                                result.FilesFailed,
                                result.SummaryMessage,
                                message = result.SummaryMessage
                            };
                        }, ct),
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
                        () => Task.Run<object>(() =>
                        {
                            string drive = GetPayloadString(root, "drive") ?? "C:\\";
                            long minBytes = 50L * 1024L * 1024L;
                            if (TryGetPayload(root, out var p) && p.TryGetProperty("minSizeMb", out var mbEl) && mbEl.TryGetInt64(out long mb))
                                minBytes = Math.Max(1, mb) * 1024L * 1024L;
                            return (object)new StorageCleanerEngine().FindLargeFiles(drive, minBytes, ct);
                        }, ct),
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
                    if (paths.Count == 0)
                        paths = ReadStringArray(root, "targets");
                    if (paths.Count == 0)
                    {
                        ReplyError(requestId, "No files were selected for deletion.");
                        return;
                    }
                    bool toRecycle = !TryGetPayload(root, out var p) ||
                                     !p.TryGetProperty("permanent", out var perm) ||
                                     perm.ValueKind != JsonValueKind.True;
                    var r = await Task.Run(() => new StorageCleanerEngine().DeleteStorageFiles(paths, toRecycle), ct).ConfigureAwait(false);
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
                    string? target = GetPayloadString(root, "url") ?? GetPayloadString(root, "channel");
                    var licSnap = InProcessBackend.Instance.CurrentLicenseState;
                    int requestedLinkId = TryGetPayload(root, out var opPayload) && opPayload.TryGetProperty("linkId", out var opIdEl) && opIdEl.TryGetInt32(out int lid)
                        ? lid
                        : 0;

                    bool isPwfAuthorizedHttps = false;
                    int? matchedLinkId = null;
                    if (!string.IsNullOrWhiteSpace(target) &&
                        Uri.TryCreate(target.Trim(), UriKind.Absolute, out var targetUri) &&
                        targetUri.Scheme == Uri.UriSchemeHttps)
                    {
                        string trimmedTarget = target.Trim();
                        var matchedSocial = licSnap.Ecosystem?.SocialLinks?.FirstOrDefault(s =>
                            s.Enabled && string.Equals(s.Url?.Trim(), trimmedTarget, StringComparison.OrdinalIgnoreCase));
                        if (matchedSocial != null)
                        {
                            isPwfAuthorizedHttps = true;
                            matchedLinkId = matchedSocial.LinkId;
                        }
                        else if ((licSnap.Ecosystem?.Slides?.Any(sl => sl.Enabled && string.Equals(sl.LinkUrl?.Trim(), trimmedTarget, StringComparison.OrdinalIgnoreCase)) == true) ||
                                 (!string.IsNullOrWhiteSpace(licSnap.Ecosystem?.CustomerSettings?.CustomerPortalUrl) &&
                                  string.Equals(trimmedTarget, licSnap.Ecosystem!.CustomerSettings!.CustomerPortalUrl, StringComparison.OrdinalIgnoreCase)) ||
                                 (!string.IsNullOrWhiteSpace(licSnap.DiscordUrl) && string.Equals(trimmedTarget, licSnap.DiscordUrl, StringComparison.OrdinalIgnoreCase)) ||
                                 (!string.IsNullOrWhiteSpace(licSnap.InstagramUrl) && string.Equals(trimmedTarget, licSnap.InstagramUrl, StringComparison.OrdinalIgnoreCase)))
                        {
                            isPwfAuthorizedHttps = true;
                        }

                        if (isPwfAuthorizedHttps)
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo(targetUri.ToString()) { UseShellExecute = true });
                                int clickId = requestedLinkId > 0 ? requestedLinkId : (matchedLinkId ?? 0);
                                if (clickId > 0)
                                {
                                    _ = _ipc.SendDetailedAsync(
                                        IpcMessageType.TrackPwfSocialClick,
                                        JsonSerializer.Serialize(new { linkId = clickId }, JsonOptions),
                                        null, null, CancellationToken.None);
                                }
                                ReplyOk(requestId, new { url = targetUri.ToString(), trackedLinkId = clickId > 0 ? (int?)clickId : null });
                            }
                            catch (Exception ex)
                            {
                                ReplyError(requestId, $"Unable to open link: {ex.Message}");
                            }
                            return;
                        }
                    }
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
                                bool startupChanged = saved.StartWithWindows != prior.StartWithWindows ||
                                    saved.StartMinimized != prior.StartMinimized;
                                if (startupChanged)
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

                                bool aiPoliciesChanged = saved.AiOptimizationEnabled != prior.AiOptimizationEnabled ||
                                    saved.Policies.PowerPlan != prior.Policies.PowerPlan ||
                                    saved.Policies.Workload != prior.Policies.Workload;
                                if (aiPoliciesChanged)
                                {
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
                                }

                                AuditLogManager.Write("Settings", "SaveUnifiedSettings", "OK",
                                    $"Saved settings (ai={saved.AiEnabled}, power={saved.Policies.PowerPlan}, workload={saved.Policies.Workload}, autoOpt={saved.AutoOptimizationEnabled}, startup={saved.StartWithWindows}).",
                                    detailedOnly: true);
                                return (object)saved;
                            },
                            ct).ConfigureAwait(false);

                        // Synchronize in-process UI monitor bridges only when runtime policy/startup/AI/AutoOpt changed
                        var afterSave = UnifiedSettingsStore.LoadSafe();
                        if (afterSave.AiOptimizationEnabled != prior.AiOptimizationEnabled ||
                            afterSave.AutoOptimizationEnabled != prior.AutoOptimizationEnabled ||
                            afterSave.StartWithWindows != prior.StartWithWindows ||
                            afterSave.StartMinimized != prior.StartMinimized ||
                            afterSave.Policies.PowerPlan != prior.Policies.PowerPlan ||
                            afterSave.Policies.Workload != prior.Policies.Workload)
                        {
                            await SyncHostBridgesToSavedPoliciesAsync(broadcast: true, ct: ct).ConfigureAwait(false);
                        }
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
                            bool forceExec = false;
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

                                var updatedSettings = UnifiedSettingsStore.LoadSafe();
                                updatedSettings.StartWithWindows = tx.IsEnabled;
                                updatedSettings.StartMinimized = minimized;
                                updatedSettings.RunInSystemTray = minimized;
                                UnifiedSettingsStore.Save(updatedSettings);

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
                    bool isUserSessionTool = norm is "rebuild-icon-cache" or "rebuild-thumbnail-cache" or "shader-cache" or "reregister-store-apps";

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
                    var opts = new ApexExecutionOptions { WorkloadFocus = focus };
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
            // Authoritatively overwrite security/privilege claims so fallback paths cannot trust caller-supplied values
            node[propName] = value;
            return node.ToJsonString();
        }
        catch
        {
            return new System.Text.Json.Nodes.JsonObject { [propName] = value }.ToJsonString();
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
        bool inProcessEngineActive = BiosOptimizer.Service.InProcessBackend.Instance.IsRunning;
        bool scmServiceConnected = snap.Healthy && !inProcessEngineActive;
        bool hostEngineReady = (coreReady && backupReady && settingsReady && autoReady) || (snap.Healthy && inProcessEngineActive);
        bool overallHealthy = snap.Healthy || hostEngineReady;
        string hostVersion = typeof(OperationsBridgeHandler).Assembly.GetName().Version?.ToString() ?? "4.0.1";
        string reportedVersion = !string.IsNullOrWhiteSpace(snap.ServiceVersion) ? snap.ServiceVersion : hostVersion;
        string mode = scmServiceConnected ? "windows-service" : "desktop-host-engine";
        string baseMsg = scmServiceConnected
            ? snap.Message
            : inProcessEngineActive
                ? (isElevated
                    ? "In-process Core Optimization engine active (elevated single-process mode)"
                    : "In-process Core Optimization engine active (single-process mode — admin-only actions require elevation)")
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
            serviceConnected = scmServiceConnected,
            backendMode = mode,
            state = overallHealthy ? (scmServiceConnected ? "connected" : "host_connected") : "disconnected",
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
        if (scmState == ServiceScmState.NotInstalled)
        {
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
            return;
        }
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
        if (ServiceIpcClient.InspectScmState() == ServiceScmState.NotInstalled)
        {
            try
            {
                object directResult = await directFallback().ConfigureAwait(false);
                ReplyOk(requestId, directResult);
            }
            catch (Exception ex)
            {
                ReplyError(requestId, ex.Message);
            }
            return;
        }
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
            bool hasExternalService = ServiceIpcClient.InspectScmState() != ServiceScmState.NotInstalled;
            if (!hasExternalService)
                AutoOptimizeEngine.Instance.SyncWithGlobalConfig(s);
            if (!s.AiEnabled || !s.AiFeatures.Workload || !s.Policies.Workload)
                await _workload.StopAndRevertAllAsync().ConfigureAwait(false);

            object? pkStatusObj = null;
            if (hasExternalService)
            {
                try
                {
                    var pkOutcome = await _ipc.SendDetailedAsync(
                        IpcMessageType.SetAdaptiveProcessSetting,
                        JsonSerializer.Serialize(new { action = "policy-sync" }),
                        3500,
                        null,
                        ct).ConfigureAwait(false);
                    if (pkOutcome.PipeReachable && pkOutcome.Response.Success && !string.IsNullOrWhiteSpace(pkOutcome.Response.Data))
                    {
                        pkStatusObj = TryParseRawJsonOrString(pkOutcome.Response.Data);
                    }
                }
                catch { }
            }

            if (pkStatusObj == null)
            {
                bool pkEnabled = s.AiOptimizationEnabled && s.AiFeatures.ProcessKiller && s.Policies.ProcessKiller;
                _aiProcessEngine.ConfigManager.SyncFromUnifiedSettings(s);
                _aiProcessEngine.SetMasterPaused(!pkEnabled);
                if (pkEnabled && !BiosOptimizer.Service.Workers.AdaptiveProcessWorker.SignalSessionSignIn("PolicySync") &&
                    _aiProcessEngine.ConfigManager.IsEffectiveMonitoringEnabled())
                {
                    _aiProcessEngine.StartMonitoring();
                }
                pkStatusObj = _aiProcessEngine.GetStatusSnapshot();
            }

            HostBackgroundSupervisor.Instance.RefreshTrayStatus();
            if (broadcast)
            {
                object aoSnap = await ResolveAuthoritativeAutoOptSnapshotAsync(ct).ConfigureAwait(false);
                BroadcastGlobalConfig(s, aoSnap);
                var pkPayload = JsonSerializer.Serialize(new
                {
                    type = "event",
                    @event = "ai-process-killer:status-changed",
                    status = pkStatusObj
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
        BiosOptimizer.Core.V4.Apex.ApexOptimizationEngine.ConfigureRuntimeDependencies(
            provider.GetRequiredService<IActionRegistry>(),
            provider.GetRequiredService<IProfileRepository>(),
            provider.GetRequiredService<IEnvironmentDetector>());
        return provider.GetRequiredService<UniversalEligibilityEngine>();
    }

    private static object BuildStructuredSystemInfoPayload()
    {
        var hwTask = Task.Run(() => HardwareDetectionService.Instance.GetSnapshot(forceRefresh: false));
        var quickTask = Task.Run(() => HardwareProfiler.GetQuickProfile(forceRefresh: false));
        var gpusTask = Task.Run(() => DxgiGpuReader.EnumerateAdapters());
        var diagTask = Task.Run(() => new SystemDiagnosticsReader().ReadCompleteDiagnostics());
        var kernelTask = Task.Run(() => HardwareTelemetryCollector.Instance.CollectSnapshot());
        Task.WaitAll(hwTask, quickTask, gpusTask, diagTask, kernelTask);

        var hw = hwTask.Result;
        var quick = quickTask.Result;
        var gpus = gpusTask.Result;
        var diag = diagTask.Result;
        var kernel = kernelTask.Result;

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
            machineName = Environment.MachineName,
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
            osArchitecture = hw.Windows.Architecture,
            osBuild = canonicalOsBuild,
            windowsVersion = hw.Windows.EditionAndVersion,
            uptimeSeconds = kernel.UptimeSeconds,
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
        parkedLogicalProcessors = res.ParkedLogicalProcessors,
        planComparisons = res.PlanComparisons,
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

    private static bool IsLicensingExemptBridgeAction(string action) => action is
        "license:status" or
        "license:activate" or
        "license:logout" or
        "license:reset-device" or
        "license:refresh-ecosystem" or
        "license:track-social-click" or
        "update:status" or
        "update:check" or
        "update:download" or
        "update:install" or
        "update:skip" or
        "update:set-channel" or
        "host:handshake" or
        "service:health" or
        "service:status" or
        "service:connect" or
        "service:reconnect" or
        "service:capabilities" or
        "telemetry:subscribe" or
        "telemetry:unsubscribe" or
        "system:info" or
        "system:scan" or
        "settings:get" or
        "global-config:get" or
        "settings:startup-status" or
        "window:open-external" or
        "about:audit";

    private void ReplyLicenseIpcOutcome(string? requestId, IpcSendOutcome outcome, string fallbackError)
    {
        if (requestId == null || _disposed)
            return;

        if (outcome.Response.Success)
        {
            object? parsed = string.IsNullOrWhiteSpace(outcome.Response.Data)
                ? new { ok = true, success = true }
                : TryParseRawJsonOrString(outcome.Response.Data);
            ReplyOk(requestId, parsed);
            return;
        }

        string err = outcome.Response.ErrorMessage
            ?? TryExtractJsonErrorMessage(outcome.Response.Data)
            ?? fallbackError;
        ReplyError(requestId, err);
    }

    private void OnBackendLicenseStateChanged(object? sender, LicenseStateSnapshot snapshot)
    {
        if (_disposed) return;

        if (snapshot.IsLicensed && snapshot.Status == LicenseActivationStatus.Active)
        {
            if (_aiProcessEngine.ConfigManager.IsEffectiveMonitoringEnabled())
            {
                try { _aiProcessEngine.StartMonitoring(); } catch { }
            }
        }
        else
        {
            try { _aiProcessEngine.StopMonitoring(); } catch { }
            if (snapshot.Status == LicenseActivationStatus.ClientUpdateRequired)
            {
                _ = Task.Run(async () =>
                {
                    try { await _ipc.SendDetailedAsync(IpcMessageType.CheckForUpdates, null, null, null, _lifetimeCts.Token).ConfigureAwait(false); } catch { }
                });
            }
        }

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "license:state-changed",
                snapshot
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void OnBackendUpdateStateChanged(object? sender, UpdateStatusSnapshot snapshot)
    {
        if (_disposed) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "update:state-changed",
                snapshot
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    private void OnAiProcessStatusChanged(BiosOptimizer.Core.V4.AIProcessKiller.AIProcessKillerStatusSnapshot snapshot)
    {
        if (_disposed) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "ai-process-killer:status-changed",
                status = snapshot
            }, JsonOptions);
            _postJson(payload);
        }
        catch { }
    }

    public void Dispose()
    {
        if (ActiveInstance == this) ActiveInstance = null;
        if (_disposed) return;
        _disposed = true;
        _aiProcessEngine.StatusChanged -= OnAiProcessStatusChanged;
        InProcessBackend.Instance.LicenseStateChanged -= OnBackendLicenseStateChanged;
        InProcessBackend.Instance.UpdateStateChanged -= OnBackendUpdateStateChanged;
        try { _lifetimeCts.Cancel(); } catch { }
        _telemetry.Dispose();
        _workload.Dispose();
        _inputSampler.Dispose();
        _ipc.Dispose();
        _lifetimeCts.Dispose();
    }
}
