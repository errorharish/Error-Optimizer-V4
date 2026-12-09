#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed class TrackedLaunchRecord
    {
        public int ProcessId { get; init; }
        public DateTime StartTimeUtc { get; init; }
        public bool HasVerifiedStartTime { get; init; }
        public int ParentProcessId { get; init; }
        public string ParentProcessName { get; init; } = string.Empty;
        public string ProcessName { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string CommandLine { get; init; } = string.Empty;
        public int SessionId { get; init; }
        public ProcessLaunchProvenance Provenance { get; set; } = ProcessLaunchProvenance.Unknown;
        public string ProvenanceReason { get; set; } = string.Empty;
        public DateTime RecordedAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime LastSeenAliveUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed record ProcessMonitorMetrics(
        bool MonitorActive,
        string BackendMode,
        long StartEventsObserved,
        long StopEventsObserved,
        long OnDemandActivationsTriggered,
        int TrackedRecordCount,
        string LastError);

    /// <summary>
    /// Event-driven Windows process creation and exit monitor (WMI kernel process trace when elevated)
    /// plus deterministic multi-signal launch provenance classifier distinguishing USER_INITIATED_LAUNCH
    /// from AUTOMATIC_BACKGROUND_LAUNCH without continuous polling or hardcoded app blocklists.
    /// </summary>
    public sealed class ProcessLifecycleMonitor : IDisposable
    {
        private static readonly Lazy<ProcessLifecycleMonitor> _instance = new(() => new ProcessLifecycleMonitor());
        public static ProcessLifecycleMonitor Instance => _instance.Value;

        private const int MaxTrackedRecords = 2048;

        private static readonly HashSet<string> InteractiveShellLaunchers = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "startmenuexperiencehost", "searchhost", "searchapp",
            "shellexperiencehost", "windowsterminal", "openconsole", "wt",
            "cmd", "powershell", "pwsh", "runonce"
        };

        private static readonly HashSet<string> BackgroundOrchestratorHosts = new(StringComparer.OrdinalIgnoreCase)
        {
            "services", "taskeng", "taskhostw", "sihost", "wmiprvse", "backgroundtaskhost", "runtimebroker"
        };

        private static readonly string[] AutomaticBackgroundCmdFlags =
        {
            "--session-connected-task", "--start-inactive", "--start-minimized", "--minimized",
            "--background", "-background", "/background", "--silent", "/silent", "-silent",
            "--autostart", "-autostart", "/autostart", "--auto-start", "/auto-start",
            "--hidden", "-hidden", "/hidden", "--no-startup-window", "--toast-activated",
            "--prelaunch", "-Embedding"
        };

        private readonly ConcurrentDictionary<int, TrackedLaunchRecord> _trackedByPid = new();
        private readonly object _lifecycleLock = new();
        private ManagementEventWatcher? _startWatcher;
        private ManagementEventWatcher? _stopWatcher;
        private bool _started;
        private bool _disposed;
        private string _backendMode = "Stopped";
        private string _lastError = string.Empty;
        private long _startEventsObserved;
        private long _stopEventsObserved;
        private long _onDemandActivationsTriggered;

        public event Action<TrackedLaunchRecord>? ProcessStarted;
        public event Action<TrackedLaunchRecord>? UserApplicationLaunched;
        public event Action<int, string, TrackedLaunchRecord?>? ProcessStopped;

        public bool IsActive { get { lock (_lifecycleLock) return _started && !_disposed; } }

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_disposed || _started) return;

                try
                {
                    var startQuery = new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
                    _startWatcher = new ManagementEventWatcher(startQuery);
                    _startWatcher.EventArrived += OnWmiProcessStarted;
                    _startWatcher.Start();

                    var stopQuery = new WqlEventQuery("SELECT * FROM Win32_ProcessStopTrace");
                    _stopWatcher = new ManagementEventWatcher(stopQuery);
                    _stopWatcher.EventArrived += OnWmiProcessStopped;
                    _stopWatcher.Start();

                    _backendMode = "WmiKernelProcessTrace (Event-Driven)";
                    _lastError = string.Empty;
                    _started = true;
                }
                catch (Exception ex)
                {
                    CleanupWatchersInternal();
                    _backendMode = "BoundedEventFallback";
                    _lastError = ex.Message;
                    _started = true;
                }
            }
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                _started = false;
                _backendMode = "Stopped";
                CleanupWatchersInternal();
            }
        }

        public ProcessMonitorMetrics GetMetrics()
        {
            lock (_lifecycleLock)
            {
                return new ProcessMonitorMetrics(
                    _started && !_disposed && _startWatcher != null,
                    _backendMode,
                    Interlocked.Read(ref _startEventsObserved),
                    Interlocked.Read(ref _stopEventsObserved),
                    Interlocked.Read(ref _onDemandActivationsTriggered),
                    _trackedByPid.Count,
                    _lastError);
            }
        }

        public void NotifyOnDemandActivationTriggered() => Interlocked.Increment(ref _onDemandActivationsTriggered);

        /// <summary>
        /// Evaluates launch provenance using parent identity, SessionId, command line flags,
        /// explicit launch registrations, and active desktop telemetry. Never relies on app-specific allowlists.
        /// </summary>
        public ProcessLaunchProvenance ClassifyLaunchProvenance(
            int pid,
            int parentPid,
            string? processName,
            string? parentProcessName,
            string? executablePath,
            string? commandLine,
            int sessionId,
            DateTime processStartUtc,
            bool hasVerifiedStartTime,
            bool isExplicitUserLaunched,
            bool hasVisibleUserWindow,
            bool isKnownStartupRegistration,
            out string reason)
        {
            string cleanProc = NormalizeName(processName);
            string cleanParent = NormalizeName(parentProcessName);
            string cmd = commandLine ?? string.Empty;

            // 1. Check tracked record already captured for this exact PID + StartTime
            if (pid > 4 && _trackedByPid.TryGetValue(pid, out var existing))
            {
                bool sameInstance = !hasVerifiedStartTime || !existing.HasVerifiedStartTime ||
                    Math.Abs((existing.StartTimeUtc - processStartUtc).TotalSeconds) <= 2.0;

                if (sameInstance && existing.Provenance != ProcessLaunchProvenance.Unknown)
                {
                    existing.LastSeenAliveUtc = DateTime.UtcNow;
                    if (hasVisibleUserWindow && existing.Provenance == ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH && isExplicitUserLaunched)
                    {
                        existing.Provenance = ProcessLaunchProvenance.USER_INITIATED_LAUNCH;
                        existing.ProvenanceReason = "Explicit user interaction promoted process to USER_INITIATED_LAUNCH.";
                    }
                    reason = existing.ProvenanceReason;
                    return existing.Provenance;
                }
            }

            // 2. Session 0 is strictly non-interactive service/system space
            if (sessionId == 0)
            {
                reason = "Session 0 service/system context -> AUTOMATIC_BACKGROUND_LAUNCH.";
                return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
            }

            // 3. Explicit user launch API or verified active window override (unless silent background task flags)
            bool hasAutoFlag = ContainsAutomaticBackgroundSwitch(cmd, executablePath);
            if (isExplicitUserLaunched)
            {
                reason = "Explicitly launched via user-initiated application launcher -> USER_INITIATED_LAUNCH.";
                return ProcessLaunchProvenance.USER_INITIATED_LAUNCH;
            }

            // 4. Negative signal: command-line switches explicitly indicating scheduled task / silent tray / session-connected task
            if (hasAutoFlag)
            {
                reason = $"Command-line automatic/background launch signature detected -> AUTOMATIC_BACKGROUND_LAUNCH.";
                return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
            }

            // 5. Parent-inherited provenance (guarded against PID reuse via parent StartTime <= child StartTime)
            if (parentPid > 4 && _trackedByPid.TryGetValue(parentPid, out var parentTracked))
            {
                bool parentStartedEarlier = !hasVerifiedStartTime || !parentTracked.HasVerifiedStartTime ||
                    parentTracked.StartTimeUtc <= processStartUtc.AddSeconds(2);
                if (parentStartedEarlier &&
                    parentTracked.Provenance == ProcessLaunchProvenance.USER_INITIATED_LAUNCH &&
                    !hasAutoFlag)
                {
                    reason = $"Inherited USER_INITIATED_LAUNCH from parent '{parentTracked.ProcessName}' (PID {parentPid}).";
                    return ProcessLaunchProvenance.USER_INITIATED_LAUNCH;
                }

                if (parentStartedEarlier &&
                    parentTracked.Provenance == ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH &&
                    !hasVisibleUserWindow)
                {
                    reason = $"Inherited AUTOMATIC_BACKGROUND_LAUNCH from background parent '{parentTracked.ProcessName}' (PID {parentPid}).";
                    return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
                }
            }

            // 6. Negative signal: background orchestrator or Task Scheduler host parent without a visible GUI window
            if ((BackgroundOrchestratorHosts.Contains(cleanParent) ||
                 (cleanParent.Equals("svchost", StringComparison.OrdinalIgnoreCase) && !hasVisibleUserWindow && isKnownStartupRegistration)) &&
                !hasVisibleUserWindow)
            {
                reason = $"Spawned by background host '{cleanParent}' (PPID {parentPid}) with no interactive window -> AUTOMATIC_BACKGROUND_LAUNCH.";
                return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
            }

            // 7. Positive signal: interactive Windows shell, Start Menu, Search, or terminal parent
            if (InteractiveShellLaunchers.Contains(cleanParent))
            {
                if (isKnownStartupRegistration && hasAutoFlag)
                {
                    reason = $"Startup registration with background switch launched under '{cleanParent}' -> AUTOMATIC_BACKGROUND_LAUNCH.";
                    return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
                }

                reason = $"Launched in session {sessionId} by interactive shell '{cleanParent}' (PPID {parentPid}) -> USER_INITIATED_LAUNCH.";
                return ProcessLaunchProvenance.USER_INITIATED_LAUNCH;
            }

            // 8. Visible non-hidden GUI window present
            if (hasVisibleUserWindow)
            {
                reason = $"Interactive window verified in session {sessionId} -> USER_INITIATED_LAUNCH.";
                return ProcessLaunchProvenance.USER_INITIATED_LAUNCH;
            }

            // 9. Matched an inactive startup auto-launch without shell ancestry or visible window
            if (isKnownStartupRegistration)
            {
                reason = $"Matched auto-start registration with no interactive shell parent or GUI window -> AUTOMATIC_BACKGROUND_LAUNCH.";
                return ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH;
            }

            reason = "Insufficient launch ancestry or window telemetry (Provenance=Unknown).";
            return ProcessLaunchProvenance.Unknown;
        }

        public TrackedLaunchRecord RecordSimulatedOrLiveStart(
            int pid,
            int parentPid,
            string processName,
            string? parentProcessName,
            string? executablePath,
            string? commandLine,
            int sessionId,
            DateTime startTimeUtc,
            bool hasVerifiedStartTime = true,
            bool isExplicitUserLaunched = false,
            bool hasVisibleUserWindow = false,
            bool isKnownStartupRegistration = false,
            bool raiseEvents = true)
        {
            string resolvedParentName = !string.IsNullOrWhiteSpace(parentProcessName)
                ? parentProcessName!
                : TryResolveProcessNameFast(parentPid);

            var provenance = ClassifyLaunchProvenance(
                pid, parentPid, processName, resolvedParentName, executablePath, commandLine,
                sessionId, startTimeUtc, hasVerifiedStartTime, isExplicitUserLaunched,
                hasVisibleUserWindow, isKnownStartupRegistration, out string reason);

            var record = new TrackedLaunchRecord
            {
                ProcessId = pid,
                StartTimeUtc = startTimeUtc,
                HasVerifiedStartTime = hasVerifiedStartTime,
                ParentProcessId = parentPid,
                ParentProcessName = resolvedParentName,
                ProcessName = NormalizeName(processName),
                ExecutablePath = executablePath ?? string.Empty,
                CommandLine = commandLine ?? string.Empty,
                SessionId = sessionId,
                Provenance = provenance,
                ProvenanceReason = reason,
                RecordedAtUtc = DateTime.UtcNow,
                LastSeenAliveUtc = DateTime.UtcNow
            };

            PruneIfBounded();
            _trackedByPid[pid] = record;

            if (raiseEvents)
            {
                try { ProcessStarted?.Invoke(record); } catch { }
                if (record.Provenance == ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
                {
                    try { UserApplicationLaunched?.Invoke(record); } catch { }
                }
            }

            return record;
        }

        public void RecordExit(int pid, string? processName = null)
        {
            _trackedByPid.TryRemove(pid, out var removed);
            try { ProcessStopped?.Invoke(pid, processName ?? removed?.ProcessName ?? string.Empty, removed); } catch { }
        }

        public bool TryGetTrackedLaunch(int pid, DateTime? expectedStartUtc, out TrackedLaunchRecord? record)
        {
            if (_trackedByPid.TryGetValue(pid, out record))
            {
                if (!expectedStartUtc.HasValue || !record.HasVerifiedStartTime ||
                    Math.Abs((record.StartTimeUtc - expectedStartUtc.Value).TotalSeconds) <= 2.0)
                {
                    return true;
                }
                // Detected PID reuse: evict stale entry
                _trackedByPid.TryRemove(pid, out _);
            }
            record = null;
            return false;
        }

        public void ClearTrackedRecords() => _trackedByPid.Clear();

        private void OnWmiProcessStarted(object sender, EventArrivedEventArgs e)
        {
            Interlocked.Increment(ref _startEventsObserved);
            try
            {
                int pid = Convert.ToInt32(e.NewEvent.Properties["ProcessID"]?.Value ?? 0);
                int ppid = Convert.ToInt32(e.NewEvent.Properties["ParentProcessID"]?.Value ?? 0);
                int sessionId = Convert.ToInt32(e.NewEvent.Properties["SessionID"]?.Value ?? 0);
                string procName = e.NewEvent.Properties["ProcessName"]?.Value?.ToString() ?? string.Empty;
                if (pid <= 4) return;

                string exePath = string.Empty;
                string cmdLine = string.Empty;
                DateTime startUtc = DateTime.UtcNow;
                bool verifiedStart = false;

                try
                {
                    using var p = Process.GetProcessById(pid);
                    try { startUtc = p.StartTime.ToUniversalTime(); verifiedStart = true; } catch { }
                    if (BiosOptimizer.Core.V4.Safety.ProcessIdentitySafety.TryResolveExecutablePath(pid, p, out string resolvedExe, out _, out _))
                        exePath = UnifiedDiscoveryAndIdentityEngine.NormalizeExecutablePath(resolvedExe);
                }
                catch { }

                if (sessionId > 0)
                {
                    cmdLine = UnifiedDiscoveryAndIdentityEngine.TryReadProcessCommandLine(pid);
                }

                bool hasWindow = sessionId > 0 && ApplicationSessionDetector.Instance.TryDetectActiveSession(pid, procName, exePath, out var sess) &&
                                 sess != null &&
                                 (sess.Presence.HasFlag(ApplicationPresenceKind.ForegroundWindow) ||
                                  sess.Presence.HasFlag(ApplicationPresenceKind.VisibleWindow) ||
                                  sess.Presence.HasFlag(ApplicationPresenceKind.MinimizedWindow));

                RecordSimulatedOrLiveStart(
                    pid,
                    ppid,
                    procName,
                    parentProcessName: null,
                    exePath,
                    cmdLine,
                    sessionId,
                    startUtc,
                    verifiedStart,
                    isExplicitUserLaunched: false,
                    hasVisibleUserWindow: hasWindow,
                    isKnownStartupRegistration: false,
                    raiseEvents: true);
            }
            catch { }
        }

        private void OnWmiProcessStopped(object sender, EventArrivedEventArgs e)
        {
            Interlocked.Increment(ref _stopEventsObserved);
            try
            {
                int pid = Convert.ToInt32(e.NewEvent.Properties["ProcessID"]?.Value ?? 0);
                string procName = e.NewEvent.Properties["ProcessName"]?.Value?.ToString() ?? string.Empty;
                if (pid > 4)
                {
                    RecordExit(pid, procName);
                }
            }
            catch { }
        }

        private void PruneIfBounded()
        {
            if (_trackedByPid.Count < MaxTrackedRecords) return;

            var staleKeys = _trackedByPid
                .OrderBy(kv => kv.Value.LastSeenAliveUtc)
                .Take(_trackedByPid.Count - (MaxTrackedRecords / 2))
                .Select(kv => kv.Key)
                .ToList();
            foreach (int k in staleKeys)
            {
                _trackedByPid.TryRemove(k, out _);
            }
        }

        internal static bool ContainsAutomaticBackgroundSwitch(string commandLine, string? executablePath)
        {
            string cmd = commandLine ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(cmd))
            {
                foreach (string flag in AutomaticBackgroundCmdFlags)
                {
                    if (cmd.Contains(flag, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // Common silent updater flags like "BraveUpdate.exe /c" or "updater.exe /ua"
                if (cmd.Contains(" /c", StringComparison.OrdinalIgnoreCase) &&
                    ((executablePath ?? cmd).Contains("update", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        private static string TryResolveProcessNameFast(int pid)
        {
            if (pid <= 4) return string.Empty;
            try
            {
                using var p = Process.GetProcessById(pid);
                return NormalizeName(p.ProcessName);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string t = name.Trim();
            return t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
        }

        private void CleanupWatchersInternal()
        {
            try
            {
                if (_startWatcher != null)
                {
                    _startWatcher.EventArrived -= OnWmiProcessStarted;
                    _startWatcher.Stop();
                    _startWatcher.Dispose();
                    _startWatcher = null;
                }
            }
            catch { }

            try
            {
                if (_stopWatcher != null)
                {
                    _stopWatcher.EventArrived -= OnWmiProcessStopped;
                    _stopWatcher.Stop();
                    _stopWatcher.Dispose();
                    _stopWatcher = null;
                }
            }
            catch { }
        }

        public void Dispose()
        {
            lock (_lifecycleLock)
            {
                if (_disposed) return;
                _disposed = true;
                _started = false;
                _backendMode = "Disposed";
                CleanupWatchersInternal();
            }
        }
    }
}
