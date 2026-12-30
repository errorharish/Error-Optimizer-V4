#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public interface IBatScriptRunner
    {
        Task<(int ExitCode, string Output)> RunBatAsync(
            string batFilePath,
            TimeSpan timeout,
            CancellationToken ct = default);
    }

    public sealed class ProcessBatScriptRunner : IBatScriptRunner
    {
        public async Task<(int ExitCode, string Output)> RunBatAsync(
            string batFilePath,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c \"{batFilePath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(batFilePath) ?? Path.GetTempPath()
            };

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try { proc.StandardInput.Close(); } catch { }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeout);

            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return (-1, "BAT execution timed out.");
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            string combined = string.IsNullOrWhiteSpace(stderr)
                ? stdout.Trim()
                : $"{stdout}\n{stderr}".Trim();
            return (proc.ExitCode, combined);
        }
    }

    /// <summary>
    /// Unified Free Fire FPS Boost workflow supporting both MSI App Player 5 and BlueStacks 5
    /// using the authoritative deploy-version-x3.bat payload and emulator-specific path/ADB adapters.
    /// </summary>
    public sealed class FreeFireFpsBoostService
    {
        internal const string EmbeddedScriptResourceName = "BiosOptimizer.Core.Assets.deploy-version-x3.bat";
        private const string OriginalDestDeclaration = "set \"DEST=C:\\Program Files\\BlueStacks_msi5\"";

        private sealed record EmulatorAdapterSpec(
            FpsBoostEmulatorTarget Target,
            string DisplayName,
            string Kind,
            string DefaultInstallFolder,
            string DefaultDataFolder);

        private static readonly IReadOnlyDictionary<FpsBoostEmulatorTarget, EmulatorAdapterSpec> Adapters =
            new Dictionary<FpsBoostEmulatorTarget, EmulatorAdapterSpec>
            {
                [FpsBoostEmulatorTarget.MsiAppPlayer5] = new(
                    FpsBoostEmulatorTarget.MsiAppPlayer5,
                    "MSI App Player 5",
                    "MSI App Player 5",
                    "BlueStacks_msi5",
                    "BlueStacks_msi5"),
                [FpsBoostEmulatorTarget.BlueStacks5] = new(
                    FpsBoostEmulatorTarget.BlueStacks5,
                    "BlueStacks 5",
                    "BlueStacks 5",
                    "BlueStacks_nxt",
                    "BlueStacks_nxt")
            };

        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly EmulatorDiscoveryService _discovery;
        private readonly EmulatorBackupService _backup;
        private readonly IBatScriptRunner _batRunner;
        private readonly Func<List<EmulatorInstanceDto>>? _overrideInstances;
        private readonly string? _scriptSearchRoot;
        private readonly SemaphoreSlim _applyGate = new(1, 1);

        public FreeFireFpsBoostService(
            IAdbCommandExecutor adb,
            AdbConnectionManager conn,
            EmulatorDiscoveryService discovery,
            EmulatorBackupService backup,
            IBatScriptRunner? batRunner = null,
            Func<List<EmulatorInstanceDto>>? overrideInstances = null,
            string? scriptSearchRoot = null)
        {
            _adb = adb;
            _conn = conn;
            _discovery = discovery;
            _backup = backup;
            _batRunner = batRunner ?? new ProcessBatScriptRunner();
            _overrideInstances = overrideInstances;
            _scriptSearchRoot = scriptSearchRoot;
        }

        public async Task<FreeFireFpsBoostInspectResponse> InspectTargetsAsync(
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            progress?.Invoke(15, "Resolving emulator installations for MSI App Player 5 and BlueStacks 5...");
            var instances = _overrideInstances?.Invoke() ?? _discovery.DetectInstalledInstances();

            var (_, scriptSource, scriptErr) = ResolveAuthoritativeBatScript();
            bool scriptAvailable = string.IsNullOrWhiteSpace(scriptErr);

            var targets = new List<FpsBoostTargetStatusDto>(2);
            foreach (var target in new[] { FpsBoostEmulatorTarget.MsiAppPlayer5, FpsBoostEmulatorTarget.BlueStacks5 })
            {
                ct.ThrowIfCancellationRequested();
                targets.Add(await BuildTargetStatusAsync(target, instances, ct).ConfigureAwait(false));
            }

            progress?.Invoke(100, "Free Fire FPS Boost target inspection complete.");
            return new FreeFireFpsBoostInspectResponse
            {
                Success = true,
                ScriptAvailable = scriptAvailable,
                ScriptSource = scriptAvailable ? scriptSource : scriptErr,
                Message = scriptAvailable
                    ? "Emulator targets inspected."
                    : $"Optimization script unavailable: {scriptErr}",
                Targets = targets,
                ScannedAtUtc = DateTime.UtcNow
            };
        }

        public async Task<FreeFireFpsBoostApplyResponse> ApplyBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var resolvedTarget = ResolveRequestedTarget(request);
            var spec = Adapters[resolvedTarget];

            if (!request.Confirmed)
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    RequiresConfirmation = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = $"Explicit confirmation is required before applying HIGH RISK optimization to {spec.DisplayName}."
                };
            }

            if (!await _applyGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    AlreadyRunning = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = "Free Fire FPS Boost deployment is already in progress. Wait for completion."
                };
            }

            string? tempBatPath = null;
            try
            {
                progress?.Invoke(10, $"Validating {spec.DisplayName} installation...");
                var instances = _overrideInstances?.Invoke() ?? _discovery.DetectInstalledInstances();
                var targetStatus = await BuildTargetStatusAsync(resolvedTarget, instances, ct).ConfigureAwait(false);

                if (!targetStatus.IsInstalled || string.IsNullOrWhiteSpace(targetStatus.InstallDir))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        Message = targetStatus.AvailabilityMessage
                    };
                }

                if (!string.IsNullOrWhiteSpace(request.ExpectedInstallDir) &&
                    !Path.GetFullPath(targetStatus.InstallDir).Equals(
                        Path.GetFullPath(request.ExpectedInstallDir),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = $"Target configuration mismatch for {spec.DisplayName}."
                    };
                }

                if (!IsSafeEmulatorInstallDir(targetStatus.InstallDir, spec.DefaultInstallFolder))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = $"Safety check rejected target configuration for {spec.DisplayName}."
                    };
                }

                progress?.Invoke(28, $"Checking ADB & configuration for {spec.DisplayName}...");
                if (targetStatus.IsRunning && _overrideInstances == null)
                {
                    progress?.Invoke(38, $"Closing active {spec.DisplayName} processes before optimization...");
                    StopTargetInstallPlayerProcesses(targetStatus.InstallDir);
                }

                progress?.Invoke(50, $"Preparing FPS Boost optimization package for {spec.DisplayName}...");
                var (rawBat, scriptSource, scriptErr) = ResolveAuthoritativeBatScript();
                if (!string.IsNullOrWhiteSpace(scriptErr) || string.IsNullOrWhiteSpace(rawBat))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = "FPS Boost optimization resource is unavailable in this installation."
                    };
                }

                string dllDestPath = Path.Combine(targetStatus.InstallDir, "version.dll");
                var (hadBackup, backupPath) = _backup.BackupExistingFile(dllDestPath, spec.DefaultInstallFolder);

                string preparedBat = PrepareTargetBatContent(rawBat, targetStatus.InstallDir);
                tempBatPath = Path.Combine(Path.GetTempPath(), $"eo_ff_boost_{Guid.NewGuid():N}.bat");
                await File.WriteAllTextAsync(tempBatPath, preparedBat, Encoding.ASCII, ct).ConfigureAwait(false);

                progress?.Invoke(72, $"Applying Free Fire FPS Boost to {spec.DisplayName}...");
                var (exitCode, batOutput) = await _batRunner.RunBatAsync(tempBatPath, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    bool accessDenied = exitCode == 5 ||
                                        batOutput.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                                        batOutput.Contains("denied", StringComparison.OrdinalIgnoreCase);
                    string failMsg = accessDenied
                        ? $"Administrator permission required to optimize {spec.DisplayName}. Close {spec.DisplayName} and run ERROR OPTIMIZER V4 as Administrator."
                        : $"FPS Boost optimization failed (exit code {exitCode}) for {spec.DisplayName}.";

                    _backup.RecordFpsBoostTransaction(new EmulatorBackupService.FpsBoostTransactionRecord
                    {
                        Target = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        DeployedDllPath = dllDestPath,
                        BackupPath = backupPath,
                        Success = false,
                        Message = failMsg
                    });

                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        RequiresAdminPrivileges = accessDenied,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        ConfigPath = targetStatus.ConfigPath,
                        AdbExecutablePath = targetStatus.AdbExecutablePath,
                        AdbEndpoint = targetStatus.AdbEndpoint,
                        ScriptSource = scriptSource,
                        HadExistingBackup = hadBackup,
                        BackupPath = backupPath,
                        ExitCode = exitCode,
                        Output = batOutput,
                        Message = failMsg
                    };
                }

                progress?.Invoke(90, $"Verifying deployed FPS Boost module for {spec.DisplayName}...");
                var (verified, dllSize, dllSha256, verifyErr) = VerifyDeployedPeDll(dllDestPath);
                if (!verified)
                {
                    string vErr = $"Deployment completed for {spec.DisplayName}, but verification failed ({verifyErr}).";
                    _backup.RecordFpsBoostTransaction(new EmulatorBackupService.FpsBoostTransactionRecord
                    {
                        Target = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        DeployedDllPath = dllDestPath,
                        BackupPath = backupPath,
                        Success = false,
                        Message = vErr
                    });

                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        ConfigPath = targetStatus.ConfigPath,
                        AdbExecutablePath = targetStatus.AdbExecutablePath,
                        AdbEndpoint = targetStatus.AdbEndpoint,
                        DeployedDllPath = dllDestPath,
                        ScriptSource = scriptSource,
                        HadExistingBackup = hadBackup,
                        BackupPath = backupPath,
                        ExitCode = exitCode,
                        Output = batOutput,
                        Message = vErr
                    };
                }

                string okMsg = $"Free Fire FPS Boost applied and verified for {spec.DisplayName}. Start or restart {spec.DisplayName} to apply.";
                _backup.RecordFpsBoostTransaction(new EmulatorBackupService.FpsBoostTransactionRecord
                {
                    Target = spec.DisplayName,
                    InstallDir = targetStatus.InstallDir,
                    DeployedDllPath = dllDestPath,
                    DeployedDllSha256 = dllSha256,
                    BackupPath = backupPath,
                    Success = true,
                    Message = okMsg
                });

                var refreshed = await InspectTargetsAsync(null, ct).ConfigureAwait(false);
                progress?.Invoke(100, okMsg);

                return new FreeFireFpsBoostApplyResponse
                {
                    Success = true,
                    Verified = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    InstallDir = targetStatus.InstallDir,
                    ConfigPath = targetStatus.ConfigPath,
                    AdbExecutablePath = targetStatus.AdbExecutablePath,
                    AdbEndpoint = targetStatus.AdbEndpoint,
                    DeployedDllPath = dllDestPath,
                    DeployedDllSha256 = dllSha256,
                    DeployedDllBytes = dllSize,
                    HadExistingBackup = hadBackup,
                    BackupPath = backupPath,
                    ScriptSource = scriptSource,
                    ExitCode = exitCode,
                    Output = batOutput,
                    Message = okMsg,
                    UpdatedInspect = refreshed
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    RequiresAdminPrivileges = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = $"Administrator permission required to apply FPS Boost for {spec.DisplayName}."
                };
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempBatPath))
                {
                    try { if (File.Exists(tempBatPath)) File.Delete(tempBatPath); } catch { }
                }
                _applyGate.Release();
            }
        }

        public async Task<FreeFireFpsBoostApplyResponse> RemoveBoostAsync(
            FreeFireFpsBoostApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var resolvedTarget = ResolveRequestedTarget(request);
            var spec = Adapters[resolvedTarget];

            if (!request.Confirmed)
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    RequiresConfirmation = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = $"Explicit confirmation is required before removing FPS Boost from {spec.DisplayName}."
                };
            }

            if (!await _applyGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    AlreadyRunning = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = "An FPS Boost operation is already in progress. Wait for completion."
                };
            }

            try
            {
                progress?.Invoke(15, $"Validating {spec.DisplayName}...");
                var instances = _overrideInstances?.Invoke() ?? _discovery.DetectInstalledInstances();
                var targetStatus = await BuildTargetStatusAsync(resolvedTarget, instances, ct).ConfigureAwait(false);

                if (!targetStatus.IsInstalled || string.IsNullOrWhiteSpace(targetStatus.InstallDir))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        Message = targetStatus.AvailabilityMessage
                    };
                }

                if (!IsSafeEmulatorInstallDir(targetStatus.InstallDir, spec.DefaultInstallFolder))
                {
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = $"Safety check rejected target configuration for {spec.DisplayName}."
                    };
                }

                string dllPath = Path.Combine(targetStatus.InstallDir, "version.dll");
                if (!File.Exists(dllPath))
                {
                    var alreadyCleanInspect = await InspectTargetsAsync(null, ct).ConfigureAwait(false);
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = true,
                        Verified = true,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = $"FPS Boost is not currently active on {spec.DisplayName}.",
                        UpdatedInspect = alreadyCleanInspect
                    };
                }

                if (targetStatus.IsRunning && _overrideInstances == null)
                {
                    progress?.Invoke(38, $"Closing active {spec.DisplayName} processes before removal...");
                    StopTargetInstallPlayerProcesses(targetStatus.InstallDir);
                }

                progress?.Invoke(65, $"Removing FPS Boost optimization from {spec.DisplayName}...");
                File.Delete(dllPath);

                progress?.Invoke(90, $"Verifying removal for {spec.DisplayName}...");
                bool stillExists = File.Exists(dllPath);
                if (stillExists)
                {
                    string remErr = $"Removal could not be verified for {spec.DisplayName}. Close {spec.DisplayName} completely and retry.";
                    _backup.RecordFpsBoostTransaction(new EmulatorBackupService.FpsBoostTransactionRecord
                    {
                        Target = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        DeployedDllPath = dllPath,
                        Success = false,
                        Message = remErr
                    });
                    return new FreeFireFpsBoostApplyResponse
                    {
                        Success = false,
                        Verified = false,
                        Target = resolvedTarget,
                        EmulatorName = spec.DisplayName,
                        InstallDir = targetStatus.InstallDir,
                        Message = remErr
                    };
                }

                string okMsg = $"FPS Boost removed and verified for {spec.DisplayName}.";
                _backup.RecordFpsBoostTransaction(new EmulatorBackupService.FpsBoostTransactionRecord
                {
                    Target = spec.DisplayName,
                    InstallDir = targetStatus.InstallDir,
                    DeployedDllPath = dllPath,
                    Success = true,
                    Message = okMsg
                });

                var refreshed = await InspectTargetsAsync(null, ct).ConfigureAwait(false);
                progress?.Invoke(100, okMsg);

                return new FreeFireFpsBoostApplyResponse
                {
                    Success = true,
                    Verified = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    InstallDir = targetStatus.InstallDir,
                    Message = okMsg,
                    UpdatedInspect = refreshed
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    RequiresAdminPrivileges = true,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = $"Administrator permission required to remove FPS Boost from {spec.DisplayName}."
                };
            }
            catch (IOException)
            {
                return new FreeFireFpsBoostApplyResponse
                {
                    Success = false,
                    Target = resolvedTarget,
                    EmulatorName = spec.DisplayName,
                    Message = $"Close {spec.DisplayName} completely before removing FPS Boost."
                };
            }
            finally
            {
                _applyGate.Release();
            }
        }

        private async Task<FpsBoostTargetStatusDto> BuildTargetStatusAsync(
            FpsBoostEmulatorTarget target,
            List<EmulatorInstanceDto> allInstances,
            CancellationToken ct)
        {
            var spec = Adapters[target];
            var matching = allInstances
                .Where(i => i.EmulatorKind.Equals(spec.Kind, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var withDir = matching.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.InstallDir) && Directory.Exists(i.InstallDir));
            var primary = withDir ?? matching.FirstOrDefault();

            string installDir = withDir?.InstallDir ?? string.Empty;
            string userDataDir = primary?.UserDataDir ?? string.Empty;
            string configPath = !string.IsNullOrWhiteSpace(userDataDir) && File.Exists(Path.Combine(userDataDir, "bluestacks.conf"))
                ? Path.Combine(userDataDir, "bluestacks.conf")
                : string.Empty;

            bool isInstalled = !string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir);
            string adbPath = primary?.AdbExecutablePath ?? string.Empty;
            if (isInstalled && (string.IsNullOrWhiteSpace(adbPath) || !File.Exists(adbPath)))
            {
                foreach (var name in new[] { "HD-Adb.exe", "adb.exe" })
                {
                    string cand = Path.Combine(installDir, name);
                    if (File.Exists(cand))
                    {
                        adbPath = cand;
                        break;
                    }
                }
            }
            if (isInstalled && string.IsNullOrWhiteSpace(adbPath))
            {
                adbPath = _discovery.ResolveAdbBinary(matching)?.ExecutablePath ?? string.Empty;
            }

            string endpoint = primary?.AdbEndpoint ?? string.Empty;
            bool isRunning = matching.Any(i => i.IsRunning);
            bool adbConnected = false;

            if (isInstalled && !string.IsNullOrWhiteSpace(adbPath) && (isRunning || AdbConnectionManager.IsAdbServerPortListening()))
            {
                try
                {
                    var devResp = await _conn.ListDevicesAsync(adbPath, ct).ConfigureAwait(false);
                    adbConnected = devResp.Devices.Any(d =>
                        d.IsOnline &&
                        (!string.IsNullOrWhiteSpace(endpoint)
                            ? AdbConnectionManager.EndpointMatchesSerial(d.Serial, endpoint)
                            : AdbConnectionManager.IsEmulatorTransportSerial(d.Serial)));
                }
                catch { }
            }

            string dllPath = isInstalled ? Path.Combine(installDir, "version.dll") : string.Empty;
            bool dllExists = !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);
            string dllSha = string.Empty;
            if (dllExists)
            {
                var (ok, _, sha, _) = VerifyDeployedPeDll(dllPath);
                if (ok) dllSha = sha;
            }

            string availMsg = !isInstalled
                ? $"{spec.DisplayName} is not detected on this PC."
                : dllExists
                    ? $"{spec.DisplayName} detected and ready. FPS Boost optimization already active."
                    : $"{spec.DisplayName} detected and ready for FPS Boost.";

            return new FpsBoostTargetStatusDto
            {
                Target = target,
                DisplayName = spec.DisplayName,
                IsInstalled = isInstalled,
                IsRunning = isRunning,
                InstallDir = installDir,
                UserDataDir = userDataDir,
                ConfigPath = configPath,
                AdbExecutablePath = adbPath,
                AdbEndpoint = endpoint,
                AdbEnabledInConfig = primary?.AdbEnabledInConfig ?? false,
                AdbConnected = adbConnected,
                ResolutionSource = isInstalled ? (withDir != null ? "Emulator Discovery" : "Registry/Path") : "Not Found",
                VersionDllDeployed = dllExists,
                VersionDllPath = dllPath,
                VersionDllSha256 = dllSha,
                AvailabilityMessage = availMsg
            };
        }

        internal static FpsBoostEmulatorTarget ResolveRequestedTarget(FreeFireFpsBoostApplyRequest? request)
        {
            if (request == null) return FpsBoostEmulatorTarget.MsiAppPlayer5;
            string name = (request.TargetName ?? string.Empty).Trim();
            if (name.Contains("bluestacks", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("BlueStacks5", StringComparison.OrdinalIgnoreCase))
            {
                return FpsBoostEmulatorTarget.BlueStacks5;
            }
            if (name.Contains("msi", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("MsiAppPlayer5", StringComparison.OrdinalIgnoreCase))
            {
                return FpsBoostEmulatorTarget.MsiAppPlayer5;
            }
            return Enum.IsDefined(typeof(FpsBoostEmulatorTarget), request.Target)
                ? request.Target
                : FpsBoostEmulatorTarget.MsiAppPlayer5;
        }

        internal (string? Content, string Source, string Error) ResolveAuthoritativeBatScript()
        {
            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(_scriptSearchRoot)) roots.Add(_scriptSearchRoot);
            roots.Add(AppContext.BaseDirectory);

            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var rel in new[] { Path.Combine("data", "deploy-version-x3.bat"), "deploy-version-x3.bat" })
                {
                    string cand = Path.Combine(root, rel);
                    if (File.Exists(cand))
                    {
                        string text = File.ReadAllText(cand);
                        if (ValidateBatTemplate(text))
                            return (text, cand, string.Empty);
                    }
                }
            }

            try
            {
                Assembly asm = typeof(FreeFireFpsBoostService).Assembly;
                using Stream? stream = asm.GetManifestResourceStream(EmbeddedScriptResourceName);
                if (stream != null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    string text = reader.ReadToEnd();
                    if (ValidateBatTemplate(text))
                        return (text, $"Embedded:{EmbeddedScriptResourceName}", string.Empty);
                }
            }
            catch (Exception ex)
            {
                return (null, string.Empty, $"Failed to read embedded deploy-version-x3.bat: {ex.Message}");
            }

            return (null, string.Empty, "deploy-version-x3.bat resource was not found on disk or embedded assembly.");
        }

        internal static bool ValidateBatTemplate(string? content) =>
            !string.IsNullOrWhiteSpace(content) &&
            content.Contains("set \"DEST=", StringComparison.OrdinalIgnoreCase) &&
            content.Contains("certutil -f -decode", StringComparison.OrdinalIgnoreCase) &&
            content.Contains("%DEST%\\version.dll", StringComparison.OrdinalIgnoreCase);

        internal static string PrepareTargetBatContent(string rawBatContent, string targetInstallDir)
        {
            string cleanDir = Path.GetFullPath(targetInstallDir).TrimEnd('\\', '/');
            string updated = rawBatContent.Replace(
                OriginalDestDeclaration,
                $"set \"DEST={cleanDir}\"",
                StringComparison.OrdinalIgnoreCase);

            // Preserve original script if DEST differed slightly in casing/whitespace
            if (updated == rawBatContent)
            {
                updated = Regex.Replace(
                    rawBatContent,
                    @"^set\s+""DEST=[^""]+""\s*$",
                    $"set \"DEST={cleanDir}\"",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
            }

            // Strip interactive pause statements so headless cmd execution never hangs
            updated = Regex.Replace(
                updated,
                @"^\s*pause\s*(?:<nul|>nul)?\s*$",
                string.Empty,
                RegexOptions.Multiline | RegexOptions.IgnoreCase);

            return updated;
        }

        internal static bool IsSafeEmulatorInstallDir(string? dir, string? expectedFolderHint = null)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            string trimmed = dir.Trim().TrimEnd('\\', '/');
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal)) return false;

            string full;
            try
            {
                full = Path.GetFullPath(trimmed).TrimEnd('\\', '/');
            }
            catch
            {
                return false;
            }

            if (!Directory.Exists(full)) return false;
            if (Path.GetPathRoot(full)?.TrimEnd('\\', '/').Equals(full, StringComparison.OrdinalIgnoreCase) == true)
                return false;

            var forbiddenRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            foreach (var r in forbiddenRoots)
            {
                if (!string.IsNullOrWhiteSpace(r) &&
                    full.Equals(r.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\', '/');
            if (!string.IsNullOrWhiteSpace(winDir) &&
                full.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            bool hasPlayerOrAdb = File.Exists(Path.Combine(full, "HD-Player.exe")) ||
                                  File.Exists(Path.Combine(full, "HD-Adb.exe")) ||
                                  File.Exists(Path.Combine(full, "adb.exe"));
            if (hasPlayerOrAdb) return true;

            if (!string.IsNullOrWhiteSpace(expectedFolderHint) &&
                full.Contains(expectedFolderHint, StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        internal static (bool Valid, long SizeBytes, string Sha256Hex, string Error) VerifyDeployedPeDll(string dllPath)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                return (false, 0, string.Empty, "version.dll not found on disk.");

            var info = new FileInfo(dllPath);
            if (info.Length < 1024)
                return (false, info.Length, string.Empty, $"version.dll size unexpectedly small ({info.Length} bytes).");

            using var fs = File.OpenRead(dllPath);
            Span<byte> header = stackalloc byte[2];
            int read = fs.Read(header);
            if (read < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                return (false, info.Length, string.Empty, "Deployed file is missing MZ PE header.");

            fs.Position = 0;
            byte[] hash = SHA256.HashData(fs);
            string hex = Convert.ToHexString(hash).ToLowerInvariant();
            return (true, info.Length, hex, string.Empty);
        }

        private static void StopTargetInstallPlayerProcesses(string installDir)
        {
            string normDir = Path.GetFullPath(installDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (var name in new[] { "HD-Player", "BlueStacks" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            string exe = p.MainModule?.FileName ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(exe) &&
                                Path.GetFullPath(exe).StartsWith(normDir, StringComparison.OrdinalIgnoreCase))
                            {
                                p.Kill(entireProcessTree: true);
                                p.WaitForExit(4000);
                            }
                        }
                        catch { }
                        finally
                        {
                            p.Dispose();
                        }
                    }
                }
                catch { }
            }
        }
    }
}
