#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// High-level application session presence flags detected for a process or application group.
    /// </summary>
    [Flags]
    public enum ApplicationPresenceKind
    {
        None = 0,
        ForegroundWindow = 1 << 0,
        VisibleWindow = 1 << 1,
        MinimizedWindow = 1 << 2,
        HiddenAppWindow = 1 << 3,
        SystemTray = 1 << 4,
        UserLaunchHistory = 1 << 5,
        ProcessGroupMember = 1 << 6,
        ChildOrDependency = 1 << 7
    }

    /// <summary>
    /// Represents a detected user-active application session on Windows, including minimized and tray apps.
    /// </summary>
    public sealed class DetectedApplicationSession
    {
        public string ApplicationKey { get; init; } = string.Empty;
        public string ApplicationName { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public string PackageFamilyName { get; init; } = string.Empty;
        public ApplicationPresenceKind Presence { get; set; }
        public HashSet<int> MemberPids { get; } = new();
        public List<string> WindowTitles { get; } = new();
        public DateTime DetectedUtc { get; init; } = DateTime.UtcNow;

        public bool IsUserActive => Presence != ApplicationPresenceKind.None;
    }

    /// <summary>
    /// Comprehensive, low-overhead Windows Application Session Detector.
    /// Reliably detects foreground, visible, minimized, hidden-window, and system-tray applications,
    /// and propagates protection across the entire application executable group and install directory
    /// (e.g., Electron/Chromium main + renderer + GPU + crashpad processes for Discord, Spotify, etc.).
    /// </summary>
    public class ApplicationSessionDetector
    {
        private static readonly Lazy<ApplicationSessionDetector> _instance =
            new(() => new ApplicationSessionDetector());
        public static ApplicationSessionDetector Instance => _instance.Value;

        private readonly object _snapshotLock = new();
        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private readonly TimeSpan _cacheWindow = TimeSpan.FromMilliseconds(2500);

        private Dictionary<int, DetectedApplicationSession> _pidSessions = new();
        private Dictionary<string, DetectedApplicationSession> _keySessions = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, DetectedApplicationSession> _installDirSessions = new(StringComparer.OrdinalIgnoreCase);

        // Simulated & explicitly registered user-launched PIDs
        private readonly ConcurrentDictionary<int, DetectedApplicationSession> _simulatedPidSessions = new();
        private readonly ConcurrentDictionary<string, DetectedApplicationSession> _simulatedKeySessions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<int, DateTime> _explicitUserLaunchedPids = new();
        private readonly Dictionary<string, (DetectedApplicationSession Session, DateTime LastActiveUtc)> _graceTracker = new(StringComparer.OrdinalIgnoreCase);

        public void RegisterUserLaunchedPid(int pid)
        {
            if (pid > 4)
            {
                _explicitUserLaunchedPids[pid] = DateTime.UtcNow;
                EnsureSnapshot(forceRefresh: true);
            }
        }

        // GUI framework window classes used by modern tray/minimized desktop apps (Electron, Chromium, Qt, WPF, WinForms, SDL)
        private static readonly string[] KnownDesktopAppWindowClassPrefixes =
        {
            "Chrome_WidgetWin_", "Qt", "HwndWrapper[", "WindowsForms10.", "SDL_app", "MozillaWindowClass",
            "ApplicationFrameWindow", "CabinetWClass", "wxWindow", "Electron"
        };

        // Shared Windows host processes that must never propagate session ownership across arbitrary unrelated apps
        private static readonly HashSet<string> SharedSystemHostExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "svchost", "dllhost", "conhost", "runtimebroker", "taskhostw", "sihost", "cmd", "powershell",
            "pwsh", "rundll32", "regsvr32", "msiexec", "wmiprvse", "backgroundtaskhost",
            "explorer", "searchhost", "shellexperiencehost", "startmenuexperiencehost", "ctfmon"
        };

        /// <summary>
        /// Ensures an up-to-date cached snapshot of active application sessions (foreground, minimized, tray, user-launched).
        /// </summary>
        public void EnsureSnapshot(bool forceRefresh = false)
        {
            lock (_snapshotLock)
            {
                if (!forceRefresh && _lastRefreshUtc != DateTime.MinValue && DateTime.UtcNow - _lastRefreshUtc < _cacheWindow)
                {
                    return;
                }

                RefreshSnapshotInternal();
            }
        }

        /// <summary>
        /// Checks whether a given process belongs to any active user application session
        /// (Foreground, Visible, Minimized, System Tray, Hidden App Window, User Launch, or Group Member).
        /// </summary>
        public bool TryDetectActiveSession(
            int pid,
            string? processName,
            string? executablePath,
            out DetectedApplicationSession? session,
            bool forceRefresh = false)
        {
            session = null;

            // 1. Check deterministic test registrations first
            if (pid > 0 && _simulatedPidSessions.TryGetValue(pid, out var simByPid))
            {
                session = simByPid;
                return true;
            }

            string cleanName = NormalizeName(processName);
            string normPath = NormalizePath(executablePath);
            string installDir = ExtractAppInstallDirectory(normPath);

            if (!string.IsNullOrEmpty(normPath) && _simulatedKeySessions.TryGetValue(normPath, out var simByPath))
            {
                session = simByPath;
                return true;
            }

            if (!string.IsNullOrEmpty(cleanName) && !SharedSystemHostExecutables.Contains(cleanName) &&
                _simulatedKeySessions.TryGetValue(cleanName, out var simByName))
            {
                session = simByName;
                return true;
            }

            // 2. Refresh or reuse cached live Windows snapshot
            EnsureSnapshot(forceRefresh);

            lock (_snapshotLock)
            {
                if (pid > 0 && _pidSessions.TryGetValue(pid, out var byPid))
                {
                    session = byPid;
                    return true;
                }

                if (!string.IsNullOrEmpty(normPath) && _keySessions.TryGetValue(normPath, out var byPath))
                {
                    session = byPath;
                    return true;
                }

                if (!string.IsNullOrEmpty(installDir) && _installDirSessions.TryGetValue(installDir, out var byDir))
                {
                    session = byDir;
                    return true;
                }

                if (!string.IsNullOrEmpty(cleanName) && !SharedSystemHostExecutables.Contains(cleanName) &&
                    _keySessions.TryGetValue(cleanName, out var byName))
                {
                    session = byName;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Checks whether an application session recently exited and is still within its configurable grace period,
        /// protecting required shared/exclusive services until the grace window elapses or another app opens.
        /// </summary>
        public bool IsApplicationInGracePeriod(
            string? appKeyOrName,
            string? installDir,
            int gracePeriodSeconds,
            out int remainingSeconds)
        {
            remainingSeconds = 0;
            if (gracePeriodSeconds <= 0) return false;

            DateTime now = DateTime.UtcNow;
            lock (_snapshotLock)
            {
                foreach (var kv in _graceTracker)
                {
                    var sess = kv.Value.Session;
                    double elapsed = (now - kv.Value.LastActiveUtc).TotalSeconds;
                    if (elapsed >= gracePeriodSeconds) continue;

                    bool match =
                        (!string.IsNullOrWhiteSpace(appKeyOrName) &&
                         (sess.ApplicationName.Equals(appKeyOrName, StringComparison.OrdinalIgnoreCase) ||
                          sess.ApplicationKey.Contains(appKeyOrName, StringComparison.OrdinalIgnoreCase))) ||
                        (!string.IsNullOrWhiteSpace(installDir) && !string.IsNullOrWhiteSpace(sess.InstallDirectory) &&
                         (sess.InstallDirectory.Equals(installDir, StringComparison.OrdinalIgnoreCase) ||
                          sess.InstallDirectory.StartsWith(installDir + "\\", StringComparison.OrdinalIgnoreCase) ||
                          installDir.StartsWith(sess.InstallDirectory + "\\", StringComparison.OrdinalIgnoreCase)));

                    if (match)
                    {
                        remainingSeconds = Math.Max(1, (int)Math.Ceiling(gracePeriodSeconds - elapsed));
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Returns active and in-grace-period ApplicationSessionRecord entries for telemetry, IPC, and cleanup gating.
        /// </summary>
        public List<ApplicationSessionRecord> GetLifecycleSessionRecords(int gracePeriodSeconds)
        {
            DateTime now = DateTime.UtcNow;
            var records = new List<ApplicationSessionRecord>();
            var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var s in GetActiveSessionsSnapshot())
            {
                activeKeys.Add(s.ApplicationKey);
                records.Add(new ApplicationSessionRecord
                {
                    SessionId = s.ApplicationKey,
                    AppId = s.ApplicationName,
                    DisplayName = s.ApplicationName,
                    StartTimeUtc = s.DetectedUtc,
                    State = ApplicationSessionState.Active,
                    UserInitiated = true,
                    MainPids = new HashSet<int>(s.MemberPids)
                });
            }

            if (gracePeriodSeconds > 0)
            {
                lock (_snapshotLock)
                {
                    var expiredKeys = new List<string>();
                    foreach (var kv in _graceTracker)
                    {
                        if (activeKeys.Contains(kv.Key)) continue;
                        double elapsed = (now - kv.Value.LastActiveUtc).TotalSeconds;
                        if (elapsed >= gracePeriodSeconds)
                        {
                            expiredKeys.Add(kv.Key);
                            continue;
                        }
                        int rem = Math.Max(1, (int)Math.Ceiling(gracePeriodSeconds - elapsed));
                        records.Add(new ApplicationSessionRecord
                        {
                            SessionId = kv.Value.Session.ApplicationKey,
                            AppId = kv.Value.Session.ApplicationName,
                            DisplayName = kv.Value.Session.ApplicationName,
                            StartTimeUtc = kv.Value.Session.DetectedUtc,
                            EndTimeUtc = kv.Value.LastActiveUtc,
                            State = ApplicationSessionState.GracePeriod,
                            GracePeriodRemainingSeconds = rem,
                            UserInitiated = true,
                            MainPids = new HashSet<int>()
                        });
                    }
                    foreach (string ek in expiredKeys)
                    {
                        _graceTracker.Remove(ek);
                    }
                }
            }

            return records;
        }

        /// <summary>
        /// Live single-process revalidation executed immediately prior to termination.
        /// Verifies the PID has not gained a visible/minimized/hidden/tray window or joined an active app group.
        /// </summary>
        public bool RevalidateLiveProcessIsUserActive(int pid, string? processName, string? executablePath, out string reason)
        {
            reason = string.Empty;
            if (TryDetectActiveSession(pid, processName, executablePath, out var session, forceRefresh: true) && session != null)
            {
                reason = $"Active user application session detected for '{session.ApplicationName}' ({session.Presence})";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Returns all currently detected user-active application sessions.
        /// </summary>
        public IReadOnlyList<DetectedApplicationSession> GetActiveSessionsSnapshot(bool forceRefresh = false)
        {
            EnsureSnapshot(forceRefresh);
            lock (_snapshotLock)
            {
                var all = new HashSet<DetectedApplicationSession>(_keySessions.Values);
                foreach (var sim in _simulatedKeySessions.Values)
                {
                    all.Add(sim);
                }
                return all.ToList();
            }
        }

        #region Test & Explicit Registration Helpers

        public DetectedApplicationSession RegisterSimulatedSession(
            int pid,
            string processName,
            string? executablePath,
            ApplicationPresenceKind presence,
            IEnumerable<int>? siblingOrChildPids = null)
        {
            string cleanName = NormalizeName(processName);
            string normPath = NormalizePath(executablePath);
            string appKey = !string.IsNullOrEmpty(normPath) ? normPath : cleanName;

            var session = _simulatedKeySessions.GetOrAdd(appKey, _ => new DetectedApplicationSession
            {
                ApplicationKey = appKey,
                ApplicationName = cleanName,
                ExecutablePath = normPath,
                InstallDirectory = ExtractAppInstallDirectory(normPath),
                Presence = presence
            });

            session.Presence |= presence;
            if (pid > 0)
            {
                session.MemberPids.Add(pid);
                _simulatedPidSessions[pid] = session;
            }

            if (!string.IsNullOrEmpty(cleanName))
            {
                _simulatedKeySessions[cleanName] = session;
            }

            if (siblingOrChildPids != null)
            {
                foreach (int childPid in siblingOrChildPids)
                {
                    if (childPid > 0)
                    {
                        session.MemberPids.Add(childPid);
                        _simulatedPidSessions[childPid] = session;
                    }
                }
            }

            return session;
        }

        public void ClearSimulatedSessions()
        {
            _simulatedPidSessions.Clear();
            _simulatedKeySessions.Clear();
            lock (_snapshotLock)
            {
                _graceTracker.Clear();
            }
        }

        #endregion

        #region Windows Native Discovery

        private void RefreshSnapshotInternal()
        {
            var newPidSessions = new Dictionary<int, DetectedApplicationSession>();
            var newKeySessions = new Dictionary<string, DetectedApplicationSession>(StringComparer.OrdinalIgnoreCase);
            var newInstallDirSessions = new Dictionary<string, DetectedApplicationSession>(StringComparer.OrdinalIgnoreCase);

            var pidSignals = new Dictionary<int, (ApplicationPresenceKind Presence, List<string> Titles)>();

            var (_, childParentMap) = BiosOptimizer.Core.V4.Intelligence.ProcessIntelligenceEngine.BuildRealProcessHierarchy();

            void AddPidSignal(int pid, ApplicationPresenceKind kind, string? title = null)
            {
                if (pid <= 4) return;
                if (!pidSignals.TryGetValue(pid, out var entry))
                {
                    entry = (ApplicationPresenceKind.None, new List<string>());
                }
                entry.Presence |= kind;
                if (!string.IsNullOrWhiteSpace(title) && !entry.Titles.Contains(title))
                {
                    entry.Titles.Add(title);
                }
                pidSignals[pid] = entry;
            }

            // 1. Foreground window
            try
            {
                IntPtr fgHwnd = GetForegroundWindow();
                if (fgHwnd != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fgHwnd, out uint fgPid);
                    if (fgPid > 4)
                    {
                        AddPidSignal((int)fgPid, ApplicationPresenceKind.ForegroundWindow, ReadWindowTitle(fgHwnd));
                    }
                }
            }
            catch { }

            // 2. Enumerate top-level windows (Visible, Minimized [IsIconic], Hidden GUI app windows)
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(hWnd, out uint wPid);
                        int pid = (int)wPid;
                        if (pid <= 4) return true;

                        bool isVisible = IsWindowVisible(hWnd);
                        bool isMinimized = IsIconic(hWnd);
                        string title = ReadWindowTitle(hWnd);
                        string cls = ReadWindowClass(hWnd);

                        if (isMinimized)
                        {
                            AddPidSignal(pid, ApplicationPresenceKind.MinimizedWindow, title);
                        }
                        else if (isVisible && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                        {
                            AddPidSignal(pid, ApplicationPresenceKind.VisibleWindow, title);
                        }
                        else if (!isVisible && !IsInternalFrameworkHelperWindow(title, cls) && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                        {
                            // Minimized-to-tray Electron/Qt/WinForms/WPF windows keep a hidden top-level GUI window!
                            AddPidSignal(pid, ApplicationPresenceKind.HiddenAppWindow, title);
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            // 3. System-Tray / Notification Area Toolbar Inspection
            try
            {
                foreach (int trayPid in DiscoverLiveTrayIconPids())
                {
                    AddPidSignal(trayPid, ApplicationPresenceKind.SystemTray);
                }
            }
            catch { }

            // 3b. Bridge reported interactive desktop signals (crucial when running in Session 0 as LocalSystem)
            try
            {
                var bridgeState = BiosOptimizer.Core.Implementations.InteractiveSessionBridge.GetActiveSessionState();
                if (bridgeState != null)
                {
                    if (bridgeState.ForegroundProcessId > 4)
                        AddPidSignal((int)bridgeState.ForegroundProcessId, ApplicationPresenceKind.ForegroundWindow, bridgeState.WindowTitle);
                    foreach (int p in bridgeState.ActiveGuiPids)
                        AddPidSignal(p, ApplicationPresenceKind.VisibleWindow);
                    foreach (int p in bridgeState.MinimizedPids)
                        AddPidSignal(p, ApplicationPresenceKind.MinimizedWindow);
                    foreach (int p in bridgeState.TrayPids)
                        AddPidSignal(p, ApplicationPresenceKind.SystemTray);
                }
            }
            catch { }

            // 4. Enumerate all live processes and build application sessions
            // Note: Historical HKCU\Control Panel\NotifyIconSettings entries are intentionally NOT treated as active tray presence;
            // live tray membership comes strictly from live tray/bridge telemetry and verified interactive windows.
            var processes = Process.GetProcesses();
            var procRecords = new List<(int Pid, int SessionId, string Name, string ExePath, string InstallDir, string PackageId, string Publisher, bool HasMainTitle, DateTime? StartUtc)>();
            var monitor = ProcessLifecycleMonitor.Instance;

            foreach (var p in processes)
            {
                try
                {
                    if (p.Id <= 4) continue;

                    string clean = NormalizeName(p.ProcessName);
                    string exePath = string.Empty;
                    if (BiosOptimizer.Core.V4.Safety.ProcessIdentitySafety.TryResolveExecutablePath(p.Id, p, out string resolvedExe, out _, out _))
                    {
                        exePath = NormalizePath(resolvedExe);
                    }
                    else
                    {
                        try { exePath = NormalizePath(p.MainModule?.FileName); } catch { }
                    }

                    DateTime? startUtc = null;
                    try { startUtc = p.StartTime.ToUniversalTime(); } catch { }

                    string installDir = ExtractAppInstallDirectory(exePath);
                    string pkgId = TryGetPackageFamilyName(p);
                    string publisher = string.Empty;

                    if (!string.IsNullOrEmpty(p.MainWindowTitle))
                    {
                        AddPidSignal(p.Id, p.MainWindowHandle != IntPtr.Zero ? ApplicationPresenceKind.VisibleWindow : ApplicationPresenceKind.HiddenAppWindow, p.MainWindowTitle);
                    }

                    if (p.MainWindowHandle != IntPtr.Zero && IsIconic(p.MainWindowHandle))
                    {
                        AddPidSignal(p.Id, ApplicationPresenceKind.MinimizedWindow, p.MainWindowTitle);
                    }

                    if (_explicitUserLaunchedPids.ContainsKey(p.Id))
                    {
                        AddPidSignal(p.Id, ApplicationPresenceKind.UserLaunchHistory);
                    }
                    else if (monitor.TryGetTrackedLaunch(p.Id, startUtc, out var trackedLaunch) && trackedLaunch != null)
                    {
                        if (trackedLaunch.Provenance == ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
                        {
                            AddPidSignal(p.Id, ApplicationPresenceKind.UserLaunchHistory);
                        }
                        else if (trackedLaunch.Provenance == ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH &&
                                 pidSignals.TryGetValue(p.Id, out var existingSig) &&
                                 existingSig.Presence == ApplicationPresenceKind.HiddenAppWindow)
                        {
                            // A hidden window owned by an AUTOMATIC_BACKGROUND_LAUNCH (e.g., SessionConnected/silent startup launcher)
                            // does NOT promote the background launcher into a user-active desktop session.
                            pidSignals.Remove(p.Id);
                        }
                    }

                    procRecords.Add((p.Id, p.SessionId, clean, exePath, installDir, pkgId, publisher, !string.IsNullOrWhiteSpace(p.MainWindowTitle), startUtc));
                }
                catch { }
                finally { p.Dispose(); }
            }

            // First pass: materialize sessions for every PID that has ANY user-active signal
            foreach (var rec in procRecords)
            {
                if (!pidSignals.TryGetValue(rec.Pid, out var sig) || sig.Presence == ApplicationPresenceKind.None)
                    continue;

                if (rec.SessionId == 0)
                    continue;

                if (SharedSystemHostExecutables.Contains(rec.Name))
                    continue;

                string primaryKey = !string.IsNullOrEmpty(rec.ExePath) ? rec.ExePath : rec.Name;
                if (!newKeySessions.TryGetValue(primaryKey, out var session))
                {
                    session = new DetectedApplicationSession
                    {
                        ApplicationKey = primaryKey,
                        ApplicationName = rec.Name,
                        ExecutablePath = rec.ExePath,
                        InstallDirectory = rec.InstallDir,
                        PackageFamilyName = rec.PackageId,
                        Publisher = rec.Publisher,
                        Presence = sig.Presence
                    };
                    newKeySessions[primaryKey] = session;
                    if (!string.IsNullOrEmpty(rec.Name) && !newKeySessions.ContainsKey(rec.Name))
                    {
                        newKeySessions[rec.Name] = session;
                    }
                    if (!string.IsNullOrEmpty(rec.InstallDir) && !newInstallDirSessions.ContainsKey(rec.InstallDir))
                    {
                        newInstallDirSessions[rec.InstallDir] = session;
                    }
                }
                else
                {
                    session.Presence |= sig.Presence;
                }

                session.MemberPids.Add(rec.Pid);
                foreach (var t in sig.Titles)
                {
                    if (!session.WindowTitles.Contains(t))
                        session.WindowTitles.Add(t);
                }
                newPidSessions[rec.Pid] = session;
            }

            // Second pass: propagate application group protection across BOTH:
            // (a) parent-child process tree (ancestors -> descendants and child -> non-system root ancestor)
            // (b) sibling processes sharing the same ExecutablePath or InstallDirectory
            var procByPid = procRecords.ToDictionary(r => r.Pid);
            bool changed = true;
            int depth = 0;
            while (changed && depth < 12)
            {
                changed = false;
                depth++;

                // Propagate upward from active child -> non-system parent process (PID-reuse guarded via StartTime)
                foreach (var kv in newPidSessions.ToList())
                {
                    if (childParentMap.TryGetValue(kv.Key, out var parentInfo) &&
                        parentInfo.ParentPid > 4 &&
                        procByPid.TryGetValue(kv.Key, out var childRec) &&
                        procByPid.TryGetValue(parentInfo.ParentPid, out var parentRec) &&
                        parentRec.SessionId > 0 &&
                        !SharedSystemHostExecutables.Contains(parentRec.Name) &&
                        (!childRec.StartUtc.HasValue || !parentRec.StartUtc.HasValue || parentRec.StartUtc.Value <= childRec.StartUtc.Value.AddSeconds(2)) &&
                        !newPidSessions.ContainsKey(parentRec.Pid))
                    {
                        kv.Value.Presence |= ApplicationPresenceKind.ChildOrDependency;
                        kv.Value.MemberPids.Add(parentRec.Pid);
                        newPidSessions[parentRec.Pid] = kv.Value;
                        if (!string.IsNullOrEmpty(parentRec.ExePath) && !newKeySessions.ContainsKey(parentRec.ExePath))
                            newKeySessions[parentRec.ExePath] = kv.Value;
                        changed = true;
                    }
                }

                // Propagate downward from active parent -> child / descendant / sibling helpers
                foreach (var rec in procRecords)
                {
                    if (rec.SessionId == 0 || SharedSystemHostExecutables.Contains(rec.Name))
                        continue;

                    if (newPidSessions.ContainsKey(rec.Pid))
                        continue;

                    DetectedApplicationSession? matchedSession = null;

                    if (childParentMap.TryGetValue(rec.Pid, out var parentInfo) &&
                        parentInfo.ParentPid > 4 &&
                        procByPid.TryGetValue(parentInfo.ParentPid, out var parentRec2) &&
                        (!rec.StartUtc.HasValue || !parentRec2.StartUtc.HasValue || parentRec2.StartUtc.Value <= rec.StartUtc.Value.AddSeconds(2)) &&
                        newPidSessions.TryGetValue(parentInfo.ParentPid, out var parentSession))
                    {
                        matchedSession = parentSession;
                    }
                    else if (!string.IsNullOrEmpty(rec.ExePath) && newKeySessions.TryGetValue(rec.ExePath, out var byExe))
                    {
                        matchedSession = byExe;
                    }
                    else if (!string.IsNullOrEmpty(rec.InstallDir) && newInstallDirSessions.TryGetValue(rec.InstallDir, out var byDir))
                    {
                        matchedSession = byDir;
                    }
                    else if (!string.IsNullOrEmpty(rec.Name) && newKeySessions.TryGetValue(rec.Name, out var byName))
                    {
                        matchedSession = byName;
                    }

                    if (matchedSession != null)
                    {
                        matchedSession.MemberPids.Add(rec.Pid);
                        newPidSessions[rec.Pid] = matchedSession;
                        changed = true;
                    }
                }
            }

            // Track recently-active sessions entering grace period when all member processes exit
            DateTime refreshNow = DateTime.UtcNow;
            var currentUniqueActive = new Dictionary<string, DetectedApplicationSession>(StringComparer.OrdinalIgnoreCase);
            foreach (var sess in newKeySessions.Values)
            {
                currentUniqueActive[sess.ApplicationKey] = sess;
            }
            if (_keySessions != null)
            {
                foreach (var prevSess in _keySessions.Values)
                {
                    if (!currentUniqueActive.ContainsKey(prevSess.ApplicationKey) &&
                        !_graceTracker.ContainsKey(prevSess.ApplicationKey))
                    {
                        _graceTracker[prevSess.ApplicationKey] = (prevSess, refreshNow);
                    }
                }
            }
            foreach (var activeKey in currentUniqueActive.Keys)
            {
                _graceTracker.Remove(activeKey);
            }
            foreach (var staleGrace in _graceTracker.Where(k => (refreshNow - k.Value.LastActiveUtc).TotalMinutes > 10).Select(k => k.Key).ToList())
            {
                _graceTracker.Remove(staleGrace);
            }

            _pidSessions = newPidSessions;
            _keySessions = newKeySessions;
            _installDirSessions = newInstallDirSessions;
            _lastRefreshUtc = refreshNow;
        }

        public static (List<int> ActiveGuiPids, List<int> MinimizedPids, List<int> TrayPids) CollectLocalSessionWindowAndTrayPids()
        {
            var gui = new HashSet<int>();
            var min = new HashSet<int>();
            var tray = new HashSet<int>();

            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(hWnd, out uint wPid);
                        int pid = (int)wPid;
                        if (pid <= 4) return true;

                        bool isVisible = IsWindowVisible(hWnd);
                        bool isMinimized = IsIconic(hWnd);
                        string title = ReadWindowTitle(hWnd);
                        string cls = ReadWindowClass(hWnd);

                        if (isMinimized)
                            min.Add(pid);
                        else if (isVisible && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                            gui.Add(pid);
                        else if (!isVisible && !IsInternalFrameworkHelperWindow(title, cls) && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                            tray.Add(pid);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            try
            {
                foreach (int tPid in DiscoverLiveTrayIconPids())
                    if (tPid > 4) tray.Add(tPid);
            }
            catch { }

            return (gui.ToList(), min.ToList(), tray.ToList());
        }

        private static HashSet<string> LoadNotifyIconSettingsPaths()
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool isSystem = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsRunningAsSystem();
            var sources = new List<(RegistryKey Root, string SubPath)>();
            if (!isSystem)
            {
                sources.Add((Registry.CurrentUser, @"Control Panel\NotifyIconSettings"));
            }
            else
            {
                foreach (string sid in BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.GetInteractiveUserSids())
                {
                    sources.Add((Registry.Users, $@"{sid}\Control Panel\NotifyIconSettings"));
                }
            }

            foreach (var (hive, subPath) in sources)
            {
                try
                {
                    using var root = hive.OpenSubKey(subPath, false);
                    if (root == null) continue;

                    foreach (var subName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using var sub = root.OpenSubKey(subName, false);
                            var exe = sub?.GetValue("ExecutablePath")?.ToString();
                            if (!string.IsNullOrWhiteSpace(exe))
                            {
                                result.Add(NormalizePath(exe));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return result;
        }

        private static HashSet<int> DiscoverLiveTrayIconPids()
        {
            var pids = new HashSet<int>();

            IntPtr trayWnd = FindWindow("Shell_TrayWnd", null);
            if (trayWnd != IntPtr.Zero)
            {
                IntPtr trayNotify = FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
                if (trayNotify != IntPtr.Zero)
                {
                    IntPtr sysPager = FindWindowEx(trayNotify, IntPtr.Zero, "SysPager", null);
                    IntPtr toolbar = sysPager != IntPtr.Zero
                        ? FindWindowEx(sysPager, IntPtr.Zero, "ToolbarWindow32", null)
                        : FindWindowEx(trayNotify, IntPtr.Zero, "ToolbarWindow32", null);

                    if (toolbar != IntPtr.Zero)
                    {
                        ReadTrayToolbarPids(toolbar, pids);
                    }
                }
            }

            IntPtr overflowWnd = FindWindow("NotifyIconOverflowWindow", null);
            if (overflowWnd != IntPtr.Zero)
            {
                IntPtr overflowToolbar = FindWindowEx(overflowWnd, IntPtr.Zero, "ToolbarWindow32", null);
                if (overflowToolbar != IntPtr.Zero)
                {
                    ReadTrayToolbarPids(overflowToolbar, pids);
                }
            }

            return pids;
        }

        private static void ReadTrayToolbarPids(IntPtr toolbarHwnd, HashSet<int> pids)
        {
            GetWindowThreadProcessId(toolbarHwnd, out uint explorerPid);
            if (explorerPid == 0) return;

            IntPtr hProcess = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ, false, (int)explorerPid);
            if (hProcess == IntPtr.Zero) return;

            IntPtr remoteMem = IntPtr.Zero;
            try
            {
                int count = (int)SendMessage(toolbarHwnd, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero);
                if (count <= 0 || count > 256) return;

                int tbButtonSize = IntPtr.Size == 8 ? 32 : 20;
                remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (UIntPtr)(tbButtonSize + 64), MEM_COMMIT, PAGE_READWRITE);
                if (remoteMem == IntPtr.Zero) return;

                byte[] tbBuffer = new byte[tbButtonSize];
                byte[] trayDataBuffer = new byte[24];

                for (int i = 0; i < count; i++)
                {
                    IntPtr got = SendMessage(toolbarHwnd, TB_GETBUTTON, (IntPtr)i, remoteMem);
                    if (got == IntPtr.Zero) continue;

                    if (!ReadProcessMemory(hProcess, remoteMem, tbBuffer, tbButtonSize, out _))
                        continue;

                    // On 64-bit Windows, dwData sits at offset 16 in TBBUTTON; on 32-bit, offset 12.
                    IntPtr dwDataPtr = IntPtr.Size == 8
                        ? (IntPtr)BitConverter.ToInt64(tbBuffer, 16)
                        : (IntPtr)BitConverter.ToInt32(tbBuffer, 12);

                    if (dwDataPtr == IntPtr.Zero) continue;

                    if (!ReadProcessMemory(hProcess, dwDataPtr, trayDataBuffer, IntPtr.Size, out _))
                        continue;

                    IntPtr iconOwnerHwnd = IntPtr.Size == 8
                        ? (IntPtr)BitConverter.ToInt64(trayDataBuffer, 0)
                        : (IntPtr)BitConverter.ToInt32(trayDataBuffer, 0);

                    if (iconOwnerHwnd != IntPtr.Zero)
                    {
                        GetWindowThreadProcessId(iconOwnerHwnd, out uint ownerPid);
                        if (ownerPid > 4)
                        {
                            pids.Add((int)ownerPid);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (remoteMem != IntPtr.Zero)
                {
                    VirtualFreeEx(hProcess, remoteMem, UIntPtr.Zero, MEM_RELEASE);
                }
                CloseHandle(hProcess);
            }
        }

        private static string TryGetPackageFamilyName(Process p)
        {
            try
            {
                int len = 0;
                int res = GetPackageFamilyName(p.Handle, ref len, null);
                if (res == ERROR_INSUFFICIENT_BUFFER && len > 0)
                {
                    var sb = new StringBuilder(len);
                    if (GetPackageFamilyName(p.Handle, ref len, sb) == 0)
                    {
                        return sb.ToString();
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        private static string ExtractAppInstallDirectory(string normalizedExePath)
        {
            if (string.IsNullOrWhiteSpace(normalizedExePath)) return string.Empty;
            try
            {
                string? dir = Path.GetDirectoryName(normalizedExePath);
                if (string.IsNullOrWhiteSpace(dir)) return string.Empty;

                // Do not group shared OS directories (System32, Windows, etc.)
                string winDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                if (!string.IsNullOrEmpty(winDir) && dir.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
                    return string.Empty;

                string progFiles = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
                string progFilesX86 = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
                if (dir.Equals(progFiles, StringComparison.OrdinalIgnoreCase) ||
                    dir.Equals(progFilesX86, StringComparison.OrdinalIgnoreCase))
                    return string.Empty;

                // For versioned folders like AppData\Local\Discord\app-1.0.9000 -> keep parent \Discord if meaningful, else dir
                var di = new DirectoryInfo(dir);
                if (di.Name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) && di.Parent != null)
                {
                    return di.Parent.FullName;
                }

                return dir;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsInternalFrameworkHelperWindow(string title, string className)
        {
            if (title.Equals("SystemResourceNotifyWindow", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("MediaContextNotificationWindow", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Default IME", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("CiceroUIWndFrame", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("TF_FloatingLangBar_WndTitle", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith("GDI+ Window", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith(".NET-BroadcastEventWindow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (className.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("CiceroUIWndFrame", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("CicLoaderWndClass", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("GDI+ Hook Window Class", StringComparison.OrdinalIgnoreCase) ||
                className.StartsWith(".NET-BroadcastEventWindow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsKnownAppWindowClass(string className)
        {
            if (string.IsNullOrWhiteSpace(className)) return false;
            foreach (var prefix in KnownDesktopAppWindowClassPrefixes)
            {
                if (className.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string ReadWindowTitle(IntPtr hWnd)
        {
            try
            {
                int len = GetWindowTextLength(hWnd);
                if (len <= 0 || len > 512) return string.Empty;
                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        private static string ReadWindowClass(IntPtr hWnd)
        {
            try
            {
                var sb = new StringBuilder(256);
                GetClassName(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        private static string NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string t = name.Trim();
            return t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
        }

        private static string NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try
            {
                return path.Trim('"', ' ').Replace('/', '\\');
            }
            catch { return string.Empty; }
        }

        #endregion

        #region Win32 Interop

        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint TB_BUTTONCOUNT = 0x0418;
        private const uint TB_GETBUTTON = 0x0417;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string? windowTitle);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetPackageFamilyName(IntPtr hProcess, ref int packageFamilyNameLength, StringBuilder? packageFamilyName);

        #endregion
    }
}
