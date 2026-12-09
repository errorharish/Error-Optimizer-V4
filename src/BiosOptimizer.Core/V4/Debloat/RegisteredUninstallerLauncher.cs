#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using Microsoft.Win32.SafeHandles;

namespace BiosOptimizer.Core.V4.Debloat
{
    /// <summary>
    /// Runs a registered uninstaller the way Programs and Features does: the vendor's argument text
    /// unchanged, its own UI, per-user uninstallers without elevation, and no time limit.
    /// </summary>
    internal static class RegisteredUninstallerLauncher
    {
        private sealed record Launched(int ProcessId, Func<bool> HasExited, Func<int> ExitCode, IDisposable Handle);

        internal static (string FileName, string Arguments) BuildLaunch(string filePath, string rawArguments)
        {
            string ext = Path.GetExtension(filePath);
            if (!ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
                return (filePath, rawArguments);

            // /s strips exactly the outer quote pair, leaving the script path and vendor arguments as registered.
            string inner = rawArguments.Length > 0 ? $"\"{filePath}\" {rawArguments}" : $"\"{filePath}\"";
            return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /c \"{inner}\"");
        }

        internal static async Task<UninstallExecResult> RunAsync(
            string filePath,
            string rawArguments,
            bool perUser,
            bool requireElevation,
            Func<bool> isStillRegistered,
            CancellationToken ct)
        {
            HostIsolation.DemandHostMutation($"launch registered uninstaller '{filePath}'");

            var (fileName, arguments) = BuildLaunch(filePath, rawArguments);
            try
            {
                var before = new HashSet<int>(SnapshotProcesses().Select(p => p.Pid));
                Launched? launched = null;
                if (perUser && !requireElevation && IsElevated())
                    launched = TryStartAsShellUser(fileName, arguments);
                launched ??= Start(fileName, arguments, requireElevation);
                if (launched == null)
                    return new UninstallExecResult(false, -1, "", "Failed to start uninstaller process.", false);

                using (launched.Handle)
                {
                    await WaitForUninstallerAsync(
                        launched.ProcessId, before, launched.HasExited, SnapshotProcesses,
                        isStillRegistered, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    int exit = launched.ExitCode();
                    return new UninstallExecResult(true, exit, "", "", false, exit is 3010 or 1641);
                }
            }
            catch (System.ComponentModel.Win32Exception wex) when (wex.NativeErrorCode == 1223)
            {
                return new UninstallExecResult(false, 1223, "", "Administrator elevation prompt (UAC) was cancelled by user (Win32 1223).", false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new UninstallExecResult(false, ex.HResult != 0 ? ex.HResult : -1, "", ex.Message, false);
            }
        }

        /// <summary>
        /// Waits for the launched process and, while the application is still registered, for the processes it
        /// started: NSIS and Inno uninstallers copy themselves to %TEMP% and exit at once. Nothing is ever killed.
        /// </summary>
        internal static async Task WaitForUninstallerAsync(
            int rootPid,
            IReadOnlySet<int> runningBeforeLaunch,
            Func<bool> rootExited,
            Func<IReadOnlyList<(int Pid, int ParentPid)>> snapshot,
            Func<bool> isStillRegistered,
            TimeSpan poll,
            CancellationToken ct)
        {
            var tree = new HashSet<int> { rootPid };
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                bool exited = rootExited();
                var processes = snapshot();

                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (var (pid, parent) in processes)
                    {
                        if (tree.Contains(parent) && !runningBeforeLaunch.Contains(pid) && tree.Add(pid))
                            grew = true;
                    }
                }

                if (exited && (!processes.Any(p => p.Pid != rootPid && tree.Contains(p.Pid)) || !isStillRegistered()))
                    return;

                await Task.Delay(poll, ct).ConfigureAwait(false);
            }
        }

        private static Launched? Start(string fileName, string arguments, bool requireElevation)
        {
            // ShellExecute lets the uninstaller's own manifest request elevation, as Control Panel does.
            var psi = new ProcessStartInfo { FileName = fileName, Arguments = arguments, UseShellExecute = true };
            if (requireElevation) psi.Verb = "runas";
            var process = Process.Start(psi);
            return process == null
                ? null
                : new Launched(process.Id, () => process.HasExited, () => process.ExitCode, process);
        }

        private static bool IsElevated()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>
        /// Starts with the desktop shell's non-elevated token. Returns null when that is not possible (no shell,
        /// a different user, or the uninstaller's manifest demands elevation) so the caller starts it normally.
        /// </summary>
        private static Launched? TryStartAsShellUser(string fileName, string arguments)
        {
            IntPtr window = GetShellWindow();
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out int shellPid) == 0) return null;

            using var shell = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, shellPid);
            if (shell.IsInvalid || !OpenProcessToken(shell, 0x0002 /* DUPLICATE */ | 0x0008 /* QUERY */, out var shellToken)) return null;
            using (shellToken)
            {
                using var me = WindowsIdentity.GetCurrent();
                using var them = new WindowsIdentity(shellToken.DangerousGetHandle());
                if (me.User == null || them.User == null || !me.User.Equals(them.User)) return null;

                if (!DuplicateTokenEx(shellToken, 0x000F01FF, IntPtr.Zero, 2, 1, out var primary)) return null;
                using (primary)
                {
                    var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
                    var commandLine = new StringBuilder($"\"{fileName}\" {arguments}".TrimEnd());
                    if (!CreateProcessWithTokenW(primary, 0, fileName, commandLine, 0, IntPtr.Zero, null, ref startup, out var info))
                        return null;

                    CloseHandle(info.hThread);
                    var handle = new SafeProcessHandle(info.hProcess, ownsHandle: true);
                    return new Launched(
                        info.dwProcessId,
                        () => WaitForSingleObject(handle, 0) == 0,
                        () => GetExitCodeProcess(handle, out uint code) ? unchecked((int)code) : -1,
                        handle);
                }
            }
        }

        private static IReadOnlyList<(int Pid, int ParentPid)> SnapshotProcesses()
        {
            var result = new List<(int, int)>();
            using var snapshot = CreateToolhelp32Snapshot(0x2 /* SNAPPROCESS */, 0);
            if (snapshot.IsInvalid) return result;

            var entry = new ProcessEntry32 { dwSize = Marshal.SizeOf<ProcessEntry32>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                result.Add((entry.th32ProcessID, entry.th32ParentProcessID));
            return result;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public int dwSize;
            public int cntUsage;
            public int th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public int th32ModuleID;
            public int cntThreads;
            public int th32ParentProcessID;
            public int pcPriClassBase;
            public int dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int cb;
            public IntPtr lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        private sealed class SnapshotHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SnapshotHandle() : base(true) { }
            protected override bool ReleaseHandle() => CloseHandle(handle);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(SnapshotHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(SnapshotHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr window, out int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out SafeAccessTokenHandle duplicate);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, int logonFlags, string applicationName, StringBuilder commandLine, int creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
