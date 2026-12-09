#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BiosOptimizer.Core.Implementations.Startup;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Event-driven OS startup registration watcher combining Win32 RegNotifyChangeKeyValue
    /// (for HKCU/HKU Run, RunOnce, StartupApproved, AppModel\SystemAppData, HKLM Run/WOW6432Node, and Services)
    /// and FileSystemWatcher (for User/Common Startup folders and System32\Tasks).
    /// Eliminates blind polling lag when newly installed apps add startup entries or services.
    /// </summary>
    public sealed class StartupChangeWatcher : IDisposable
    {
        private readonly object _lock = new();
        private readonly List<FileSystemWatcher> _fsWatchers = new();
        private readonly List<RegistryWatchSlot> _regSlots = new();
        private readonly HashSet<string> _watchedLabels = new(StringComparer.OrdinalIgnoreCase);
        private Timer? _debounceTimer;
        private string _pendingReason = string.Empty;
        private DateTime _firstPendingSignalUtc = DateTime.MinValue;
        private bool _started;
        private bool _disposed;

        public event Action<string>? StartupChangeDetected;

        public bool IsActive { get { lock (_lock) return _started && !_disposed; } }
        public int WatchedRegistryKeysCount { get { lock (_lock) return _regSlots.Count; } }
        public int WatchedDirectoriesCount { get { lock (_lock) return _fsWatchers.Count; } }

        public string GetStatusSummary()
        {
            lock (_lock)
            {
                if (_disposed || !_started) return "Event Watcher: Inactive";
                return $"Event Watcher: Active ({_regSlots.Count} registry hives, {_fsWatchers.Count} directories)";
            }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed || _started) return;
                _started = true;

                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                var userSids = isSystem ? WindowsStartupRegistrar.GetInteractiveUserSids() : new List<string>();

                // 1. Registry watchers (HKLM)
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false, @"HKLM\Run");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", false, @"HKLM\RunOnce");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", false, @"HKLM\Policies\Run");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", false, @"HKLM\WOW6432Node\Run");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", false, @"HKLM\WOW6432Node\RunOnce");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", false, @"HKLM\StartupApproved\Run");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", false, @"HKLM\StartupApproved\Run32");
                TryAddRegistryWatch(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", false, @"HKLM\StartupApproved\StartupFolder");
                TryAddRegistryWatch(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services", true, @"HKLM\Services");

                // 2. Registry watchers (Interactive HKCU / HKU\<SID>)
                if (!isSystem)
                {
                    AddUserRegistryWatchers(Registry.CurrentUser, string.Empty, "HKCU");
                    TryAddDirectoryWatch(Environment.GetFolderPath(Environment.SpecialFolder.Startup), false, "StartupFolder(User)");
                }
                else
                {
                    foreach (string sid in userSids)
                    {
                        AddUserRegistryAndFolderWatchers(sid);
                    }
                }

                TryAddDirectoryWatch(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), false, "StartupFolder(Common)");
                TryAddDirectoryWatch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks"), true, "TaskScheduler");
            }
        }

        /// <summary>
        /// Dynamically attaches watchers for any newly signed-in interactive user SIDs without resetting existing watches.
        /// </summary>
        public void RefreshInteractiveUsers()
        {
            lock (_lock)
            {
                if (_disposed || !_started) return;
                if (!WindowsStartupRegistrar.IsRunningAsSystem()) return;
                foreach (string sid in WindowsStartupRegistrar.GetInteractiveUserSids())
                {
                    AddUserRegistryAndFolderWatchers(sid);
                }
            }
        }

        private void AddUserRegistryWatchers(RegistryKey hive, string sidPrefix, string labelPrefix)
        {
            string p(string sub) => string.IsNullOrEmpty(sidPrefix) ? sub : $@"{sidPrefix}\{sub}";
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Run"), false, $@"{labelPrefix}\Run");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\RunOnce"), false, $@"{labelPrefix}\RunOnce");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run"), false, $@"{labelPrefix}\Policies\Run");
            TryAddRegistryWatch(hive, p(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"), false, $@"{labelPrefix}\WOW6432Node\Run");
            TryAddRegistryWatch(hive, p(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce"), false, $@"{labelPrefix}\WOW6432Node\RunOnce");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"), false, $@"{labelPrefix}\StartupApproved\Run");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"), false, $@"{labelPrefix}\StartupApproved\Run32");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"), false, $@"{labelPrefix}\StartupApproved\StartupFolder");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp"), false, $@"{labelPrefix}\StartupApproved\StartupApp");
            TryAddRegistryWatch(hive, p(@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications"), true, $@"{labelPrefix}\BackgroundAccessApplications");
            TryAddRegistryWatch(hive, p(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData"), true, $@"{labelPrefix}\AppModel");
        }

        private void AddUserRegistryAndFolderWatchers(string sid)
        {
            AddUserRegistryWatchers(Registry.Users, sid, $@"HKU\{sid}");
            try
            {
                using var profKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", false);
                string? prof = profKey?.GetValue("ProfileImagePath") as string;
                if (!string.IsNullOrWhiteSpace(prof))
                {
                    string path = Path.Combine(prof, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
                    TryAddDirectoryWatch(path, false, $"StartupFolder(User:{sid})");
                }
            }
            catch { }
        }

        private void TryAddRegistryWatch(RegistryKey root, string subPath, bool watchSubtree, string label)
        {
            if (_watchedLabels.Contains($"REG|{label}")) return;
            try
            {
                var key = root.OpenSubKey(subPath, writable: false);
                if (key == null) return;

                var ev = new AutoResetEvent(false);
                var slot = new RegistryWatchSlot(key, ev, watchSubtree, label, OnRegistrySignal);
                if (slot.Arm())
                {
                    _regSlots.Add(slot);
                    _watchedLabels.Add($"REG|{label}");
                }
                else
                {
                    slot.Dispose();
                }
            }
            catch { }
        }

        private void TryAddDirectoryWatch(string? path, bool includeSubdirs, string label)
        {
            if (_watchedLabels.Contains($"DIR|{label}")) return;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
                var fsw = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = includeSubdirs,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.DirectoryName
                };
                FileSystemEventHandler onFs = (_, e) => SignalChange($"{label}: {e.Name ?? e.FullPath}");
                RenamedEventHandler onRen = (_, e) => SignalChange($"{label}: {e.Name ?? e.FullPath}");
                fsw.Created += onFs;
                fsw.Changed += onFs;
                fsw.Deleted += onFs;
                fsw.Renamed += onRen;
                fsw.EnableRaisingEvents = true;
                _fsWatchers.Add(fsw);
                _watchedLabels.Add($"DIR|{label}");
            }
            catch { }
        }

        private void OnRegistrySignal(RegistryWatchSlot slot)
        {
            lock (_lock)
            {
                if (_disposed || !_started) return;
                slot.Arm();
            }
            SignalChange($"Registry change detected in {slot.Label}");
        }

        private void SignalChange(string reason)
        {
            lock (_lock)
            {
                if (_disposed || !_started) return;
                _pendingReason = string.IsNullOrEmpty(_pendingReason)
                    ? reason
                    : (_pendingReason.Contains(reason, StringComparison.OrdinalIgnoreCase) ? _pendingReason : $"{_pendingReason}; {reason}");
                _debounceTimer ??= new Timer(FlushDebouncedChange, null, Timeout.Infinite, Timeout.Infinite);
                var now = DateTime.UtcNow;
                if (_firstPendingSignalUtc == DateTime.MinValue)
                {
                    _firstPendingSignalUtc = now;
                    _debounceTimer.Change(650, Timeout.Infinite);
                    return;
                }

                // Bound trailing debounce at 1500ms so continuous background registry/task writes cannot starve notification.
                int remainingMaxMs = Math.Max(0, 1500 - (int)(now - _firstPendingSignalUtc).TotalMilliseconds);
                if (remainingMaxMs > 0)
                {
                    _debounceTimer.Change(Math.Min(650, remainingMaxMs), Timeout.Infinite);
                }
            }
        }

        private void FlushDebouncedChange(object? _)
        {
            string reason;
            Action<string>? handler;
            lock (_lock)
            {
                if (_disposed || !_started) return;
                _firstPendingSignalUtc = DateTime.MinValue;
                reason = _pendingReason;
                _pendingReason = string.Empty;
                handler = StartupChangeDetected;
            }
            try { handler?.Invoke(reason); } catch { }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (!_started) return;
                _started = false;
                CleanupWatchersLocked();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _started = false;
                CleanupWatchersLocked();
            }
        }

        private void CleanupWatchersLocked()
        {
            _firstPendingSignalUtc = DateTime.MinValue;
            try { _debounceTimer?.Dispose(); } catch { }
            _debounceTimer = null;

            foreach (var w in _fsWatchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _fsWatchers.Clear();

            foreach (var slot in _regSlots)
            {
                try { slot.Dispose(); } catch { }
            }
            _regSlots.Clear();
            _watchedLabels.Clear();
        }

        private sealed class RegistryWatchSlot : IDisposable
        {
            private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
            private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

            private readonly RegistryKey _key;
            private readonly AutoResetEvent _event;
            private readonly bool _watchSubtree;
            private readonly Action<RegistryWatchSlot> _callback;
            private RegisteredWaitHandle? _waitHandle;
            private bool _disposed;

            public string Label { get; }

            public RegistryWatchSlot(RegistryKey key, AutoResetEvent ev, bool watchSubtree, string label, Action<RegistryWatchSlot> callback)
            {
                _key = key;
                _event = ev;
                _watchSubtree = watchSubtree;
                Label = label;
                _callback = callback;
            }

            public bool Arm()
            {
                if (_disposed) return false;
                try
                {
                    SafeRegistryHandle handle = _key.Handle;
                    if (handle.IsInvalid || handle.IsClosed) return false;

                    _waitHandle?.Unregister(null);
                    int rc = RegNotifyChangeKeyValue(
                        handle,
                        _watchSubtree,
                        REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET,
                        _event.SafeWaitHandle,
                        true);
                    if (rc != 0) return false;

                    _waitHandle = ThreadPool.RegisterWaitForSingleObject(
                        _event,
                        (state, timedOut) =>
                        {
                            if (!timedOut && !_disposed)
                                _callback(this);
                        },
                        null,
                        Timeout.Infinite,
                        executeOnlyOnce: true);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public void Dispose()
            {
                _disposed = true;
                try { _waitHandle?.Unregister(null); } catch { }
                _waitHandle = null;
                try { _event.Dispose(); } catch { }
                try { _key.Dispose(); } catch { }
            }

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern int RegNotifyChangeKeyValue(
                SafeRegistryHandle hKey,
                bool bWatchSubtree,
                uint dwNotifyFilter,
                SafeWaitHandle hEvent,
                bool fAsynchronous);
        }
    }
}
