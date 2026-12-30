#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public sealed record LaunchSourceSuppressionRecord(
        string Kind,
        string Location,
        string EntryName,
        string OriginalValue,
        string ExecutablePath);

    public interface IProcessSystemControl
    {
        bool IsProcessAlive(int pid, out DateTime actualStartUtc);
        bool TerminateProcess(int pid, out string nativeStatus);
        bool IsServiceRunning(string serviceName);
        bool StopService(string serviceName, out string nativeStatus);
        string? GetProcessName(int pid) => null;
        bool StartService(string serviceName, out string nativeStatus)
        {
            nativeStatus = "UNSUPPORTED";
            return false;
        }
        IReadOnlyList<LaunchSourceSuppressionRecord> SuppressThirdPartyLaunchSources(string executablePath, out string detail)
        {
            detail = string.Empty;
            return Array.Empty<LaunchSourceSuppressionRecord>();
        }
        bool RestoreLaunchSource(LaunchSourceSuppressionRecord record, out string nativeStatus)
        {
            nativeStatus = "UNSUPPORTED";
            return false;
        }
    }

    public sealed class WindowsProcessSystemControl : IProcessSystemControl
    {
        public static readonly WindowsProcessSystemControl Default = new();

        public bool IsProcessAlive(int pid, out DateTime actualStartUtc)
        {
            actualStartUtc = DateTime.MinValue;
            if (pid <= 4) return false;
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                if (proc.HasExited) return false;
                if (SystemProcessServiceDiscovery.TryGetProcessStartTimeUtc(proc, out var st))
                    actualStartUtc = st;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool TerminateProcess(int pid, out string nativeStatus)
        {
            nativeStatus = "0x0";
            if (pid <= 4)
            {
                nativeStatus = "BLOCKED_SYSTEM_PID";
                return false;
            }

            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    nativeStatus = "ALREADY_EXITED";
                    return true;
                }
                proc.Kill(entireProcessTree: false);
                proc.WaitForExit(1500);
                nativeStatus = proc.HasExited ? "EXITED_VERIFIED" : "TERMINATE_TIMEOUT";
                return proc.HasExited;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                nativeStatus = $"WIN32_0x{ex.NativeErrorCode:X}";
                return false;
            }
            catch (Exception ex)
            {
                nativeStatus = ex.GetType().Name;
                return false;
            }
        }

        public bool IsServiceRunning(string serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName)) return false;
            try
            {
                using var sc = new System.ServiceProcess.ServiceController(serviceName);
                return sc.Status != System.ServiceProcess.ServiceControllerStatus.Stopped;
            }
            catch
            {
                return false;
            }
        }

        public bool StopService(string serviceName, out string nativeStatus)
        {
            nativeStatus = "0x0";
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                nativeStatus = "INVALID_SERVICE";
                return false;
            }

            try
            {
                using var sc = new System.ServiceProcess.ServiceController(serviceName);
                if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Stopped)
                {
                    nativeStatus = "ALREADY_STOPPED";
                    return true;
                }
                if (!sc.CanStop)
                {
                    nativeStatus = "CANNOT_STOP";
                    return false;
                }
                sc.Stop();
                sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                nativeStatus = sc.Status == System.ServiceProcess.ServiceControllerStatus.Stopped ? "STOPPED_VERIFIED" : "STOP_TIMEOUT";
                return sc.Status == System.ServiceProcess.ServiceControllerStatus.Stopped;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                nativeStatus = $"WIN32_0x{ex.NativeErrorCode:X}";
                return false;
            }
            catch (Exception ex)
            {
                nativeStatus = ex.GetType().Name;
                return false;
            }
        }

        public string? GetProcessName(int pid)
        {
            if (pid <= 4) return null;
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                return proc.HasExited ? null : proc.ProcessName;
            }
            catch
            {
                return null;
            }
        }

        public bool StartService(string serviceName, out string nativeStatus)
        {
            nativeStatus = "0x0";
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                nativeStatus = "INVALID_SERVICE";
                return false;
            }
            try
            {
                using var sc = new System.ServiceProcess.ServiceController(serviceName);
                if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running)
                {
                    nativeStatus = "ALREADY_RUNNING";
                    return true;
                }
                sc.Start();
                sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                nativeStatus = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running ? "STARTED_VERIFIED" : "START_TIMEOUT";
                return sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                nativeStatus = $"WIN32_0x{ex.NativeErrorCode:X}";
                return false;
            }
            catch (Exception ex)
            {
                nativeStatus = ex.GetType().Name;
                return false;
            }
        }

        public IReadOnlyList<LaunchSourceSuppressionRecord> SuppressThirdPartyLaunchSources(string executablePath, out string detail)
        {
            detail = string.Empty;
            var suppressed = new List<LaunchSourceSuppressionRecord>();
            if (string.IsNullOrWhiteSpace(executablePath)) return suppressed;

            string normTarget = SystemProcessServiceDiscovery.NormalizeExecutablePath(executablePath);
            if (string.IsNullOrWhiteSpace(normTarget)) return suppressed;

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            if (normTarget.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
            {
                detail = "System path excluded from launch source suppression.";
                return suppressed;
            }

            // Govern user-session HKCU\...\Run entries pointing at the exact third-party respawning executable
            const string runSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
            const string approvedSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(runSubKey, writable: false);
                if (runKey != null)
                {
                    foreach (var valName in runKey.GetValueNames())
                    {
                        string rawCmd = runKey.GetValue(valName)?.ToString() ?? string.Empty;
                        string cmdExe = SystemProcessServiceDiscovery.NormalizeExecutablePath(rawCmd);
                        if (!string.IsNullOrWhiteSpace(cmdExe) &&
                            cmdExe.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            using var approved = Registry.CurrentUser.OpenSubKey(approvedSubKey, writable: true)
                                                 ?? Registry.CurrentUser.CreateSubKey(approvedSubKey);
                            byte[] disabledBytes = { 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                            byte[]? prev = approved?.GetValue(valName) as byte[];
                            approved?.SetValue(valName, disabledBytes, RegistryValueKind.Binary);
                            suppressed.Add(new LaunchSourceSuppressionRecord(
                                "StartupApprovedRun",
                                @"HKCU\" + approvedSubKey,
                                valName,
                                prev != null ? Convert.ToBase64String(prev) : string.Empty,
                                normTarget));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                detail = ex.Message;
            }

            return suppressed;
        }

        public bool RestoreLaunchSource(LaunchSourceSuppressionRecord record, out string nativeStatus)
        {
            nativeStatus = "0x0";
            if (record == null || string.IsNullOrWhiteSpace(record.EntryName))
            {
                nativeStatus = "INVALID_RECORD";
                return false;
            }
            try
            {
                const string approvedSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
                if (record.Kind == "StartupApprovedRun")
                {
                    using var approved = Registry.CurrentUser.OpenSubKey(approvedSubKey, writable: true);
                    if (approved == null)
                    {
                        nativeStatus = "KEY_MISSING";
                        return true;
                    }
                    if (!string.IsNullOrWhiteSpace(record.OriginalValue))
                    {
                        approved.SetValue(record.EntryName, Convert.FromBase64String(record.OriginalValue), RegistryValueKind.Binary);
                    }
                    else
                    {
                        byte[] enabledBytes = { 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                        approved.SetValue(record.EntryName, enabledBytes, RegistryValueKind.Binary);
                    }
                    nativeStatus = "RESTORED_VERIFIED";
                    return true;
                }
                nativeStatus = "UNSUPPORTED_KIND";
                return false;
            }
            catch (Exception ex)
            {
                nativeStatus = ex.GetType().Name;
                return false;
            }
        }
    }

    /// <summary>
    /// Fresh pre-execution preflight validator running immediately prior to every cleanup action.
    /// Re-verifies engine enablement, PID/StartTime anti-reuse identity, live protection/dependency
    /// drift, duplicate cleanup suppression, SafetyKernel R01–R28 invariants, and privilege readiness.
    /// </summary>
    public sealed class CleanupPreflightValidator
    {
        private readonly AIProcessConfigManager _configManager;
        private readonly AdaptiveCleanupPlanner _planner;
        private readonly IProcessSystemControl _systemControl;
        private readonly SafetyKernel _safetyKernel = new();
        private readonly ConcurrentDictionary<string, DateTime> _recentCleanups = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan DuplicateCooldown = TimeSpan.FromSeconds(30);

        public CleanupPreflightValidator(
            AIProcessConfigManager configManager,
            AdaptiveCleanupPlanner planner,
            IProcessSystemControl? systemControl = null)
        {
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _planner = planner ?? throw new ArgumentNullException(nameof(planner));
            _systemControl = systemControl ?? WindowsProcessSystemControl.Default;
        }

        public PreflightValidationDecision ValidateFresh(
            CleanupCandidateRecord candidate,
            AIProcessScanPlan? freshPlan = null,
            bool requireEngineEnabled = true)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.ComponentKey))
            {
                return Deny("unknown", "", "InvalidCandidate", "Candidate identity is missing.");
            }

            if (requireEngineEnabled && !_configManager.IsEffectiveMonitoringEnabled())
            {
                return Deny(candidate.ComponentKey, candidate.Name, "EngineDisabled",
                    "AI Process Killer monitoring is disabled or paused by Master AI Optimization.");
            }

            if (_recentCleanups.TryGetValue(candidate.ComponentKey, out DateTime prevUtc) &&
                DateTime.UtcNow - prevUtc < DuplicateCooldown)
            {
                return Deny(candidate.ComponentKey, candidate.Name, "DuplicateSuppression",
                    $"Duplicate cleanup prevented for '{candidate.Name}' (recently processed within {DuplicateCooldown.TotalSeconds:F0}s cooldown).");
            }

            if (candidate.Kind == ComponentKind.Process)
            {
                if (candidate.ProcessId <= 4)
                    return Deny(candidate.ComponentKey, candidate.Name, "SystemPid", "System PID <= 4 cannot be terminated.");

                if (!_systemControl.IsProcessAlive(candidate.ProcessId, out DateTime liveStartUtc))
                {
                    return Deny(candidate.ComponentKey, candidate.Name, "TargetExited",
                        $"Process '{candidate.Name}' (PID {candidate.ProcessId}) already exited.");
                }

                // PID reuse protection: start timestamps and live process name must match
                if (candidate.StartTimeUtc != DateTime.MinValue &&
                    liveStartUtc != DateTime.MinValue &&
                    Math.Abs((candidate.StartTimeUtc - liveStartUtc).TotalSeconds) > 2.0)
                {
                    return Deny(candidate.ComponentKey, candidate.Name, "PidReuseDrift",
                        $"PID {candidate.ProcessId} was recycled by the OS; aborting termination of stale identity.");
                }

                string? liveName = _systemControl.GetProcessName(candidate.ProcessId);
                if (!string.IsNullOrWhiteSpace(liveName) &&
                    !string.IsNullOrWhiteSpace(candidate.Name) &&
                    !liveName.Equals(candidate.Name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase))
                {
                    return Deny(candidate.ComponentKey, candidate.Name, "PidReuseDrift",
                        $"PID {candidate.ProcessId} now belongs to '{liveName}' rather than '{candidate.Name}'; aborting termination.");
                }

                var dto = new ProcessIdentityDto
                {
                    ProcessId = candidate.ProcessId,
                    ProcessName = candidate.Name,
                    ExecutablePath = candidate.ExecutablePath,
                    Publisher = candidate.Publisher,
                    ServiceAssociation = candidate.ServiceName
                };
                if (_safetyKernel.EvaluateProcessKill(
                        dto,
                        isGamingActive: false,
                        isEditingActive: false,
                        out string ruleCode,
                        out string skReason) == SafetyVerdict.Deny)
                {
                    return Deny(candidate.ComponentKey, candidate.Name, $"SafetyKernel:{ruleCode}", skReason);
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(candidate.ServiceName))
                    return Deny(candidate.ComponentKey, candidate.Name, "InvalidService", "Missing Windows service name.");

                if (!UniversalDeviceEligibilityProbe.Current.IsElevated())
                {
                    return Deny(candidate.ComponentKey, candidate.Name, "ElevationRequired",
                        $"Administrator privileges required to stop service '{candidate.ServiceName}'.");
                }

                if (!_systemControl.IsServiceRunning(candidate.ServiceName))
                {
                    return Deny(candidate.ComponentKey, candidate.Name, "ServiceAlreadyStopped",
                        $"Service '{candidate.ServiceName}' is already stopped.");
                }
            }

            // Revalidate freshly against live dependencies & ownership immediately before execution
            var verifiedPlan = freshPlan ?? _planner.BuildPlan();
            var protHit = verifiedPlan.ProtectedComponents.FirstOrDefault(p =>
                string.Equals(p.ComponentKey, candidate.ComponentKey, StringComparison.OrdinalIgnoreCase));
            if (protHit != null)
            {
                return Deny(candidate.ComponentKey, candidate.Name, "StateDriftNowProtected",
                    $"State changed prior to cleanup ({protHit.Category}): {protHit.Reason}");
            }

            bool stillCandidate = verifiedPlan.CleanupCandidates.Any(c =>
                string.Equals(c.ComponentKey, candidate.ComponentKey, StringComparison.OrdinalIgnoreCase));
            if (!stillCandidate)
            {
                return Deny(candidate.ComponentKey, candidate.Name, "CandidateNoLongerEligible",
                    $"Fresh revalidation dropped '{candidate.Name}' from cleanup candidates.");
            }

            return new PreflightValidationDecision
            {
                ComponentKey = candidate.ComponentKey,
                Name = candidate.Name,
                Allowed = true,
                BlockingGate = string.Empty,
                Reason = $"Preflight verified for '{candidate.Name}'."
            };
        }

        public void RecordCleanupAttempt(string componentKey)
        {
            if (!string.IsNullOrWhiteSpace(componentKey))
                _recentCleanups[componentKey] = DateTime.UtcNow;
        }

        public void ClearCooldownForTests() => _recentCleanups.Clear();

        private static PreflightValidationDecision Deny(string key, string name, string gate, string reason) =>
            new()
            {
                ComponentKey = key,
                Name = name,
                Allowed = false,
                BlockingGate = gate,
                Reason = reason
            };
    }
}
