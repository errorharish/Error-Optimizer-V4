using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Service;

namespace ErrorOptimizerPrototypeHost.Services;

public enum BackendConnectionState
{
    Connecting,
    Connected,
    Degraded,
    Offline
}

public enum ServiceScmState
{
    Unknown,
    NotInstalled,
    Stopped,
    StartPending,
    StopPending,
    Running,
    Paused
}

public sealed record ServiceHealthSnapshot(
    bool Healthy,
    BackendConnectionState State,
    string ProtocolVersion,
    string ServiceVersion,
    string PipeName,
    string Message,
    double LatencyMs,
    IpcHandshakeResponse? Handshake,
    ServiceScmState ScmState = ServiceScmState.Unknown);

public sealed record IpcSendOutcome(
    IpcResponse Response,
    bool PipeReachable,
    bool MayHaveMutated = false);

/// <summary>
/// Client for the background engine hosted inside this application process. Keeps the former
/// service-client surface so callers are unchanged; requests go straight to the router, with no pipe.
/// </summary>
public sealed class ServiceIpcClient : IDisposable
{
    private const string ChannelName = "InProcess";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private BackendConnectionState _state = BackendConnectionState.Connecting;
    private IpcHandshakeResponse? _lastHandshake;
    private string _lastMessage = "Background engine check not yet performed.";
    private bool _disposed;

    public BackendConnectionState State => _state;
    public string ActivePipeName => ChannelName;
    public IpcHandshakeResponse? LastHandshake => _lastHandshake;
    public string LastMessage => _lastMessage;

    public static int GetDefaultTimeoutMs(IpcMessageType type) => type switch
    {
        IpcMessageType.GetVersion or
        IpcMessageType.GetDashboard or
        IpcMessageType.GetSystemToolsCatalog or
        IpcMessageType.GetSystemToolJobStatus or
        IpcMessageType.CancelSystemToolJob or
        IpcMessageType.GetSystemToolReport or
        IpcMessageType.GetLicenseStatus or
        IpcMessageType.GetUpdateStatus or
        IpcMessageType.SkipUpdateVersion or
        IpcMessageType.TrackPwfSocialClick or
        IpcMessageType.V4GetLiveMetrics => 5000,

        IpcMessageType.CheckForUpdates or
        IpcMessageType.RefreshPwfEcosystem or
        IpcMessageType.FetchProtectedResourceMetadata or
        IpcMessageType.SetUpdateChannel => 30000,
        IpcMessageType.DownloadUpdate => 300000,
        IpcMessageType.InstallUpdate => 60000,

        IpcMessageType.ActivateLicense or
        IpcMessageType.DeactivateLocalLicense or
        IpcMessageType.ResetLicenseDevice => 20000,

        IpcMessageType.GetSystemInfo or
        IpcMessageType.GetHardwareInfo or
        IpcMessageType.GetMachineProfile or
        IpcMessageType.GetStartupItems or
        IpcMessageType.GetServices or
        IpcMessageType.GetNetworkStatus or
        IpcMessageType.GetStorageStatus or
        IpcMessageType.ScanCleaner or
        IpcMessageType.GetDebloatItems or
        IpcMessageType.GetBiosCapabilities or
        IpcMessageType.GetProcessCandidates or
        IpcMessageType.PlanInputOptimization or
        IpcMessageType.PlanRegistryTweak or
        IpcMessageType.PlanNetworkOptimization or
        IpcMessageType.ScanStorageCategories or
        IpcMessageType.GetPowerPlans or
        IpcMessageType.GetRestorePoints or
        IpcMessageType.CheckSystemRestoreStatus or
        IpcMessageType.GetSystemProtectionStatus or
        IpcMessageType.CreateApplicationBackup or
        IpcMessageType.ValidateBackupIntegrity or
        IpcMessageType.DeleteBackup or
        IpcMessageType.V4ScanProcessIntelligence or
        IpcMessageType.V4GetMaximumPerformancePlan or
        IpcMessageType.ApexScan or
        IpcMessageType.ApexPlan or
        IpcMessageType.ApexGetStatus or
        IpcMessageType.EmulatorDebloatDetect or
        IpcMessageType.EmulatorDebloatConnect or
        IpcMessageType.EmulatorDebloatGetPackages or
        IpcMessageType.EmulatorDebloatConnectCustom or
        IpcMessageType.EmulatorDebloatDisconnect or
        IpcMessageType.EmulatorDebloatListDevices or
        IpcMessageType.EmulatorDebloatRestartAdb or
        IpcMessageType.EmulatorDebloatInspectPackage or
        IpcMessageType.EmulatorPerfInspect or
        IpcMessageType.EmulatorFreeFireFpsBoostInspect or
        IpcMessageType.DebloatGetUnifiedCatalog or
        IpcMessageType.DebloatGetInstalledApps or
        IpcMessageType.DebloatGetHistory => 45000,

        IpcMessageType.EnableSystemProtection or
        IpcMessageType.DisableSystemProtection => 60000,

        IpcMessageType.CreateRestorePoint or
        IpcMessageType.ApplyTier or
        IpcMessageType.RestoreTier or
        IpcMessageType.RestoreBackup or
        IpcMessageType.ExecuteOneClick or
        IpcMessageType.ApplyDebloatItems or
        IpcMessageType.ApplyStorageCleanup or
        IpcMessageType.ScanLargeFiles or
        IpcMessageType.ScanDuplicateFiles or
        IpcMessageType.ExecuteServicingTool or
        IpcMessageType.ExecuteSystemTool or
        IpcMessageType.V4ExecuteMaximumPerformancePass or
        IpcMessageType.V4ExecuteFullOptimization or
        IpcMessageType.ApplyRegistryTweak => 240000,

        IpcMessageType.V4RollbackMaximumPerformance or
        IpcMessageType.RestoreRegistryTweak or
        IpcMessageType.EmulatorFreeFireFpsBoostApply or
        IpcMessageType.EmulatorFreeFireFpsBoostRemove or
        IpcMessageType.TriggerAutoOptimizeNow => 120000,

        IpcMessageType.CreateCustomAiPlan or
        IpcMessageType.ApplyPowerPlan or
        IpcMessageType.RestorePowerPlan or
        IpcMessageType.EnableUltimatePerformance or
        IpcMessageType.DeleteCustomAiPlan => 90000,

        IpcMessageType.EmulatorDebloatSafeDebloat or
        IpcMessageType.EmulatorDebloatCustomAction or
        IpcMessageType.EmulatorDebloatAdvancedUninstall or
        IpcMessageType.EmulatorDebloatRestore or
        IpcMessageType.EmulatorDebloatInstallApk or
        IpcMessageType.EmulatorPerfApply or
        IpcMessageType.EmulatorPerfRollback or
        IpcMessageType.DebloatExecuteUnified or
        IpcMessageType.DebloatUninstallApps => 86_400_000, // waits for the user to finish the vendor uninstaller

        IpcMessageType.ApexExecute or
        IpcMessageType.ApexRollback => 300000,

        _ => 15000
    };

    public async Task<ServiceHealthSnapshot> CheckHealthAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sw = Stopwatch.StartNew();

        IpcResponse resp = await SendAsync(IpcMessageType.GetVersion, null, 5000, ct).ConfigureAwait(false);
        sw.Stop();

        if (!resp.Success || string.IsNullOrWhiteSpace(resp.Data))
        {
            var engineState = InspectScmState();
            string err = !string.IsNullOrWhiteSpace(resp.ErrorMessage)
                ? resp.ErrorMessage
                : "The background engine did not respond.";
            var connState = engineState == ServiceScmState.StartPending
                ? BackendConnectionState.Connecting
                : BackendConnectionState.Offline;

            UpdateConnectionState(connState, err, null);
            return new ServiceHealthSnapshot(false, connState, "v2", string.Empty, ActivePipeName, err,
                sw.Elapsed.TotalMilliseconds, _lastHandshake, engineState);
        }

        IpcHandshakeResponse? handshake = null;
        string serviceVersion = resp.Data.Trim();
        string protocolVersion = "v2";
        bool protocolValid = true;
        string statusMsg;

        try
        {
            if (resp.Data.TrimStart().StartsWith('{'))
            {
                handshake = JsonSerializer.Deserialize<IpcHandshakeResponse>(resp.Data, JsonOptions);
                if (handshake != null)
                {
                    if (!string.IsNullOrWhiteSpace(handshake.ServiceVersion))
                        serviceVersion = handshake.ServiceVersion;
                    if (!string.IsNullOrWhiteSpace(handshake.ProtocolVersion))
                    {
                        protocolVersion = handshake.ProtocolVersion;
                        protocolValid = string.Equals(protocolVersion, "v2", StringComparison.OrdinalIgnoreCase) ||
                                        protocolVersion.StartsWith("2.", StringComparison.OrdinalIgnoreCase);
                    }
                    statusMsg = protocolValid
                        ? $"Connected to {handshake.ServiceName} v{serviceVersion} via {ActivePipeName} ({handshake.Status})"
                        : $"Protocol mismatch on {ActivePipeName}: expected v2, got '{protocolVersion}'";
                }
                else
                {
                    statusMsg = $"Connected to the background engine via {ActivePipeName}";
                }
            }
            else
            {
                statusMsg = $"Connected to the background engine ({serviceVersion}) via {ActivePipeName}";
            }
        }
        catch (JsonException)
        {
            statusMsg = $"Connected to the background engine ({serviceVersion}) via {ActivePipeName}";
        }

        var nextState = protocolValid ? BackendConnectionState.Connected : BackendConnectionState.Degraded;
        UpdateConnectionState(nextState, statusMsg, handshake);

        return new ServiceHealthSnapshot(
            Healthy: protocolValid,
            State: nextState,
            ProtocolVersion: protocolVersion,
            ServiceVersion: serviceVersion,
            PipeName: ActivePipeName,
            Message: statusMsg,
            LatencyMs: sw.Elapsed.TotalMilliseconds,
            Handshake: handshake);
    }

    public async Task<IpcResponse> SendAsync(
        IpcMessageType type,
        string? payload = null,
        int? timeoutMsOverride = null,
        CancellationToken ct = default)
    {
        var outcome = await SendDetailedAsync(type, payload, timeoutMsOverride, ct).ConfigureAwait(false);
        return outcome.Response;
    }

    public async Task<IpcSendOutcome> SendDetailedAsync(
        IpcMessageType type,
        string? payload = null,
        int? timeoutMsOverride = null,
        CancellationToken ct = default) =>
        await SendDetailedAsync(type, payload, timeoutMsOverride, null, ct).ConfigureAwait(false);

    public async Task<IpcSendOutcome> SendDetailedAsync(
        IpcMessageType type,
        string? payload,
        int? timeoutMsOverride,
        Action<IpcResponse>? onProgress,
        CancellationToken ct = default)
    {
        if (_disposed)
            return new IpcSendOutcome(Fail("IPC client is disposed."), PipeReachable: false);

        ct.ThrowIfCancellationRequested();
        var backend = InProcessBackend.Instance;
        if (!await backend.StartAsync().ConfigureAwait(false))
        {
            string offline = backend.FailureReason ?? "Background engine is stopped.";
            UpdateConnectionState(BackendConnectionState.Offline, offline, _lastHandshake);
            return new IpcSendOutcome(Fail(offline), PipeReachable: false);
        }

        int timeoutMs = timeoutMsOverride ?? GetDefaultTimeoutMs(type);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        Task<IpcResponse> work = backend.DispatchAsync(
            new IpcMessage { Type = type, Payload = payload },
            progress =>
            {
                // Live progress resets the inactivity timeout so active batches never falsely time out.
                try { timeoutCts.CancelAfter(timeoutMs); } catch (ObjectDisposedException) { return; }
                try { onProgress?.Invoke(progress); } catch { }
            });

        try
        {
            IpcResponse response = await work.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            UpdateConnectionState(BackendConnectionState.Connected, "Background engine running.", _lastHandshake);
            return new IpcSendOutcome(response, PipeReachable: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // As with the former service, an abandoned wait does not abort a running operation.
            string timedOut = $"Timed out waiting for '{type}' ({timeoutMs} ms).";
            UpdateConnectionState(BackendConnectionState.Degraded, timedOut, _lastHandshake);
            return new IpcSendOutcome(Fail(timedOut), PipeReachable: true, MayHaveMutated: true);
        }
    }

    public static ServiceScmState InspectScmState(out string resolvedServiceName)
    {
        resolvedServiceName = "InProcessBackend";
        var backend = InProcessBackend.Instance;
        if (backend.IsRunning) return ServiceScmState.Running;
        if (backend.IsStarting) return ServiceScmState.StartPending;
        return ServiceScmState.Stopped;
    }

    public static ServiceScmState InspectScmState() => InspectScmState(out _);

    public static bool TryStartService(out string diagnostic)
    {
        _ = InProcessBackend.Instance.StartAsync();
        var state = InspectScmState();
        bool ok = state is ServiceScmState.Running or ServiceScmState.StartPending;
        diagnostic = ok
            ? "Background engine is hosted in this application."
            : InProcessBackend.Instance.FailureReason ?? "Background engine is stopped.";
        return ok;
    }

    public async Task<bool> WaitForServiceInitializationAsync(int timeoutMs = 8000, CancellationToken ct = default)
    {
        try
        {
            return await InProcessBackend.Instance.StartAsync()
                .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private void UpdateConnectionState(BackendConnectionState nextState, string message, IpcHandshakeResponse? handshake)
    {
        _state = nextState;
        _lastMessage = message;
        if (handshake != null)
            _lastHandshake = handshake;
    }

    private static IpcResponse Fail(string error) => new() { Success = false, ErrorMessage = error };

    public void Dispose() => _disposed = true;
}