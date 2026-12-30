#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Startup
{
    [SupportedOSPlatform("windows")]
    public class WindowsStartupRegistrar
    {
        private static readonly Lazy<WindowsStartupRegistrar> _instance = new(() => new WindowsStartupRegistrar());
        public static WindowsStartupRegistrar Instance => _instance.Value;

        public const string AuthoritativeEntryName = "ERROR OPTIMIZER V4";
        private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunOnceRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
        private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string StartupApprovedRun32KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";

        private static readonly string[] LegacyDuplicateNames = new[]
        {
            "ERROR OPTIMIZER PROTOTYPE",
            "Error Optimizer Prototype",
            "Error Optimizer",
            "Error Optimizer V4",
            "Error Optimizer Startup",
            "Error Optimizer Startup 2",
            "Error Optimizer (1)",
            "ErrorOptimizer",
            "ErrorOptimizer.exe",
            "Error Optimizer V3",
            "ErrorOptimizerV3",
            "BiosOptimizer",
            "Bios Optimizer",
            "BiosOptimizer.exe",
            "BiosOptimizer.GUI",
            "BiosOptimizer.GUI.exe"
        };

        public static bool IsRunningAsSystem()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.IsSystem;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Optional test hooks for HKCU Run key standalone startup operations.</summary>
        internal static Func<string, string, bool>? UserRunWriterForTests;
        internal static Func<string?>? UserRunReaderForTests;
        internal static Func<bool>? UserRunRemoverForTests;

        public static bool IsUserProfileSid(string? sid)
        {
            if (string.IsNullOrWhiteSpace(sid) || sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                return false;
            return sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ||
                   sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase);
        }

        public static List<string> GetInteractiveUserSids()
        {
            var sids = new List<string>();
            try
            {
                using var usersKey = Registry.Users;
                foreach (var subKeyName in usersKey.GetSubKeyNames())
                {
                    if (IsUserProfileSid(subKeyName))
                    {
                        sids.Add(subKeyName);
                    }
                }
            }
            catch { }
            return sids;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static string GetActiveConsoleSessionSid()
        {
            try
            {
                uint consoleSessionId = WTSGetActiveConsoleSessionId();
                if (consoleSessionId == 0xFFFFFFFF) return "";

                foreach (var proc in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        if ((uint)proc.SessionId == consoleSessionId)
                        {
                            if (OpenProcessToken(proc.Handle, 0x0008 /* TOKEN_QUERY */, out IntPtr hToken))
                            {
                                using var winId = new WindowsIdentity(hToken);
                                CloseHandle(hToken);
                                return winId.User?.Value ?? "";
                            }
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch { }
            return "";
        }

        public static bool CheckPolicyBlocking(out string reason)
        {
            reason = "";
            try
            {
                // Check HKCU Policy
                using (var polKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", false))
                {
                    if (polKey != null)
                    {
                        var disUser = polKey.GetValue("DisableCurrentUserRun");
                        if (disUser is int i && i == 1)
                        {
                            reason = "Group Policy 'DisableCurrentUserRun' is actively enforced under HKCU.";
                            return true;
                        }
                    }
                }

                // Check HKLM Policy
                using (var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var polKey = hklm64.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", false))
                {
                    if (polKey != null)
                    {
                        var disUser = polKey.GetValue("DisableCurrentUserRun");
                        if (disUser is int i && i == 1)
                        {
                            reason = "Group Policy 'DisableCurrentUserRun' is actively enforced under HKLM.";
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        public WindowsStartupInfo GetStartupInfo()
        {
            // Reconcile and clean any stale/duplicate registrations first
            ReconcileAndCleanAllDuplicates();

            var info = new WindowsStartupInfo
            {
                EntryName = AuthoritativeEntryName,
                SourceKey = @"HKCU\" + RunRegistryKeyPath
            };

            // Check Policy Block first
            if (CheckPolicyBlocking(out string policyReason))
            {
                info.Status = WindowsStartupRegistrationStatus.BlockedByPolicy;
                info.IsEnabled = false;
                info.DetailMessage = policyReason;
                StartupSelfDiagnosticTracker.Instance.RecordRegistrationState(false, info.DisplayStatus, isBlocked: true, blockedReason: policyReason);
                return info;
            }

            try
            {
                // The elevated logon task is authoritative; a Run entry is only a legacy leftover.
                var task = ElevatedLogonTask.Query();
                if (task.Exists)
                {
                    ApplyTaskState(task, info);
                    StartupSelfDiagnosticTracker.Instance.RecordRegistrationState(info.IsEnabled, info.DisplayStatus, isBlocked: false, blockedReason: "");
                    return info;
                }

                // Attempt read from CurrentUser HKCU Run (Standalone mode) first if test hook or Run key is present
                bool found = TryReadUserRunEntry(info);

                // If not found in CurrentUser and running as SYSTEM, attempt read from interactive user SID
                if (!found && IsRunningAsSystem())
                {
                    foreach (var sid in GetInteractiveUserSids())
                    {
                        using var userRoot = Registry.Users.OpenSubKey(sid, false);
                        if (userRoot != null && TryReadStartupFromRoot(userRoot, info))
                        {
                            info.SourceKey = $@"HKEY_USERS\{sid}\" + RunRegistryKeyPath;
                            break;
                        }
                    }
                }

                StartupSelfDiagnosticTracker.Instance.RecordRegistrationState(
                    info.IsEnabled,
                    info.DisplayStatus,
                    isBlocked: info.Status == WindowsStartupRegistrationStatus.BlockedByPolicy,
                    blockedReason: info.Status == WindowsStartupRegistrationStatus.BlockedByPolicy ? info.DetailMessage : "");

                return info;
            }
            catch (UnauthorizedAccessException ex)
            {
                info.Status = WindowsStartupRegistrationStatus.AccessDenied;
                info.DetailMessage = $"Access denied to registry: {ex.Message}";
                return info;
            }
            catch (Exception ex)
            {
                info.Status = WindowsStartupRegistrationStatus.NotConfigured;
                info.DetailMessage = $"Registry read error: {ex.Message}";
                return info;
            }
        }

        private static void ApplyTaskState(ElevatedLogonTask.TaskState task, WindowsStartupInfo info)
        {
            info.SourceKey = @"Task Scheduler\" + ElevatedLogonTask.TaskName;
            info.ExePath = task.ExePath;
            info.Arguments = task.Arguments;

            if (!File.Exists(task.ExePath))
            {
                info.Status = WindowsStartupRegistrationStatus.CorruptedOrMissingExe;
                info.IsEnabled = false;
                info.DetailMessage = $"Registered path '{task.ExePath}' does not exist on disk.";
            }
            else if (!task.Enabled)
            {
                info.Status = WindowsStartupRegistrationStatus.ExternalChangeDetectedDisabled;
                info.IsEnabled = false;
                info.DetailMessage = "Application startup task was disabled externally in Task Scheduler.";
            }
            else
            {
                info.Status = WindowsStartupRegistrationStatus.VerifiedEnabled;
                info.IsEnabled = true;
                info.DetailMessage = "Elevated Windows logon task is registered, verified, and enabled.";
            }
        }

        /// <summary>
        /// Authoritatively synchronizes OS startup state to the user's saved preferences
        /// without overwriting or modifying saved settings.
        /// </summary>
        public bool SynchronizeSavedStartupState(bool startWithWindows, bool startMinimized, string? exePath)
        {
            ReconcileAndCleanAllDuplicates();

            if (!startWithWindows)
            {
                bool taskRemoved = ElevatedLogonTask.Unregister();
                RemoveLegacyRunEntry();
                return taskRemoved;
            }

            string resolvedExe = ResolveInstalledOrLocalExePath(exePath);
            if (!IsValidDesktopExecutablePath(resolvedExe))
            {
                return false;
            }

            string desiredArgs = startMinimized ? "--startup-background" : "--startup";
            if (ElevatedLogonTask.IsProtectedInstallPath(resolvedExe))
            {
                var task = ElevatedLogonTask.Query();
                if (task.Exists &&
                    task.Enabled &&
                    string.Equals(task.ExePath, resolvedExe, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(task.Arguments, desiredArgs, StringComparison.OrdinalIgnoreCase))
                {
                    RemoveLegacyRunEntry();
                    return true;
                }
            }
            else
            {
                var currentInfo = new WindowsStartupInfo { EntryName = AuthoritativeEntryName };
                if (!ElevatedLogonTask.Query().Exists &&
                    TryReadUserRunEntry(currentInfo) &&
                    currentInfo.IsEnabled &&
                    string.Equals(currentInfo.ExePath, resolvedExe, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(currentInfo.Arguments, desiredArgs, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return ConfigureStartup(true, startMinimized, resolvedExe);
        }

        /// <summary>
        /// Upgrade path: reconciles OS startup strictly to saved user preferences without overwriting them.
        /// </summary>
        public bool MigrateToElevatedLogonTask(bool startWithWindows, bool startMinimized, string? exePath)
            => SynchronizeSavedStartupState(startWithWindows, startMinimized, exePath);

        private static bool TryReadStartupFromRoot(RegistryKey rootKey, WindowsStartupInfo info)
        {
            using var runKey = rootKey.OpenSubKey(RunRegistryKeyPath, false);
            if (runKey == null) return false;

            var val = runKey.GetValue(AuthoritativeEntryName);
            if (val == null)
            {
                info.Status = WindowsStartupRegistrationStatus.DisabledByUser;
                info.IsEnabled = false;
                info.DetailMessage = "Startup entry is not registered.";
                return false;
            }

            string commandLine = val.ToString() ?? "";
            string exePath = ExtractExePath(commandLine);
            string args = ExtractArgs(commandLine);

            info.ExePath = exePath;
            info.Arguments = args;

            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                info.Status = WindowsStartupRegistrationStatus.CorruptedOrMissingExe;
                info.IsEnabled = false;
                info.DetailMessage = $"Registered path '{exePath}' does not exist on disk.";
                return true;
            }

            // Check Task Manager StartupApproved state
            using var approvedKey = rootKey.OpenSubKey(StartupApprovedRunKeyPath, false);
            if (approvedKey != null)
            {
                var approvedVal = approvedKey.GetValue(AuthoritativeEntryName) as byte[];
                if (approvedVal != null && approvedVal.Length > 0)
                {
                    if (approvedVal[0] == 0x03 || approvedVal[0] == 0x01 || (approvedVal[0] & 1) != 0)
                    {
                        info.Status = WindowsStartupRegistrationStatus.ExternalChangeDetectedDisabled;
                        info.IsEnabled = false;
                        info.DetailMessage = "Application startup was disabled externally by user via Windows Task Manager.";
                        return true;
                    }
                }
            }

            info.Status = WindowsStartupRegistrationStatus.VerifiedEnabled;
            info.IsEnabled = true;
            info.DetailMessage = "Real Windows startup entry is registered, verified, and enabled.";
            return true;
        }

        public sealed record StartupTransactionResult(
            bool Success,
            bool IsEnabled,
            bool StartMinimized,
            string? ExePath,
            string? ErrorMessage,
            WindowsStartupInfo Info);

        public StartupTransactionResult ConfigureStartupTransactional(
            bool enable,
            bool startMinimized,
            string? preferredExePath = null)
        {
            var priorSettings = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
            var priorInfo = GetStartupInfo();
            string resolvedExe = ResolveInstalledOrLocalExePath(preferredExePath ?? priorSettings.HostExecutablePath);

            if (enable && !IsValidDesktopExecutablePath(resolvedExe))
            {
                string err = "Startup registration failed: valid desktop executable path could not be resolved.";
                AuditLogManager.Write("Startup", "ConfigureStartup", "Failed", err);
                return new StartupTransactionResult(false, priorInfo.IsEnabled, priorSettings.StartMinimized, priorInfo.ExePath, err, priorInfo);
            }

            bool configured = ConfigureStartup(enable, startMinimized, string.IsNullOrWhiteSpace(resolvedExe) ? preferredExePath : resolvedExe);
            var afterInfo = GetStartupInfo();

            if (!configured || afterInfo.Status == WindowsStartupRegistrationStatus.BlockedByPolicy || afterInfo.IsEnabled != enable)
            {
                string? registrationError = configured ? null : LastRegistrationError;

                // Best-effort rollback of registry mutation so OS state and persisted config stay aligned
                try
                {
                    if (priorInfo.Status != WindowsStartupRegistrationStatus.BlockedByPolicy)
                    {
                        ConfigureStartup(priorInfo.IsEnabled, priorSettings.StartMinimized, priorSettings.HostExecutablePath);
                    }
                }
                catch { }

                var rolledBackInfo = GetStartupInfo();
                string err = !string.IsNullOrWhiteSpace(registrationError)
                    ? registrationError!
                    : !string.IsNullOrWhiteSpace(afterInfo.DetailMessage)
                    ? afterInfo.DetailMessage

                    : (afterInfo.Status == WindowsStartupRegistrationStatus.BlockedByPolicy
                        ? "Windows Group Policy blocks startup registration."
                        : "Registry read-back verification failed after startup update.");
                AuditLogManager.Write("Startup", "ConfigureStartup", "Failed", err);
                return new StartupTransactionResult(false, rolledBackInfo.IsEnabled, priorSettings.StartMinimized, rolledBackInfo.ExePath, err, rolledBackInfo);
            }

            // Persist settings ONLY after verified registry commit
            priorSettings.StartWithWindows = afterInfo.IsEnabled;
            priorSettings.StartMinimized = startMinimized;
            if (IsValidDesktopExecutablePath(resolvedExe))
            {
                priorSettings.HostExecutablePath = resolvedExe;
            }
            var saved = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.Save(priorSettings);

            AuditLogManager.Write("Startup", "ConfigureStartup", "OK",
                $"Verified startup registration enabled={saved.StartWithWindows}, minimized={saved.StartMinimized}, exe='{resolvedExe}'.");
            return new StartupTransactionResult(true, saved.StartWithWindows, saved.StartMinimized, afterInfo.ExePath, null, afterInfo);
        }

        public bool ConfigureStartup(bool enable, bool startMinimized = true)
            => ConfigureStartup(enable, startMinimized, null);

        public bool ConfigureStartup(bool enable, bool startMinimized, string? preferredExePath)
        {
            try
            {
                ReconcileAndCleanAllDuplicates();

                if (enable)
                {
                    if (CheckPolicyBlocking(out string polReason))
                    {
                        LastRegistrationError = polReason;
                        return false;
                    }

                    string exePath = ResolveInstalledOrLocalExePath(preferredExePath);
                    if (!IsValidDesktopExecutablePath(exePath))
                    {
                        LastRegistrationError = "Startup registration failed: valid desktop executable path could not be resolved.";
                        return false;
                    }

                    string desiredArgs = startMinimized ? "--startup-background" : "--startup";
                    if (ElevatedLogonTask.IsProtectedInstallPath(exePath))
                    {
                        if (!ElevatedLogonTask.Register(exePath, desiredArgs))
                        {
                            LastRegistrationError = "Windows refused to create the startup task. Run the application as administrator.";
                            return false;
                        }
                        RemoveLegacyRunEntry();
                    }
                    else
                    {
                        ElevatedLogonTask.Unregister();
                        if (!WriteUserRunEntry(exePath, desiredArgs))
                        {
                            LastRegistrationError = "Windows refused to register per-user startup entry.";
                            return false;
                        }
                    }
                }
                else
                {
                    bool taskRemoved = ElevatedLogonTask.Unregister();
                    bool runRemoved = RemoveLegacyRunEntry();
                    if (!taskRemoved || !runRemoved)
                    {
                        LastRegistrationError = "Windows refused to remove the startup registration.";
                        return false;
                    }
                }

                LastRegistrationError = null;

                var info = GetStartupInfo();
                StartupSelfDiagnosticTracker.Instance.RecordRegistrationState(
                    info.IsEnabled,
                    info.DisplayStatus,
                    isBlocked: info.Status == WindowsStartupRegistrationStatus.BlockedByPolicy,
                    blockedReason: info.Status == WindowsStartupRegistrationStatus.BlockedByPolicy ? info.DetailMessage : "");

                return info.Status != WindowsStartupRegistrationStatus.BlockedByPolicy &&
                    info.IsEnabled == enable;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Why the last registration attempt failed, for user-facing messages.</summary>
        public string? LastRegistrationError { get; private set; }

        private static bool TryReadUserRunEntry(WindowsStartupInfo info)
        {
            if (UserRunReaderForTests != null)
            {
                string? cmd = UserRunReaderForTests();
                if (string.IsNullOrWhiteSpace(cmd))
                    return false;
                info.SourceKey = @"HKCU\" + RunRegistryKeyPath;
                info.ExePath = ExtractExePath(cmd);
                info.Arguments = ExtractArgs(cmd);
                info.IsEnabled = !string.IsNullOrWhiteSpace(info.ExePath) && File.Exists(info.ExePath);
                info.Status = info.IsEnabled
                    ? WindowsStartupRegistrationStatus.VerifiedEnabled
                    : WindowsStartupRegistrationStatus.CorruptedOrMissingExe;
                info.DetailMessage = info.IsEnabled
                    ? "Per-user standalone Windows startup entry is registered and enabled."
                    : $"Registered path '{info.ExePath}' does not exist on disk.";
                return true;
            }

            return TryReadStartupFromRoot(Registry.CurrentUser, info);
        }

        private static bool WriteUserRunEntry(string exePath, string arguments)
        {
            string cmd = $"\"{exePath}\" {arguments}".Trim();
            if (UserRunWriterForTests != null)
                return UserRunWriterForTests(exePath, arguments);

            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("HKCU startup Run entry");
            try
            {
                using var runKey = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath, true);
                if (runKey == null) return false;
                runKey.SetValue(AuthoritativeEntryName, cmd, RegistryValueKind.String);

                using var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunKeyPath, true);
                approvedKey?.SetValue(AuthoritativeEntryName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool RemoveLegacyRunEntry()
        {
            if (UserRunRemoverForTests != null)
                return UserRunRemoverForTests();

            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, true);
                if (runKey?.GetValue(AuthoritativeEntryName) != null)
                {
                    BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("HKCU startup Run removal");
                    runKey.DeleteValue(AuthoritativeEntryName, false);
                }
                using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, true);
                if (approvedKey?.GetValue(AuthoritativeEntryName) != null)
                {
                    BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("HKCU StartupApproved removal");
                    approvedKey.DeleteValue(AuthoritativeEntryName, false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsValidDesktopExecutablePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return false;
            string fileName = Path.GetFileName(path);
            if (fileName.Equals("BiosOptimizer.Service.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("BiosOptimizer.CLI.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        public static string ResolveInstalledOrLocalExePath(string? preferredExePath = null)
        {
            try
            {
                if (IsValidDesktopExecutablePath(preferredExePath))
                {
                    return preferredExePath!;
                }

                // 0. Check UnifiedSettingsStore persisted HostExecutablePath (set by V4 host)
                try
                {
                    string? storedHost = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe().HostExecutablePath;
                    if (IsValidDesktopExecutablePath(storedHost))
                        return storedHost!;
                }
                catch { }

                // 0b. Check ERROR OPTIMIZER V4.exe beside current binary OR parent dir (e.g., core\BiosOptimizer.Service.exe)
                string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string baseV4 = Path.Combine(baseDir, "ERROR OPTIMIZER V4.exe");
                if (File.Exists(baseV4))
                    return baseV4;

                DirectoryInfo? parentDir = Directory.GetParent(baseDir);
                if (parentDir != null)
                {
                    string parentV4 = Path.Combine(parentDir.FullName, "ERROR OPTIMIZER V4.exe");
                    if (File.Exists(parentV4))
                        return parentV4;
                }

                // 1. Check HKLM 64-bit Registry Install Location from Inno Setup (current + legacy keys)
                using (var hklmBase64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (var hklmKey = hklmBase64.OpenSubKey(@"Software\Error Optimizer", false) ??
                                         hklmBase64.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Error Optimizer_is1", false) ??
                                         hklmBase64.OpenSubKey(@"Software\Error Optimizer V3", false) ??
                                         hklmBase64.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Error Optimizer V3_is1", false))
                    {
                        if (hklmKey != null)
                        {
                            string? installLoc = (hklmKey.GetValue("InstallLocation") ?? hklmKey.GetValue("Inno Setup: App Path")) as string;
                            if (!string.IsNullOrWhiteSpace(installLoc))
                            {
                                string v4Exe = Path.Combine(installLoc.Trim().Trim('"'), "ERROR OPTIMIZER V4.exe");
                                if (File.Exists(v4Exe))
                                    return v4Exe;

                                string legacyExe = Path.Combine(installLoc.Trim().Trim('"'), "ErrorOptimizer.exe");
                                if (File.Exists(legacyExe))
                                    return legacyExe;
                            }

                            string? servicePath = hklmKey.GetValue("ServicePath") as string;
                            if (!string.IsNullOrWhiteSpace(servicePath))
                            {
                                string? svcDir = Path.GetDirectoryName(servicePath.Trim().Trim('"'));
                                string? appDir = svcDir != null ? Directory.GetParent(svcDir)?.FullName : null;
                                if (!string.IsNullOrWhiteSpace(appDir))
                                {
                                    string v4FromSvc = Path.Combine(appDir, "ERROR OPTIMIZER V4.exe");
                                    if (File.Exists(v4FromSvc))
                                        return v4FromSvc;
                                }
                            }
                        }
                    }
                }

                // 2. Check standard 64-bit Program Files installation path
                string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pfV4 = Path.Combine(progFiles, "Error Optimizer V4", "ERROR OPTIMIZER V4.exe");
                if (File.Exists(pfV4)) return pfV4;
                string pfLegacy = Path.Combine(progFiles, "Error Optimizer", "ERROR OPTIMIZER V4.exe");
                if (File.Exists(pfLegacy))
                    return pfLegacy;

                string pfExe = Path.Combine(progFiles, "Error Optimizer V3", "ErrorOptimizer.exe");
                if (File.Exists(pfExe))
                {
                    return pfExe;
                }

                string pfAltExe = Path.Combine(progFiles, "Error Optimizer", "ErrorOptimizer.exe");
                if (File.Exists(pfAltExe))
                {
                    return pfAltExe;
                }

                // 3. Check 32-bit Program Files fallback
                string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(progFilesX86))
                {
                    string pf86Exe = Path.Combine(progFilesX86, "Error Optimizer V3", "ErrorOptimizer.exe");
                    if (File.Exists(pf86Exe))
                    {
                        return pf86Exe;
                    }
                }

                // 4. Check Per-User Local AppData Programs fallback
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string localUserExe = Path.Combine(localAppData, "Programs", "Error Optimizer V3", "ErrorOptimizer.exe");
                    if (File.Exists(localUserExe))
                    {
                        return localUserExe;
                    }
                }

                // 5. Current executing process path
                string currentPath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrWhiteSpace(currentPath) &&
                    (Path.GetFileName(currentPath).Equals("ERROR OPTIMIZER V4.exe", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(currentPath).Equals("ErrorOptimizer.exe", StringComparison.OrdinalIgnoreCase)) &&
                    File.Exists(currentPath))
                {
                    return currentPath;
                }

                // 6. Base directory of current AppDomain
                string baseDirExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ErrorOptimizer.exe");
                if (File.Exists(baseDirExe))
                {
                    return baseDirExe;
                }

                if (IsValidDesktopExecutablePath(currentPath))
                {
                    return currentPath;
                }
            }
            catch { }

            return "";
        }

        public void ReconcileAndCleanAllDuplicates()
        {
            CleanupDuplicateEntries();
            CleanupHklmRunEntries();
            CleanupStartupFolders();
            CleanupLegacyScheduledTasks();
        }

        public void CleanupDuplicateEntries()
        {
            try
            {
                // 1. Clean HKCU Run
                CleanUserHiveDuplicates(Registry.CurrentUser);

                // 2. If running as SYSTEM or elevated, clean across all interactive users
                if (IsRunningAsSystem())
                {
                    foreach (var sid in GetInteractiveUserSids())
                    {
                        try
                        {
                            using var userRoot = Registry.Users.OpenSubKey(sid, true);
                            if (userRoot != null)
                            {
                                CleanUserHiveDuplicates(userRoot);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static void CleanUserHiveDuplicates(RegistryKey rootKey)
        {
            try
            {
                // 1. Clean Run Key
                using var runKey = rootKey.CreateSubKey(RunRegistryKeyPath, true);
                if (runKey != null)
                {
                    var valueNames = runKey.GetValueNames();
                    foreach (var name in valueNames)
                    {
                        if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue; // Keep authoritative entry
                        }

                        bool isLegacyName = LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase));
                        string? valStr = runKey.GetValue(name)?.ToString() ?? "";
                        bool pointsToUs = valStr.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                                          valStr.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase);

                        if (isLegacyName || pointsToUs)
                        {
                            try { runKey.DeleteValue(name, false); } catch { }
                        }
                    }
                }

                // 2. Clean StartupApproved\Run
                using var approvedKey = rootKey.CreateSubKey(StartupApprovedRunKeyPath, true);
                if (approvedKey != null)
                {
                    var approvedNames = approvedKey.GetValueNames();
                    foreach (var name in approvedNames)
                    {
                        if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)))
                        {
                            try { approvedKey.DeleteValue(name, false); } catch { }
                        }
                    }
                }

                // 3. Clean RunOnce
                using var runOnceKey = rootKey.CreateSubKey(RunOnceRegistryKeyPath, true);
                if (runOnceKey != null)
                {
                    foreach (var name in runOnceKey.GetValueNames())
                    {
                        string? valStr = runOnceKey.GetValue(name)?.ToString() ?? "";
                        if (LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)) ||
                            valStr.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                            valStr.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase))
                        {
                            try { runOnceKey.DeleteValue(name, false); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        private static void CleanupHklmRunEntries()
        {
            try
            {
                // Clean HKLM Run (64-bit)
                using (var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (var hklmRun = hklm64.OpenSubKey(RunRegistryKeyPath, true))
                    {
                        if (hklmRun != null)
                        {
                            foreach (var name in hklmRun.GetValueNames())
                            {
                                string? valStr = hklmRun.GetValue(name)?.ToString() ?? "";
                                if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase) ||
                                    LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)) ||
                                    valStr.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                                    valStr.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase))
                                {
                                    try { hklmRun.DeleteValue(name, false); } catch { }
                                }
                            }
                        }
                    }

                    // Clean HKLM StartupApproved\Run
                    using (var hklmApproved = hklm64.OpenSubKey(StartupApprovedRunKeyPath, true))
                    {
                        if (hklmApproved != null)
                        {
                            foreach (var name in hklmApproved.GetValueNames())
                            {
                                if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase) ||
                                    LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)))
                                {
                                    try { hklmApproved.DeleteValue(name, false); } catch { }
                                }
                            }
                        }
                    }
                }

                // Clean HKLM Run (32-bit WOW6432Node)
                using (var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
                {
                    using (var hklmRun32 = hklm32.OpenSubKey(RunRegistryKeyPath, true))
                    {
                        if (hklmRun32 != null)
                        {
                            foreach (var name in hklmRun32.GetValueNames())
                            {
                                string? valStr = hklmRun32.GetValue(name)?.ToString() ?? "";
                                if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase) ||
                                    LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)) ||
                                    valStr.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                                    valStr.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase))
                                {
                                    try { hklmRun32.DeleteValue(name, false); } catch { }
                                }
                            }
                        }
                    }

                    using (var hklmApp32 = hklm32.OpenSubKey(StartupApprovedRun32KeyPath, true))
                    {
                        if (hklmApp32 != null)
                        {
                            foreach (var name in hklmApp32.GetValueNames())
                            {
                                if (string.Equals(name, AuthoritativeEntryName, StringComparison.OrdinalIgnoreCase) ||
                                    LegacyDuplicateNames.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase)))
                                {
                                    try { hklmApp32.DeleteValue(name, false); } catch { }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void CleanupStartupFolders()
        {
            try
            {
                // 1. User Startup folder
                string userStartup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (Directory.Exists(userStartup))
                {
                    var lnkFiles = Directory.GetFiles(userStartup, "*.lnk", SearchOption.TopDirectoryOnly);
                    foreach (var file in lnkFiles)
                    {
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.Contains("Error Optimizer", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }

                // 2. Common Startup folder (All Users)
                string commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
                if (Directory.Exists(commonStartup))
                {
                    var commonLnkFiles = Directory.GetFiles(commonStartup, "*.lnk", SearchOption.TopDirectoryOnly);
                    foreach (var file in commonLnkFiles)
                    {
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.Contains("Error Optimizer", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        private static void CleanupLegacyScheduledTasks()
        {
            try
            {
                ExportAndDeleteScheduledTask(@"\ErrorOptimizer\SmartAutoOptimizeTask", "SmartAutoOptimizeTask_legacy_export.xml");

                var legacyTasks = new[]
                {
                    "SmartAutoOptimizeTask",
                    @"\ErrorOptimizer\StartupTask",
                    "ErrorOptimizerStartup",
                    "BiosOptimizerStartup"
                };

                foreach (var task in legacyTasks)
                {
                    RunSchtasksSilent($"/delete /tn \"{task}\" /f");
                }
            }
            catch { }
        }

        public static void ExportAndDeleteScheduledTask(string taskName, string exportFileName)
        {
            try
            {
                var (qCode, xmlOut) = RunSchtasksSilent($"/query /tn \"{taskName}\" /xml");
                if (qCode == 0 && !string.IsNullOrWhiteSpace(xmlOut) && xmlOut.Contains("<Task", StringComparison.OrdinalIgnoreCase))
                {
                    string backupDir = BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory("backups");
                    Directory.CreateDirectory(backupDir);
                    string exportPath = Path.Combine(backupDir, exportFileName);
                    if (!File.Exists(exportPath))
                    {
                        File.WriteAllText(exportPath, xmlOut);
                    }
                    RunSchtasksSilent($"/delete /tn \"{taskName}\" /f");
                }
            }
            catch { }
        }

        private static (int ExitCode, string Output) RunSchtasksSilent(string arguments)
        {
            try
            {
                using var p = new Process();
                p.StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                p.Start();
                string stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(1500);
                return (p.ExitCode, stdout);
            }
            catch
            {
                return (-1, string.Empty);
            }
        }

        private static string ExtractExePath(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return "";
            string clean = commandLine.Trim();

            if (clean.StartsWith("\""))
            {
                int nextQuote = clean.IndexOf('"', 1);
                if (nextQuote > 1)
                {
                    clean = clean.Substring(1, nextQuote - 1);
                }
            }
            else
            {
                int exeIdx = clean.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0)
                {
                    clean = clean.Substring(0, exeIdx + 4);
                }
                else
                {
                    int spaceIdx = clean.IndexOf(' ');
                    if (spaceIdx > 0)
                    {
                        clean = clean.Substring(0, spaceIdx);
                    }
                }
            }

            try
            {
                clean = Environment.ExpandEnvironmentVariables(clean).Trim();
            }
            catch { }

            return clean;
        }

        private static string ExtractArgs(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return "";
            string clean = commandLine.Trim();

            if (clean.StartsWith("\""))
            {
                int nextQuote = clean.IndexOf('"', 1);
                if (nextQuote > 1 && nextQuote < clean.Length - 1)
                {
                    return clean.Substring(nextQuote + 1).Trim();
                }
            }
            else
            {
                int spaceIdx = clean.IndexOf(' ');
                if (spaceIdx > 0 && spaceIdx < clean.Length - 1)
                {
                    return clean.Substring(spaceIdx + 1).Trim();
                }
            }

            return "";
        }
    }
}
