#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public interface IEmulatorDebloaterService
    {
        Task<EmulatorDebloatScanResponse> DetectEmulatorsAsync(CancellationToken ct = default);
        Task<EmulatorDebloatScanResponse> ConnectAndScanAsync(
            string? instanceId = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorOperationBatchResponse> ExecuteSafeDebloatAsync(
            string instanceId,
            string? expectedDeviceSerial = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default,
            IReadOnlyCollection<string>? userProtectedPackages = null);
        Task<EmulatorOperationBatchResponse> ExecuteCustomActionAsync(
            EmulatorOperationRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorOperationBatchResponse> ExecuteAdvancedUninstallAsync(
            EmulatorOperationRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorOperationBatchResponse> RestoreAsync(
            EmulatorRestoreRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        List<EmulatorTransactionEntryDto> GetTransactionHistory();
        Task<EmulatorDevicesResponse> ListConnectedDevicesAsync(CancellationToken ct = default);
        Task<EmulatorDebloatScanResponse> ConnectCustomAndScanAsync(
            EmulatorConnectRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorDevicesResponse> DisconnectDeviceAsync(
            EmulatorDisconnectRequest? request = null,
            CancellationToken ct = default);
        Task<EmulatorRestartAdbResponse> RestartAdbServerAsync(string? instanceId = null, CancellationToken ct = default);
        Task<EmulatorInstallApkResponse> InstallApkAsync(
            EmulatorInstallApkRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorPackageInspectResponse> InspectPackageAsync(
            EmulatorPackageInspectRequest request,
            CancellationToken ct = default);
        Task<EmulatorConfigExportResponse> ExportConfigAsync(
            EmulatorConfigExportRequest request,
            CancellationToken ct = default);
        Task<FreeFireFpsBoostInspectResponse> InspectFpsBoostAsync(
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<FreeFireFpsBoostApplyResponse> ApplyFpsBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<FreeFireFpsBoostApplyResponse> RemoveFpsBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
    }

    public interface IEmulatorPerformanceService
    {
        Task<EmulatorPerformanceScanResponse> InspectAllAsync(
            string? instanceId = null,
            string? expectedDeviceSerial = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorPerformanceBatchResponse> ApplyTweaksAsync(
            EmulatorPerformanceApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        Task<EmulatorPerformanceBatchResponse> RollbackAsync(
            EmulatorPerformanceRollbackRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default);
        List<EmulatorPerformanceHistoryEntryDto> GetHistory();
    }

    /// <summary>
    /// Single authoritative backend engine orchestrating Emulator Discovery, ADB Connectivity,
    /// Package Inventory & Classification, Safe Debloat (Disable), Aggressive Uninstall,
    /// 83-Tweak Performance Engine, Verification, Backup Export & Rollback.
    /// </summary>
    public sealed class EmulatorDebloaterService : IEmulatorDebloaterService
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly EmulatorDiscoveryService _discovery;
        private readonly PackageClassificationService _classifier;
        private readonly PackageInventoryService _inventory;
        private readonly EmulatorBackupService _backup;
        private readonly SafeDebloatEngine _safeDebloat;
        private readonly AggressiveUninstallEngine _uninstallEngine;
        private readonly EmulatorConfigExportService _configExport;
        private readonly FreeFireFpsBoostService _fpsBoost;
        private readonly Func<List<EmulatorInstanceDto>>? _overrideInstances;

        public EmulatorDebloaterService(
            IAdbCommandExecutor? adb = null,
            EmulatorBackupService? backup = null,
            Func<List<EmulatorInstanceDto>>? overrideInstances = null,
            IBatScriptRunner? batRunner = null,
            string? scriptSearchRoot = null)
        {
            _adb = adb ?? new AdbCommandExecutor();
            _conn = new AdbConnectionManager(_adb);
            _discovery = new EmulatorDiscoveryService(_adb, _conn);
            _classifier = new PackageClassificationService();
            _inventory = new PackageInventoryService(_adb, _classifier);
            _backup = backup ?? new EmulatorBackupService();
            _safeDebloat = new SafeDebloatEngine(_adb, _conn, _inventory, _classifier, _backup);
            _uninstallEngine = new AggressiveUninstallEngine(_adb, _conn, _inventory, _classifier, _backup);
            _configExport = new EmulatorConfigExportService();
            _overrideInstances = overrideInstances;
            _fpsBoost = new FreeFireFpsBoostService(_adb, _conn, _discovery, _backup, batRunner, overrideInstances, scriptSearchRoot);
        }

        internal IAdbCommandExecutor Adb => _adb;
        internal AdbConnectionManager Conn => _conn;
        internal EmulatorDiscoveryService Discovery => _discovery;
        internal EmulatorBackupService Backup => _backup;

        public Task<EmulatorDebloatScanResponse> DetectEmulatorsAsync(CancellationToken ct = default)
        {
            if (_overrideInstances != null)
            {
                var insts = _overrideInstances();
                var pref = insts.FirstOrDefault(i => i.IsRunning) ?? insts.FirstOrDefault();
                return Task.FromResult(new EmulatorDebloatScanResponse
                {
                    Success = true,
                    EmulatorInstalled = insts.Count > 0,
                    EmulatorRunning = insts.Any(i => i.IsRunning),
                    AdbServerRunning = AdbConnectionManager.IsAdbServerPortListening(),
                    DeviceConnected = false,
                    AndroidGuestReady = false,
                    ConnectionState = pref?.ConnectionState ?? EmulatorConnectionState.EmulatorNotInstalled,
                    ConnectionMessage = pref?.StatusMessage ?? "No emulator installed.",
                    DetectedEmulators = insts,
                    ActiveInstance = pref,
                    AdbResolvedPath = _discovery.ResolveAdbBinary(insts)?.ExecutablePath ?? string.Empty,
                    AdbResolutionSource = _discovery.ResolveAdbBinary(insts)?.ResolutionSource ?? "Not Found"
                });
            }

            return _discovery.BuildDetectionStatusAsync(attemptAutoConnect: false, ct: ct);
        }

        public async Task<EmulatorDebloatScanResponse> ConnectAndScanAsync(
            string? instanceId = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            progress?.Invoke(10, "Detecting installed emulators and ADB devices...");
            EmulatorDebloatScanResponse status;
            if (!string.IsNullOrWhiteSpace(instanceId) && instanceId.StartsWith("Custom:", StringComparison.OrdinalIgnoreCase))
            {
                string ep = instanceId["Custom:".Length..];
                return await ConnectCustomAndScanAsync(new EmulatorConnectRequest { InstanceId = instanceId, AdbEndpoint = ep }, progress, ct).ConfigureAwait(false);
            }

            status = await BuildStatusAsync(instanceId, attemptAutoConnect: true, ct).ConfigureAwait(false);
            return await PopulatePackagesAsync(status, null, progress, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorDebloatScanResponse> ConnectCustomAndScanAsync(
            EmulatorConnectRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            string? ep = request?.AdbEndpoint?.Trim();
            if (string.IsNullOrWhiteSpace(ep))
            {
                progress?.Invoke(15, "Discovering ADB endpoints automatically...");
                var autoStatus = await BuildStatusAsync(request?.InstanceId, attemptAutoConnect: true, ct).ConfigureAwait(false);
                if (!autoStatus.DeviceConnected)
                {
                    autoStatus.Success = false;
                    if (string.IsNullOrWhiteSpace(autoStatus.ConnectionMessage))
                    {
                        autoStatus.ConnectionMessage = "No reachable ADB emulator endpoint discovered.";
                    }
                    return autoStatus;
                }

                return await PopulatePackagesAsync(autoStatus, null, progress, ct).ConfigureAwait(false);
            }

            if (!EmulatorDiscoveryService.IsValidEndpoint(ep))
            {
                return new EmulatorDebloatScanResponse
                {
                    Success = false,
                    ConnectionState = EmulatorConnectionState.EmulatorRunningAdbDisconnected,
                    ConnectionMessage = $"Invalid ADB endpoint '{ep}'. Expected host:port (e.g. 127.0.0.1:5555)."
                };
            }

            progress?.Invoke(15, $"Connecting ADB to {ep}...");
            var resolved = _discovery.ResolveAdbBinary(_overrideInstances?.Invoke());
            if (resolved == null)
            {
                return new EmulatorDebloatScanResponse
                {
                    Success = false,
                    ConnectionState = EmulatorConnectionState.EmulatorNotInstalled,
                    ConnectionMessage = "No ADB / HD-Adb executable located on this machine."
                };
            }

            var (ok, serial, _, msg) = await _conn.ConnectEndpointAsync(resolved.ExecutablePath, ep!, ct).ConfigureAwait(false);
            var status = await BuildStatusAsync(serial, attemptAutoConnect: false, ct).ConfigureAwait(false);
            if (!ok)
            {
                status.Success = false;
                status.ConnectionMessage = msg;
                return status;
            }

            if (status.ActiveInstance == null)
            {
                status.ActiveInstance = new EmulatorInstanceDto
                {
                    EmulatorKind = "Custom ADB Target",
                    InstanceId = $"Custom:{serial}",
                    DisplayName = $"Custom ({serial})",
                    AdbExecutablePath = resolved.ExecutablePath,
                    AdbEndpoint = ep!,
                    DeviceSerial = serial,
                    IsRunning = true,
                    IdentityVerified = status.AndroidGuestReady,
                    ConnectionState = status.ConnectionState,
                    StatusMessage = msg
                };
            }

            return await PopulatePackagesAsync(status, null, progress, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorDevicesResponse> ListConnectedDevicesAsync(CancellationToken ct = default)
        {
            var resolved = _discovery.ResolveAdbBinary(_overrideInstances?.Invoke());
            if (resolved == null)
            {
                return new EmulatorDevicesResponse { Success = false, Message = "No ADB / HD-Adb executable located." };
            }
            return await _conn.ListDevicesAsync(resolved.ExecutablePath, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorDevicesResponse> DisconnectDeviceAsync(
            EmulatorDisconnectRequest? request = null,
            CancellationToken ct = default)
        {
            var resolved = _discovery.ResolveAdbBinary(_overrideInstances?.Invoke());
            if (resolved == null)
            {
                return new EmulatorDevicesResponse { Success = false, Message = "No ADB executable found." };
            }
            return await _conn.DisconnectDeviceAsync(resolved.ExecutablePath, request?.DeviceSerial, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorRestartAdbResponse> RestartAdbServerAsync(string? instanceId = null, CancellationToken ct = default)
        {
            var resolved = _discovery.ResolveAdbBinary(_overrideInstances?.Invoke());
            if (resolved == null)
            {
                return new EmulatorRestartAdbResponse { Success = false, Message = "No ADB / HD-Adb executable found." };
            }
            return await _conn.RestartAdbServerAsync(resolved.ExecutablePath, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorOperationBatchResponse> ExecuteSafeDebloatAsync(
            string instanceId,
            string? expectedDeviceSerial = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default,
            IReadOnlyCollection<string>? userProtectedPackages = null)
        {
            var (ok, target, err) = await ResolveVerifiedTargetAsync(instanceId, expectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorOperationBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            var res = await _safeDebloat.ExecuteDisableBatchAsync(target, null, userProtectedPackages, false, progress, ct).ConfigureAwait(false);
            res.UpdatedScan = await PopulatePackagesAsync(await BuildStatusAsync(target.InstanceId, false, ct).ConfigureAwait(false), userProtectedPackages, null, ct).ConfigureAwait(false);
            return res;
        }

        public async Task<EmulatorOperationBatchResponse> ExecuteCustomActionAsync(
            EmulatorOperationRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorOperationBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            EmulatorOperationBatchResponse res = request.Operation switch
            {
                EmulatorPackageOperation.UninstallUser0 =>
                    await _uninstallEngine.ExecuteUninstallBatchAsync(target, request.PackageIds, request.UserProtectedPackages, request.Confirmed, progress, ct).ConfigureAwait(false),
                EmulatorPackageOperation.EnablePackage or EmulatorPackageOperation.RestoreInstallExisting =>
                    await _safeDebloat.ExecuteDisableBatchAsync(target, request.PackageIds, request.UserProtectedPackages, enableInsteadOfDisable: true, progress, ct).ConfigureAwait(false),
                _ =>
                    await _safeDebloat.ExecuteDisableBatchAsync(target, request.PackageIds, request.UserProtectedPackages, enableInsteadOfDisable: false, progress, ct).ConfigureAwait(false)
            };

            res.UpdatedScan = await PopulatePackagesAsync(await BuildStatusAsync(target.InstanceId, false, ct).ConfigureAwait(false), request.UserProtectedPackages, null, ct).ConfigureAwait(false);
            return res;
        }

        public async Task<EmulatorOperationBatchResponse> ExecuteAdvancedUninstallAsync(
            EmulatorOperationRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorOperationBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            var res = await _uninstallEngine.ExecuteUninstallBatchAsync(target, request.PackageIds, request.UserProtectedPackages, request.Confirmed, progress, ct).ConfigureAwait(false);
            res.UpdatedScan = await PopulatePackagesAsync(await BuildStatusAsync(target.InstanceId, false, ct).ConfigureAwait(false), request.UserProtectedPackages, null, ct).ConfigureAwait(false);
            return res;
        }

        public async Task<EmulatorOperationBatchResponse> RestoreAsync(
            EmulatorRestoreRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await ResolveVerifiedTargetAsync(request.InstanceId, null, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorOperationBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            var history = _backup.GetPackageHistory().Where(t => !t.Restored && t.Success && t.Restorable).ToList();
            if (!request.RestoreAllSupported && request.TransactionIds.Count > 0)
            {
                var set = new HashSet<string>(request.TransactionIds, StringComparer.OrdinalIgnoreCase);
                history = history.Where(h => set.Contains(h.TransactionId)).ToList();
            }

            var batch = new EmulatorOperationBatchResponse { RequestedCount = history.Count };
            if (history.Count == 0)
            {
                batch.Success = true;
                batch.Message = "No restorable disabled/removed emulator packages found.";
                return batch;
            }

            var restoredTxIds = new List<string>();
            for (int i = 0; i < history.Count; i++)
            {
                var item = history[i];
                int pct = 10 + (int)((i + 1) * 85.0 / history.Count);
                progress?.Invoke(pct, $"Restoring {item.PackageId} ({i + 1}/{history.Count})...");

                string cmd = item.Operation == EmulatorPackageOperation.UninstallUser0
                    ? $"-s {target.DeviceSerial} shell cmd package install-existing --user 0 {item.PackageId}"
                    : $"-s {target.DeviceSerial} shell pm enable --user 0 {item.PackageId}";

                var run = await _adb.RunAsync(target.AdbExecutablePath, cmd, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                var verify = await _adb.RunAsync(target.AdbExecutablePath, $"-s {target.DeviceSerial} shell pm list packages -e {item.PackageId}", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                bool verified = run.Succeeded && PackageInventoryService.ParsePackageLines(verify.StdOut).Contains(item.PackageId);

                if (item.Operation == EmulatorPackageOperation.UninstallUser0 && run.Succeeded && !verified)
                {
                    await _adb.RunAsync(target.AdbExecutablePath, $"-s {target.DeviceSerial} shell pm enable --user 0 {item.PackageId}", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    verify = await _adb.RunAsync(target.AdbExecutablePath, $"-s {target.DeviceSerial} shell pm list packages -e {item.PackageId}", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    verified = PackageInventoryService.ParsePackageLines(verify.StdOut).Contains(item.PackageId);
                }

                batch.Results.Add(new EmulatorTransactionEntryDto
                {
                    BatchId = batch.BatchId,
                    InstanceId = target.InstanceId,
                    DeviceSerial = target.DeviceSerial,
                    PackageId = item.PackageId,
                    ApplicationName = item.ApplicationName,
                    Operation = EmulatorPackageOperation.EnablePackage,
                    PreviousState = item.ResultingState,
                    ResultingState = verified ? "ENABLED" : item.ResultingState,
                    BeforeState = item.ResultingState,
                    AfterState = verified ? "ENABLED" : item.ResultingState,
                    CommandResult = run.Succeeded ? "Exit 0" : run.CombinedOutput,
                    VerificationResult = verified ? "VERIFIED_ENABLED" : "READBACK_MISMATCH",
                    EligibilityCategory = verified ? EmulatorEligibilityCategory.RESTORED : EmulatorEligibilityCategory.FAILED,
                    Verified = verified,
                    Success = verified,
                    Message = verified ? "Restored and verified enabled." : $"Restore failed: {run.CombinedOutput}"
                });

                if (verified)
                {
                    batch.SucceededCount++;
                    restoredTxIds.Add(item.TransactionId);
                }
                else
                {
                    batch.FailedCount++;
                }
            }

            _backup.MarkPackageTransactionsRestored(restoredTxIds);
            batch.Success = batch.FailedCount == 0;
            batch.Message = $"Restored and verified {batch.SucceededCount}/{batch.RequestedCount} package(s).";
            batch.UpdatedScan = await PopulatePackagesAsync(await BuildStatusAsync(target.InstanceId, false, ct).ConfigureAwait(false), null, null, ct).ConfigureAwait(false);
            return batch;
        }

        public List<EmulatorTransactionEntryDto> GetTransactionHistory() => _backup.GetPackageHistory();

        public async Task<EmulatorInstallApkResponse> InstallApkAsync(
            EmulatorInstallApkRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorInstallApkResponse { Success = false, Message = err };

            progress?.Invoke(30, $"Installing {request.ApkPath} via ADB...");
            var res = await _uninstallEngine.InstallApkAsync(target, request.ApkPath, request.ReplaceExisting, ct).ConfigureAwait(false);
            progress?.Invoke(100, res.Message);
            return res;
        }

        public async Task<EmulatorPackageInspectResponse> InspectPackageAsync(
            EmulatorPackageInspectRequest request,
            CancellationToken ct = default)
        {
            string pkg = (request.PackageId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(pkg) || pkg.Any(c => !char.IsLetterOrDigit(c) && c != '.' && c != '_' && c != '-'))
            {
                return new EmulatorPackageInspectResponse
                {
                    Success = false,
                    PackageId = pkg,
                    Message = "Invalid Android package identifier."
                };
            }

            var (ok, target, err) = await ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
            {
                return new EmulatorPackageInspectResponse
                {
                    Success = false,
                    PackageId = pkg,
                    Message = err
                };
            }

            string adbPath = string.IsNullOrWhiteSpace(target.AdbExecutablePath)
                ? (_discovery.ResolveAdbBinary()?.ExecutablePath ?? string.Empty)
                : target.AdbExecutablePath;

            string raw = await _inventory.InspectSinglePackageAsync(adbPath, target.DeviceSerial, pkg, ct).ConfigureAwait(false);
            return new EmulatorPackageInspectResponse
            {
                Success = !string.IsNullOrWhiteSpace(raw),
                InstanceId = target.InstanceId,
                DeviceSerial = target.DeviceSerial,
                PackageId = pkg,
                DumpsysOutput = raw.Length > 16000 ? raw[..16000] + "\n... [truncated]" : raw,
                Message = !string.IsNullOrWhiteSpace(raw)
                    ? $"Retrieved live dumpsys package details for {pkg}."
                    : $"No dumpsys package output returned for {pkg}."
            };
        }

        public async Task<EmulatorConfigExportResponse> ExportConfigAsync(
            EmulatorConfigExportRequest request,
            CancellationToken ct = default)
        {
            var detected = await DetectEmulatorsAsync(ct).ConfigureAwait(false);
            var target = !string.IsNullOrWhiteSpace(request?.InstanceId)
                ? detected.DetectedEmulators.FirstOrDefault(i =>
                    i.InstanceId.Equals(request.InstanceId, StringComparison.OrdinalIgnoreCase) ||
                    i.DeviceSerial.Equals(request.InstanceId, StringComparison.OrdinalIgnoreCase))
                : null;
            target ??= detected.ActiveInstance ?? detected.DetectedEmulators.FirstOrDefault();

            return await _configExport.ExportConfigAsync(target, request?.DestinationZipPath, ct).ConfigureAwait(false);
        }

        public Task<FreeFireFpsBoostInspectResponse> InspectFpsBoostAsync(
            Action<int, string>? progress = null,
            CancellationToken ct = default) =>
            _fpsBoost.InspectTargetsAsync(progress, ct);

        public Task<FreeFireFpsBoostApplyResponse> ApplyFpsBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default) =>
            _fpsBoost.ApplyBoostAsync(request ?? new FreeFireFpsBoostApplyRequest(), progress, ct);

        public Task<FreeFireFpsBoostApplyResponse> RemoveFpsBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default) =>
            _fpsBoost.RemoveBoostAsync(request ?? new FreeFireFpsBoostApplyRequest(), progress, ct);

        internal async Task<(bool Ok, EmulatorInstanceDto? Target, string Error)> ResolveVerifiedTargetAsync(
            string? instanceId,
            string? expectedSerial,
            CancellationToken ct)
        {
            var status = await BuildStatusAsync(instanceId, attemptAutoConnect: false, ct, expectedSerial).ConfigureAwait(false);
            if (!status.DeviceConnected || status.ActiveInstance == null)
            {
                string errMsg = !string.IsNullOrWhiteSpace(expectedSerial) &&
                                status.ActiveInstance != null &&
                                !string.IsNullOrWhiteSpace(status.ActiveInstance.AdbEndpoint) &&
                                !AdbConnectionManager.EndpointMatchesSerial(status.ActiveInstance.AdbEndpoint, expectedSerial)
                    ? $"Target mismatch: instance '{status.ActiveInstance.InstanceId}' endpoint '{status.ActiveInstance.AdbEndpoint}' does not match expected '{expectedSerial}'."
                    : (string.IsNullOrWhiteSpace(status.ConnectionMessage)
                        ? "No online ADB Android emulator connected."
                        : status.ConnectionMessage);
                return (false, null, errMsg);
            }

            if (!string.IsNullOrWhiteSpace(expectedSerial) &&
                !AdbConnectionManager.EndpointMatchesSerial(status.ActiveInstance.DeviceSerial, expectedSerial))
            {
                return (false, null, $"Target mismatch: expected '{expectedSerial}', active device is '{status.ActiveInstance.DeviceSerial}'.");
            }

            if (!string.IsNullOrWhiteSpace(expectedSerial) &&
                !string.IsNullOrWhiteSpace(status.ActiveInstance.AdbEndpoint) &&
                !AdbConnectionManager.EndpointMatchesSerial(status.ActiveInstance.AdbEndpoint, expectedSerial))
            {
                bool multipleOnlineEmulators = status.ConnectedDevices.Count(d =>
                    d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial)) > 1;
                if (multipleOnlineEmulators ||
                    !AdbConnectionManager.EndpointMatchesSerial(status.ActiveInstance.DeviceSerial, expectedSerial))
                {
                    return (false, null, $"Target mismatch: instance '{status.ActiveInstance.InstanceId}' endpoint '{status.ActiveInstance.AdbEndpoint}' does not match '{expectedSerial}'.");
                }
            }

            if (string.IsNullOrWhiteSpace(status.ActiveInstance.AdbExecutablePath))
            {
                status.ActiveInstance.AdbExecutablePath = status.AdbResolvedPath;
            }

            return (true, status.ActiveInstance, string.Empty);
        }

        private async Task<EmulatorDebloatScanResponse> BuildStatusAsync(
            string? instanceId,
            bool attemptAutoConnect,
            CancellationToken ct,
            string? preferredDeviceSerial = null)
        {
            if (_overrideInstances != null)
            {
                var insts = _overrideInstances();
                var target = (!string.IsNullOrWhiteSpace(instanceId)
                    ? insts.FirstOrDefault(i => i.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase) || i.DeviceSerial.Equals(instanceId, StringComparison.OrdinalIgnoreCase))
                    : null) ?? insts.FirstOrDefault(i => i.IsRunning) ?? insts.FirstOrDefault();

                var resolvedAdb = _discovery.ResolveAdbBinary(insts);
                string adbPath = target?.AdbExecutablePath ?? resolvedAdb?.ExecutablePath ?? string.Empty;
                var devResp = !string.IsNullOrEmpty(adbPath) ? await _conn.ListDevicesAsync(adbPath, ct).ConfigureAwait(false) : new EmulatorDevicesResponse();
                if (attemptAutoConnect && !string.IsNullOrEmpty(adbPath))
                {
                    bool hasOnlineEmu = devResp.Devices.Any(d => d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial));
                    bool hasOffline = devResp.Devices.Any(d => d.State.Equals("offline", StringComparison.OrdinalIgnoreCase));
                    if (!hasOnlineEmu || hasOffline)
                    {
                        foreach (var ep in new[] { target?.AdbEndpoint, "127.0.0.1:5555", "127.0.0.1:5554" }
                                     .Where(x => !string.IsNullOrWhiteSpace(x))
                                     .Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            if (devResp.Devices.Any(d => AdbConnectionManager.EndpointMatchesSerial(d.Serial, ep) &&
                                                         d.State.Equals("offline", StringComparison.OrdinalIgnoreCase)))
                            {
                                await _conn.DisconnectDeviceAsync(adbPath, ep, ct).ConfigureAwait(false);
                            }
                            var (okConn, _, _, _) = await _conn.ConnectEndpointAsync(adbPath, ep!, ct).ConfigureAwait(false);
                            if (okConn) break;
                        }
                        devResp = await _conn.ListDevicesAsync(adbPath, ct).ConfigureAwait(false);
                    }
                }

                var online = EmulatorDiscoveryService.SelectMatchingOnlineEmulatorDevice(devResp.Devices, target, instanceId, preferredDeviceSerial);
                bool devConn = online != null;
                bool guestReady = false;
                var guestCap = new EmulatorGuestCapabilityDto();
                if (devConn && target != null)
                {
                    target.DeviceSerial = online!.Serial;
                    var g = await _conn.ProbeGuestReadinessAsync(adbPath, online.Serial, ct).ConfigureAwait(false);
                    guestReady = g.IsGuestReady;
                    if (guestReady)
                        guestCap = await _conn.ProbeGuestCapabilityAsync(adbPath, online.Serial, target, ct).ConfigureAwait(false);
                    target.AndroidVersion = g.AndroidVersion;
                    target.DeviceModel = g.DeviceModel;
                    target.DeviceManufacturer = g.DeviceManufacturer;
                    target.IdentityVerified = guestReady;
                    target.ConnectionState = guestReady ? EmulatorConnectionState.GuestAvailableAndReady : EmulatorConnectionState.AdbConnectedGuestInventoryUnavailable;
                }

                return new EmulatorDebloatScanResponse
                {
                    Success = true,
                    EmulatorInstalled = insts.Count > 0,
                    EmulatorRunning = insts.Any(i => i.IsRunning),
                    AdbServerRunning = devResp.Success || AdbConnectionManager.IsAdbServerPortListening(),
                    DeviceConnected = devConn,
                    AndroidGuestReady = guestReady,
                    AdbResolvedPath = adbPath,
                    AdbResolutionSource = resolvedAdb?.ResolutionSource ?? "Injected",
                    DetectedEmulators = insts,
                    ActiveInstance = target,
                    ConnectedDevices = devResp.Devices,
                    GuestCapability = guestCap,
                    ConnectionState = target?.ConnectionState ?? EmulatorConnectionState.EmulatorNotInstalled,
                    ConnectionMessage = target?.StatusMessage ?? devResp.Message
                };
            }

            return await _discovery.BuildDetectionStatusAsync(instanceId, attemptAutoConnect, ct, preferredDeviceSerial).ConfigureAwait(false);
        }

        private async Task<EmulatorDebloatScanResponse> PopulatePackagesAsync(
            EmulatorDebloatScanResponse status,
            IReadOnlyCollection<string>? userProtectedPackages,
            Action<int, string>? progress,
            CancellationToken ct)
        {
            if (!status.DeviceConnected || status.ActiveInstance == null || string.IsNullOrWhiteSpace(status.ActiveInstance.DeviceSerial))
                return status;

            progress?.Invoke(50, $"Retrieving installed Android packages from {status.ActiveInstance.DeviceSerial}...");
            string adbPath = string.IsNullOrWhiteSpace(status.ActiveInstance.AdbExecutablePath) ? status.AdbResolvedPath : status.ActiveInstance.AdbExecutablePath;

            var (ok, pkgs, msg) = await _inventory.GetInstalledPackagesAsync(adbPath, status.ActiveInstance.DeviceSerial, userProtectedPackages, ct).ConfigureAwait(false);
            if (!ok)
            {
                status.AndroidGuestReady = false;
                status.ConnectionState = EmulatorConnectionState.AdbConnectedGuestInventoryUnavailable;
                status.ConnectionMessage = msg;
                status.ActiveInstance.IdentityVerified = false;
                status.ActiveInstance.ConnectionState = EmulatorConnectionState.AdbConnectedGuestInventoryUnavailable;
                status.ActiveInstance.StatusMessage = msg;
                status.Packages = new List<EmulatorPackageDto>();
                status.TotalCount = 0;
                return status;
            }

            status.Packages = pkgs;
            status.TotalCount = pkgs.Count;
            status.SafeToDisableCount = pkgs.Count(p => p.SafetyTier == EmulatorSafetyTier.SafeToDisable);
            status.ReviewRequiredCount = pkgs.Count(p => p.SafetyTier == EmulatorSafetyTier.ReviewRequired);
            status.ProtectedCount = pkgs.Count(p => p.SafetyTier == EmulatorSafetyTier.Protected);
            status.DisabledCount = pkgs.Count(p => !p.IsEnabled && p.IsInstalledForUser0);
            status.UninstalledCount = pkgs.Count(p => !p.IsInstalledForUser0);
            status.UserInstalledCount = pkgs.Count(p => !p.IsSystemApp);
            status.SystemAppsCount = pkgs.Count(p => p.IsSystemApp);
            status.LastScannedUtc = DateTime.UtcNow;
            progress?.Invoke(100, msg);
            return status;
        }
    }

    public sealed class EmulatorPerformanceService : IEmulatorPerformanceService
    {
        private readonly EmulatorDebloaterService _coordinator;
        private readonly PerformanceVerificationService _verifier;
        private readonly EmulatorPerformanceEngine _engine;
        private readonly EmulatorRollbackService _rollback;

        public EmulatorPerformanceService(
            IAdbCommandExecutor? adb = null,
            EmulatorBackupService? backup = null,
            Func<List<EmulatorInstanceDto>>? overrideInstances = null)
        {
            var effectiveAdb = adb ?? new AdbCommandExecutor();
            var effectiveBackup = backup ?? new EmulatorBackupService();
            _coordinator = new EmulatorDebloaterService(effectiveAdb, effectiveBackup, overrideInstances);
            _verifier = new PerformanceVerificationService(effectiveAdb);
            _engine = new EmulatorPerformanceEngine(effectiveAdb, _coordinator.Conn, _verifier, effectiveBackup);
            _rollback = new EmulatorRollbackService(effectiveAdb, _coordinator.Conn, _verifier, effectiveBackup);
        }

        public async Task<EmulatorPerformanceScanResponse> InspectAllAsync(
            string? instanceId = null,
            string? expectedDeviceSerial = null,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await _coordinator.ResolveVerifiedTargetAsync(instanceId, expectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorPerformanceScanResponse { Success = false, InstanceId = instanceId ?? "", Message = err };

            return await _engine.InspectAllAsync(target, progress, ct).ConfigureAwait(false);
        }

        public async Task<EmulatorPerformanceBatchResponse> ApplyTweaksAsync(
            EmulatorPerformanceApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await _coordinator.ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorPerformanceBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            var res = await _engine.ApplyTweaksAsync(target, request, progress, ct).ConfigureAwait(false);
            res.UpdatedScan = await _engine.InspectAllAsync(target, null, ct).ConfigureAwait(false);
            res.RemainingCount = res.UpdatedScan.EligibleCount;
            return res;
        }

        public async Task<EmulatorPerformanceBatchResponse> RollbackAsync(
            EmulatorPerformanceRollbackRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var (ok, target, err) = await _coordinator.ResolveVerifiedTargetAsync(request.InstanceId, request.ExpectedDeviceSerial, ct).ConfigureAwait(false);
            if (!ok || target == null)
                return new EmulatorPerformanceBatchResponse { AbortedDueToSafety = true, AbortReason = err, Message = err };

            var res = await _rollback.RollbackTweaksAsync(target, request, progress, ct).ConfigureAwait(false);
            res.UpdatedScan = await _engine.InspectAllAsync(target, null, ct).ConfigureAwait(false);
            return res;
        }

        public List<EmulatorPerformanceHistoryEntryDto> GetHistory() => _coordinator.Backup.GetPerformanceHistory();
    }
}
