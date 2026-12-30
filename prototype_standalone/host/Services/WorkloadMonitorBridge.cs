using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace ErrorOptimizerPrototypeHost.Services;

/// <summary>
/// Real Windows workload discovery, safe launcher, process monitor, affinity/priority enforcer,
/// and rollback controller backing <c>workload:*</c> WebView2 commands.
/// </summary>
public sealed class WorkloadMonitorBridge : IDisposable
{
    private const int SW_RESTORE = 9;

    private static readonly HashSet<string> CriticalExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "dwm.exe", "csrss.exe", "svchost.exe", "winlogon.exe", "lsass.exe",
        "services.exe", "smss.exe", "wininit.exe", "system", "registry", "audiodg.exe", "fontdrvhost.exe"
    };

    private sealed record SavedProcessState(
        int Pid,
        ProcessPriorityClass? OriginalPriority,
        IntPtr? OriginalAffinity);

    public sealed record WorkloadApplyResult(
        bool Ok,
        string Status,
        bool Verified,
        List<string> Applied,
        List<string> Failed,
        string? Error);

    private readonly Window _ownerWindow;
    private readonly Action<string> _postJson;
    private readonly WorkloadOptimizationEngine _engine = WorkloadOptimizationEngine.Instance;

    private readonly ConcurrentDictionary<int, (string Exe, string Path, string Origin)> _runningTracked = new();
    private readonly ConcurrentDictionary<int, string> _eoLaunchedPids = new();
    private readonly ConcurrentDictionary<int, SavedProcessState> _savedStates = new();
    private readonly object _monitorLock = new();

    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private int _lastFgPid;
    private int _pickerInFlight;
    private bool _disposed;

    public sealed record ExecutablePickResult(
        bool Success,
        bool Cancelled,
        string? Path,
        string? Exe,
        string? DisplayName,
        string? Category,
        string? Version,
        string? Error);

    public WorkloadMonitorBridge(Window ownerWindow, Action<string> postJson)
    {
        _ownerWindow = ownerWindow;
        _postJson = postJson;
    }

    private sealed record WorkloadEligibilityVerdict(
        bool Installed,
        bool ExecutablePathKnown,
        bool IdentityVerified,
        bool IsWindowsProtected,
        bool IsSafetyBlocked,
        bool IsTerminationProtected,
        bool IsEligible,
        string PolicyRule,
        string? BlockedReason,
        string ClassificationReason);

    private static WorkloadEligibilityVerdict EvaluateWorkloadTarget(string exe, string? fullPath, string categoryLabel)
    {
        bool hasPath = !string.IsNullOrWhiteSpace(fullPath);
        bool exists = hasPath && File.Exists(fullPath);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        bool inWindowsDir = hasPath && !string.IsNullOrWhiteSpace(winDir) &&
                            fullPath!.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        bool isCrit = CriticalExes.Contains(exe) || inWindowsDir;
        var identityDto = new ProcessIdentityDto
        {
            ProcessName = Path.GetFileNameWithoutExtension(exe),
            ExecutablePath = fullPath ?? string.Empty
        };

        if (isCrit)
        {
            return new WorkloadEligibilityVerdict(
                exists, hasPath, exists, true, true, true, false,
                "CriticalWindowsProcess",
                $"Protected Windows OS component: '{exe}' cannot be modified as a user workload.",
                $"Windows OS protected process ({exe}).");
        }

        if (ProtectedProcessPolicy.IsSelfOrOptimizerHost(identityDto, out string selfReason))
        {
            return new WorkloadEligibilityVerdict(
                exists, hasPath, exists, false, true, true, false,
                "SelfProtectionPolicy",
                $"Blocked by safety policy: {selfReason}",
                selfReason);
        }

        var pol = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(exe, fullPath);
        if (pol.IsProtected)
        {
            // Non-workload background infrastructure (VPN, remote access, OEM daemons, peripheral drivers) stays blocked.
            if (pol.Category is ProtectedAppCategory.VpnNetwork
                or ProtectedAppCategory.RemoteAccess
                or ProtectedAppCategory.LaptopOem
                or ProtectedAppCategory.PeripheralHardware)
            {
                string blockMsg = $"Blocked by {pol.CategoryLabel} safety policy ({pol.VendorDisplayName}): {pol.Reason}";
                return new WorkloadEligibilityVerdict(
                    exists, hasPath, exists, false, true, true, false,
                    $"ProtectedApplicationPolicy.{pol.VendorId}",
                    blockMsg,
                    blockMsg);
            }

            // Creative, Gaming, and Streaming suites are SafetyKernel-protected from process termination
            // AND remain eligible for positive active-workload optimization (priority/affinity boost).
            return new WorkloadEligibilityVerdict(
                exists, hasPath, exists, false, false, true, exists,
                $"SafetyKernel.KillProtected/{pol.VendorId}",
                null,
                $"Verified executable ({categoryLabel}); kill-protected by SafetyKernel ({pol.VendorDisplayName}) and eligible for active workload boost.");
        }

        return new WorkloadEligibilityVerdict(
            exists, hasPath, exists, false, false, false, exists,
            "WorkloadCatalog.Verified",
            null,
            $"Verified executable on disk; eligible for {categoryLabel} workload optimization.");
    }

    public Task<List<object>> DiscoverInstalledAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            _engine.BuildInstalledInventory();
            var list = new List<object>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var runningProcesses = new List<(string Exe, string NormPath)>();
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id > 4)
                    {
                        string procExe = EnsureExeSuffix(proc.ProcessName);
                        string procPath = WorkloadOptimizationEngine.GetProcessExecutablePath(proc);
                        string normProcPath = WorkloadOptimizationEngine.NormalizeProcessPath(procPath);
                        runningProcesses.Add((procExe, normProcPath));
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }

            foreach (var item in _engine.InstalledInventory)
            {
                string fullPath = item.InstallationPath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
                    continue;
                string normItemPath = WorkloadOptimizationEngine.NormalizeProcessPath(fullPath);
                if (!seenPaths.Add(normItemPath))
                    continue;

                string exe = EnsureExeSuffix(Path.GetFileName(fullPath));
                string source = item.IsCustomPath
                    ? "CUSTOM"
                    : (item.DetectionSource?.Contains("Registry", StringComparison.OrdinalIgnoreCase) == true
                        ? "REGISTRY"
                        : "KNOWN_PATH");
                string catLabel = MapCategory(item.Type);
                var verdict = EvaluateWorkloadTarget(exe, fullPath, catLabel);
                string itemDir = Path.GetDirectoryName(normItemPath) ?? string.Empty;

                bool isRunning = runningProcesses.Any(rp =>
                    (!string.IsNullOrEmpty(rp.NormPath) &&
                     (rp.NormPath.Equals(normItemPath, StringComparison.OrdinalIgnoreCase) ||
                      (!string.IsNullOrEmpty(itemDir) &&
                       WorkloadOptimizationEngine.IsSubpathOf(rp.NormPath, itemDir) &&
                       rp.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)))) ||
                    (string.IsNullOrEmpty(rp.NormPath) && rp.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)));

                bool isTracked = _runningTracked.Values.Any(v =>
                {
                    string trackedNorm = WorkloadOptimizationEngine.NormalizeProcessPath(v.Path);
                    if (!string.IsNullOrEmpty(trackedNorm))
                    {
                        return trackedNorm.Equals(normItemPath, StringComparison.OrdinalIgnoreCase) ||
                               (!string.IsNullOrEmpty(itemDir) &&
                                WorkloadOptimizationEngine.IsSubpathOf(trackedNorm, itemDir) &&
                                v.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase));
                    }
                    return v.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase);
                });

                string itemId = !string.IsNullOrWhiteSpace(item.CanonicalAppId) ? item.CanonicalAppId : item.Id;

                list.Add(new
                {
                    id = itemId,
                    name = item.DisplayName,
                    exe,
                    path = fullPath,
                    category = catLabel,
                    source,
                    installed = verdict.Installed,
                    executablePathKnown = verdict.ExecutablePathKnown,
                    identityVerified = verdict.IdentityVerified,
                    isRunning,
                    isActiveWorkload = isTracked,
                    isBackgroundProcess = isRunning && !isTracked,
                    isEligible = verdict.IsEligible,
                    isWindowsProtected = verdict.IsWindowsProtected,
                    isSafetyBlocked = verdict.IsSafetyBlocked,
                    isTerminationProtected = verdict.IsTerminationProtected,
                    policyRule = verdict.PolicyRule,
                    classificationReason = verdict.ClassificationReason,
                    blocked = verdict.IsSafetyBlocked,
                    blockedReason = verdict.BlockedReason
                });
            }

            // Augment with running workload sessions (games/creative/video AI/emulators) discovered live.
            _engine.DetectAndProcessWorkload();
            foreach (var session in _engine.ActiveSessions)
            {
                string fullPath = session.ExecutablePath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
                    continue;
                string normSessionPath = WorkloadOptimizationEngine.NormalizeProcessPath(fullPath);
                if (!seenPaths.Add(normSessionPath))
                    continue;

                string exe = EnsureExeSuffix(Path.GetFileName(fullPath));
                if (CriticalExes.Contains(exe))
                    continue;

                string catLabel = MapCategory(session.Type);
                var verdict = EvaluateWorkloadTarget(exe, fullPath, catLabel);

                list.Add(new
                {
                    id = !string.IsNullOrWhiteSpace(session.ApplicationId) ? session.ApplicationId : $"session:{normSessionPath}",
                    name = string.IsNullOrWhiteSpace(session.DisplayName) ? exe : session.DisplayName,
                    exe,
                    path = fullPath,
                    category = catLabel,
                    source = "RUNNING_PROCESS",
                    installed = verdict.Installed,
                    executablePathKnown = verdict.ExecutablePathKnown,
                    identityVerified = verdict.IdentityVerified,
                    isRunning = true,
                    isActiveWorkload = true,
                    isBackgroundProcess = false,
                    isEligible = verdict.IsEligible,
                    isWindowsProtected = verdict.IsWindowsProtected,
                    isSafetyBlocked = verdict.IsSafetyBlocked,
                    isTerminationProtected = verdict.IsTerminationProtected,
                    policyRule = verdict.PolicyRule,
                    classificationReason = verdict.ClassificationReason,
                    blocked = verdict.IsSafetyBlocked,
                    blockedReason = verdict.BlockedReason
                });
            }

            return list;
        }, ct);
    }

    public async Task<ExecutablePickResult> PickExecutableDetailsAsync()
    {
        if (_disposed)
        {
            return new ExecutablePickResult(false, false, null, null, null, null, null,
                "Desktop host bridge is shutting down.");
        }

        if (Interlocked.CompareExchange(ref _pickerInFlight, 1, 0) != 0)
        {
            return new ExecutablePickResult(false, false, null, null, null, null, null,
                "Executable picker dialog is already open.");
        }

        try
        {
            var dispatcher = _ownerWindow?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return new ExecutablePickResult(false, false, null, null, null, null, null,
                    "Application UI window is unavailable.");
            }

            string? pickedPath = await dispatcher.InvokeAsync(() =>
            {
                if (_disposed || dispatcher.HasShutdownStarted)
                    return null;

                if (_ownerWindow!.WindowState == WindowState.Minimized)
                    _ownerWindow.WindowState = WindowState.Normal;

                if (_ownerWindow.IsLoaded && _ownerWindow.IsVisible)
                    _ownerWindow.Activate();

                var dlg = new OpenFileDialog
                {
                    Title = "Select Game, Creative Tool, or Emulator Executable",
                    Filter = "Executable files (*.exe)|*.exe",
                    FilterIndex = 1,
                    DefaultExt = ".exe",
                    CheckFileExists = true,
                    CheckPathExists = true,
                    DereferenceLinks = true,
                    ValidateNames = true,
                    RestoreDirectory = true,
                    Multiselect = false
                };

                IntPtr hwnd = new WindowInteropHelper(_ownerWindow).Handle;
                bool? ok = hwnd != IntPtr.Zero ? dlg.ShowDialog(_ownerWindow) : dlg.ShowDialog();
                return ok == true ? dlg.FileName : null;
            }, DispatcherPriority.Normal).Task.ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(pickedPath))
            {
                return new ExecutablePickResult(true, true, null, null, null, null, null, null);
            }

            var inspection = WorkloadOptimizationEngine.InspectCustomExecutable(pickedPath);
            if (!inspection.IsValid || string.IsNullOrWhiteSpace(inspection.NormalizedPath))
            {
                return new ExecutablePickResult(false, false, null, null, null, null, null,
                    inspection.Error ?? "Selected executable is invalid.");
            }

            return new ExecutablePickResult(
                true,
                false,
                inspection.NormalizedPath,
                inspection.ExecutableFileName,
                inspection.DisplayName,
                inspection.CategoryLabel,
                inspection.Version,
                null);
        }
        catch (Exception ex)
        {
            return new ExecutablePickResult(false, false, null, null, null, null, null,
                $"Unable to open executable picker: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pickerInFlight, 0);
        }
    }

    public async Task<string?> PickExecutableAsync()
    {
        var res = await PickExecutableDetailsAsync().ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException(res.Error ?? "Executable selection failed.");
        return res.Cancelled ? null : res.Path;
    }

    public Task<(bool Ok, object? App, string? Error)> RegisterCustomAppAsync(
        string? id,
        string name,
        string path,
        string category,
        bool isUpdate)
    {
        return Task.Run<(bool, object?, string?)>(() =>
        {
            var (ok, item, profile, error) = _engine.RegisterCustomApplication(id, name, path, category, isUpdate);
            if (!ok || item == null)
                return (false, null, error ?? "Unable to register custom application.");

            string fullPath = item.InstallationPath ?? string.Empty;
            string normFullPath = WorkloadOptimizationEngine.NormalizeProcessPath(fullPath);
            string exe = EnsureExeSuffix(Path.GetFileName(fullPath));
            string catLabel = WorkloadOptimizationEngine.MapWorkloadTypeLabel(item.Type);
            var verdict = EvaluateWorkloadTarget(exe, fullPath, catLabel);

            bool isTrackedNow = _runningTracked.Values.Any(v =>
            {
                string trackedNorm = WorkloadOptimizationEngine.NormalizeProcessPath(v.Path);
                if (!string.IsNullOrEmpty(trackedNorm) && !string.IsNullOrEmpty(normFullPath))
                    return trackedNorm.Equals(normFullPath, StringComparison.OrdinalIgnoreCase);
                return v.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase);
            });

            object dto = new
            {
                id = profile?.Id ?? item.Id,
                name = item.DisplayName,
                exe,
                path = fullPath,
                category = catLabel,
                source = "CUSTOM",
                installed = verdict.Installed,
                executablePathKnown = verdict.ExecutablePathKnown,
                identityVerified = verdict.IdentityVerified,
                isRunning = item.IsRunning || isTrackedNow,
                isActiveWorkload = isTrackedNow,
                isBackgroundProcess = false,
                isEligible = verdict.IsEligible,
                isWindowsProtected = verdict.IsWindowsProtected,
                isSafetyBlocked = verdict.IsSafetyBlocked,
                isTerminationProtected = verdict.IsTerminationProtected,
                policyRule = verdict.PolicyRule,
                classificationReason = verdict.ClassificationReason,
                blocked = verdict.IsSafetyBlocked,
                blockedReason = verdict.BlockedReason
            };
            return (true, dto, null);
        });
    }

    public Task<(bool Ok, string? Error)> RemoveCustomAppAsync(string? id, string? path, string? name)
    {
        return Task.Run(() => _engine.RemoveCustomApplication(id, path, name));
    }

    public Task<(bool Ok, int Pid, string? Error)> LaunchAsync(string? path)
    {
        return Task.Run<(bool, int, string?)>(() =>
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return (false, 0, $"Executable path not found: '{path}'");

            string exe = Path.GetFileName(path);
            var verdict = EvaluateWorkloadTarget(exe, path, "WORKLOAD");
            if (verdict.IsSafetyBlocked)
                return (false, 0, verdict.BlockedReason ?? $"Blocked by safety policy: '{exe}' cannot be launched as a managed workload.");

            try
            {
                var psi = new ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, 0, "Operating system did not create a process handle.");

                int pid = proc.Id;
                _eoLaunchedPids[pid] = path;
                EmitProcessEvent(new
                {
                    type = "process-start",
                    pid,
                    exe = exe.ToLowerInvariant(),
                    path,
                    origin = "EO_LAUNCH",
                    at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return (true, pid, null);
            }
            catch (Exception ex)
            {
                return (false, 0, ex.Message);
            }
        });
    }

    public Task<WorkloadApplyResult> ApplyPlanAsync(int pid, JsonElement planEl)
    {
        return Task.Run(() =>
        {
            var applied = new List<string>();
            var failed = new List<string>();
            if (pid <= 4 || pid == Environment.ProcessId)
                return new WorkloadApplyResult(false, "Failed", false, applied, failed, "Cannot modify system or self process.");

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return new WorkloadApplyResult(false, "Failed", false, applied, failed, $"Process PID {pid} exited before optimization.");

                string exe = EnsureExeSuffix(proc.ProcessName);
                string path = WorkloadOptimizationEngine.GetProcessExecutablePath(proc);

                var verdict = EvaluateWorkloadTarget(exe, string.IsNullOrWhiteSpace(path) ? null : path, "WORKLOAD");
                if (verdict.IsSafetyBlocked)
                    return new WorkloadApplyResult(false, "Failed", false, applied, failed, verdict.BlockedReason ?? $"Process '{exe}' is protected by safety policy.");

                ProcessPriorityClass? origPrio = null;
                IntPtr? origAff = null;
                try { origPrio = proc.PriorityClass; } catch { }
                try { origAff = proc.ProcessorAffinity; } catch { }
                _savedStates.TryAdd(pid, new SavedProcessState(pid, origPrio, origAff));

                string? lastError = null;
                if (planEl.ValueKind == JsonValueKind.Object)
                {
                    if (planEl.TryGetProperty("priority", out var prioEl) && prioEl.ValueKind == JsonValueKind.String)
                    {
                        ProcessPriorityClass targetPrio = (prioEl.GetString() ?? "NORMAL").ToUpperInvariant() switch
                        {
                            "HIGH" => ProcessPriorityClass.High,
                            "ABOVE_NORMAL" => ProcessPriorityClass.AboveNormal,
                            _ => ProcessPriorityClass.Normal
                        };

                        try
                        {
                            if (proc.PriorityClass != targetPrio)
                                proc.PriorityClass = targetPrio;
                            proc.Refresh();
                            if (proc.PriorityClass == targetPrio)
                            {
                                applied.Add($"CPU Priority ({targetPrio})");
                            }
                            else
                            {
                                failed.Add($"CPU Priority ({targetPrio} clamped to {proc.PriorityClass})");
                                lastError ??= $"Windows clamped CPU priority to {proc.PriorityClass}.";
                            }
                        }
                        catch (Win32Exception ex)
                        {
                            failed.Add($"CPU Priority ({ex.Message})");
                            lastError ??= ex.Message;
                        }
                    }

                    if (planEl.TryGetProperty("affinity", out var affEl) && affEl.ValueKind == JsonValueKind.Array)
                    {
                        long mask = 0;
                        int maxBits = Math.Min(63, Environment.ProcessorCount);
                        foreach (var bit in affEl.EnumerateArray())
                        {
                            if (bit.TryGetInt32(out int coreIdx) && coreIdx >= 0 && coreIdx < maxBits)
                                mask |= 1L << coreIdx;
                        }

                        if (mask != 0)
                        {
                            try
                            {
                                proc.ProcessorAffinity = new IntPtr(mask);
                                proc.Refresh();
                                long readbackMask = proc.ProcessorAffinity.ToInt64();
                                if ((readbackMask & mask) == mask)
                                {
                                    applied.Add($"Exclusive Core Affinity (0x{mask:X})");
                                }
                                else if ((readbackMask & mask) != 0)
                                {
                                    applied.Add($"Core Affinity (0x{readbackMask:X})");
                                    failed.Add("Exclusive Core Affinity (Partially constrained by OS)");
                                }
                                else
                                {
                                    failed.Add("Exclusive Core Affinity (Verification mismatch)");
                                    lastError ??= "Windows did not retain the requested processor affinity mask.";
                                }
                            }
                            catch (Win32Exception ex)
                            {
                                failed.Add($"Exclusive Core Affinity ({ex.Message})");
                                lastError ??= ex.Message;
                            }
                        }
                    }
                }

                bool ok = applied.Count > 0;
                string status = ok ? (failed.Count > 0 ? "Partial" : "Applied") : "Failed";
                string? err = ok
                    ? (failed.Count > 0 ? lastError : null)
                    : (lastError ?? "No supported workload adjustments were applied.");
                return new WorkloadApplyResult(ok, status, ok, applied, failed, err);
            }
            catch (ArgumentException)
            {
                return new WorkloadApplyResult(false, "Failed", false, applied, failed, $"Process PID {pid} exited before optimization.");
            }
            catch (Win32Exception ex)
            {
                return new WorkloadApplyResult(false, "Failed", false, applied, failed, ex.Message);
            }
            catch (Exception ex)
            {
                return new WorkloadApplyResult(false, "Failed", false, applied, failed, ex.Message);
            }
        });
    }

    public Task<(bool Ok, string? Error)> FocusProcessAsync(int pid)
    {
        return Task.Run<(bool, string?)>(() =>
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                IntPtr hwnd = proc.MainWindowHandle;
                if (hwnd == IntPtr.Zero)
                    return (false, "Target process currently has no focusable window handle.");

                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SW_RESTORE);
                bool ok = SetForegroundWindow(hwnd);
                return ok ? (true, null) : (false, "Windows foreground lock prevented focus transfer.");
            }
            catch (ArgumentException)
            {
                return (false, $"Process PID {pid} is no longer running.");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        });
    }

    public Task<(bool Ok, string? Error)> RevertProcessAsync(int pid)
    {
        return Task.Run<(bool, string?)>(() =>
        {
            if (!_savedStates.TryRemove(pid, out var saved))
                return (true, null);

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    if (saved.OriginalPriority.HasValue)
                    {
                        try { proc.PriorityClass = saved.OriginalPriority.Value; } catch { }
                    }
                    if (saved.OriginalAffinity.HasValue && saved.OriginalAffinity.Value != IntPtr.Zero)
                    {
                        try { proc.ProcessorAffinity = saved.OriginalAffinity.Value; } catch { }
                    }
                }
                return (true, null);
            }
            catch (ArgumentException)
            {
                return (true, null); // Exited already
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        });
    }

    public void StartMonitor()
    {
        if (_disposed) return;

        lock (_monitorLock)
        {
            if (_monitorTask != null && !_monitorTask.IsCompleted)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var kvp in _runningTracked)
                {
                    EmitProcessEvent(new
                    {
                        type = "process-start",
                        pid = kvp.Key,
                        exe = kvp.Value.Exe,
                        path = kvp.Value.Path,
                        origin = kvp.Value.Origin,
                        at = now
                    });
                }
                if (_lastFgPid > 0)
                    EmitProcessEvent(new { type = "foreground-change", pid = _lastFgPid, at = now });
                return;
            }

            _monitorCts?.Dispose();
            _monitorCts = new CancellationTokenSource();
            CancellationToken ct = _monitorCts.Token;
            _monitorTask = Task.Run(() => MonitorLoopAsync(ct), ct);
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                PollProcessesOnce(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }

            try
            {
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PollProcessesOnce(CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int fgPid = (int)GetForegroundProcessId();
        var livePids = new HashSet<int>();

        foreach (var p in Process.GetProcesses())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (p.Id <= 4) continue;
                livePids.Add(p.Id);

                if (_runningTracked.TryGetValue(p.Id, out var existingTracked))
                {
                    if (!string.IsNullOrEmpty(existingTracked.Path))
                        continue;

                    string latePath = WorkloadOptimizationEngine.GetProcessExecutablePath(p);
                    if (!string.IsNullOrEmpty(latePath))
                    {
                        _runningTracked[p.Id] = (existingTracked.Exe, latePath, existingTracked.Origin);
                        EmitProcessEvent(new
                        {
                            type = "process-start",
                            pid = p.Id,
                            exe = existingTracked.Exe,
                            path = latePath,
                            origin = existingTracked.Origin,
                            at = now
                        });
                    }
                    continue;
                }

                string exe = EnsureExeSuffix(p.ProcessName).ToLowerInvariant();
                if (CriticalExes.Contains(exe))
                    continue;

                string path = WorkloadOptimizationEngine.GetProcessExecutablePath(p);

                string origin = _eoLaunchedPids.ContainsKey(p.Id) ? "EO_LAUNCH" : "EXTERNAL";
                if (_runningTracked.TryAdd(p.Id, (exe, path, origin)))
                {
                    EmitProcessEvent(new
                    {
                        type = "process-start",
                        pid = p.Id,
                        exe,
                        path = string.IsNullOrEmpty(path) ? null : path,
                        origin,
                        at = now
                    });
                }
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }

        foreach (int pid in _runningTracked.Keys.ToList())
        {
            if (!livePids.Contains(pid))
            {
                _runningTracked.TryRemove(pid, out _);
                _eoLaunchedPids.TryRemove(pid, out _);
                _savedStates.TryRemove(pid, out _);
                EmitProcessEvent(new { type = "process-exit", pid, at = now });
            }
        }

        if (fgPid > 0 && fgPid != _lastFgPid)
        {
            _lastFgPid = fgPid;
            EmitProcessEvent(new { type = "foreground-change", pid = fgPid, at = now });
        }
    }

    private void EmitProcessEvent(object evt)
    {
        if (_disposed) return;
        _postJson(JsonSerializer.Serialize(new { @event = evt }));
    }

    private static string EnsureExeSuffix(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : $"{trimmed}.exe";
    }

    private static string MapCategory(WorkloadType type) => type switch
    {
        WorkloadType.Emulator => "EMULATORS",
        WorkloadType.VideoAi => "VIDEO AI",
        WorkloadType.Creative or WorkloadType.Recording => "CREATIVE",
        _ => "GAMES"
    };

    /// <summary>
    /// Cancels in-process workload monitoring and reverts priority/affinity overrides applied to tracked PIDs.
    /// </summary>
    public Task<int> StopAndRevertAllAsync()
    {
        lock (_monitorLock)
        {
            try { _monitorCts?.Cancel(); } catch { }
            try { _monitorCts?.Dispose(); } catch { }
            _monitorCts = null;
            _monitorTask = null;
        }

        int reverted = 0;
        foreach (int pid in _savedStates.Keys.ToList())
        {
            if (_savedStates.TryRemove(pid, out var saved))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (saved.OriginalPriority.HasValue)
                    {
                        try { p.PriorityClass = saved.OriginalPriority.Value; } catch { }
                    }
                    if (saved.OriginalAffinity.HasValue && saved.OriginalAffinity.Value != IntPtr.Zero)
                    {
                        try { p.ProcessorAffinity = saved.OriginalAffinity.Value; } catch { }
                    }
                    reverted++;
                }
                catch { }
            }
        }
        return Task.FromResult(reverted);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndRevertAllAsync().GetAwaiter().GetResult();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static uint GetForegroundProcessId()
    {
        IntPtr handle = GetForegroundWindow();
        if (handle == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(handle, out uint pid);
        return pid;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
