#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using BiosOptimizer.Core.Services;

namespace BiosOptimizer.Core.V4.Debloat
{
    /// <summary>
    /// Resolves the interactive console user and provides the two supported ways of running work in that
    /// user's context from a Session 0 (LocalSystem) service:
    ///   1. thread impersonation with the user's duplicated impersonation token, and
    ///   2. a child process launched with the user's duplicated primary token (CreateProcessAsUserW).
    /// Per-user AppX deployment (Remove-Package / Remove-AppxPackage semantics) is bound to the caller's
    /// user token; calling it as LocalSystem in Session 0 is what returns 0x80070005 (E_ACCESSDENIED).
    /// </summary>
    internal static class InteractiveUserContext
    {
        private const uint TOKEN_QUERY = 0x0008;
        private const uint TOKEN_DUPLICATE = 0x0002;
        private const uint TOKEN_IMPERSONATE = 0x0004;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_ALL_ACCESS = 0x000F01FF;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int TokenImpersonation = 2;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const uint CREATE_NO_WINDOW = 0x08000000;

        private const int WTSUserName = 5;
        private const int WTSDomainName = 7;
        private const int WTSConnectState = 8;
        private const int WTSActive = 0;
        private const int WTSShadow = 3;
        private const int ERROR_SUCCESS = 0;
        private const int ERROR_NOT_ALL_ASSIGNED = 1300;

        internal sealed record SessionInfo(string Sid, int SessionId, string? UserName, bool IsCurrentProcessUser);

        internal sealed record ProcessOutcome(bool Started, int ExitCode, string StandardError, string Diagnostics, int Win32Error);

        private sealed class RevertScope : IDisposable
        {
            private readonly Action _revert;
            private int _disposed;

            internal RevertScope(Action revert) => _revert = revert;

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try { _revert(); } catch { }
            }
        }

        internal static bool IsRunningAsSystem()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return id.IsSystem;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True only when this process *is* the interactive user. A service account that is merely elevated or
        /// a member of Administrators is not the user: per-user AppX deployment must then happen in the user's
        /// own token, never in the caller's.
        /// </summary>
        internal static bool IsCurrentProcessTheInteractiveUser(string? sid)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(sid)) return false;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return id.User is { } current && string.Equals(current.Value, sid, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        internal static string CurrentIdentityName()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return string.IsNullOrWhiteSpace(id.Name) ? Environment.UserName : id.Name;
            }
            catch
            {
                return Environment.UserName;
            }
        }

        /// <summary>
        /// Enables only the minimum token privileges required by the upcoming Windows API call:
        ///   - CreateProcessAsUserW: SeAssignPrimaryTokenPrivilege, SeIncreaseQuotaPrivilege
        ///   - SetThreadToken (impersonation): SeImpersonatePrivilege
        /// Never enables SeTcbPrivilege or SeDebugPrivilege. Explicitly rejects ERROR_NOT_ALL_ASSIGNED (1300).
        /// </summary>
        private static int EnableTokenPrivileges(params string[] privilegeNames)
        {
            if (!OperatingSystem.IsWindows() || privilegeNames == null || privilegeNames.Length == 0)
                return 0;

            int enabledCount = 0;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr processToken))
                return 0;

            try
            {
                foreach (string priv in privilegeNames)
                {
                    if (TryEnablePrivilege(processToken, priv))
                        enabledCount++;
                }
            }
            finally
            {
                CloseHandle(processToken);
            }

            return enabledCount;
        }

        private static bool TryEnablePrivilege(IntPtr processToken, string privilegeName)
        {
            try
            {
                if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid))
                    return false;

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };

                if (!AdjustTokenPrivileges(processToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                    return false;

                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_NOT_ALL_ASSIGNED || err != ERROR_SUCCESS)
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Resolves the interactive user without requiring the profile hive to be mounted.</summary>
        internal static bool TryResolve(out SessionInfo? session, out string reason)
        {
            session = null;
            reason = string.Empty;

            if (!OperatingSystem.IsWindows())
            {
                reason = "Interactive Windows user resolution is unavailable on non-Windows hosts.";
                return false;
            }

            try
            {
                using var current = WindowsIdentity.GetCurrent();
                if (!current.IsSystem && current.User is { } currentSid &&
                    InteractiveUserResolver.IsInteractiveUserSid(currentSid.Value))
                {
                    int sessionId;
                    try { sessionId = Process.GetCurrentProcess().SessionId; } catch { sessionId = -1; }
                    session = new SessionInfo(currentSid.Value, sessionId, current.Name, true);
                    return true;
                }
            }
            catch { }

            if (!TryFindActiveInteractiveSessionId(out uint targetSession, out string sessionReason))
            {
                reason = sessionReason;
                return false;
            }

            if (TryAcquireRawUserToken(targetSession, out IntPtr raw, out string tokenErr))
            {
                try
                {
                    using var identity = new WindowsIdentity(raw);
                    if (identity.User is { } sid && InteractiveUserResolver.IsInteractiveUserSid(sid.Value))
                    {
                        session = new SessionInfo(sid.Value, (int)targetSession, identity.Name, false);
                        return true;
                    }

                    reason = $"Interactive session {targetSession} token is not an interactive user account (SID {identity.User?.Value ?? "unknown"}).";
                }
                catch (Exception ex)
                {
                    reason = $"Interactive session {targetSession} token could not be read: {ex.Message}";
                }
                finally
                {
                    CloseHandle(raw);
                }
            }
            else
            {
                reason = tokenErr;
            }

            // Last resort: session user name -> SID translation (no token required).
            string? userName = QuerySessionString((int)targetSession, WTSUserName);
            if (!string.IsNullOrWhiteSpace(userName))
            {
                string? domain = QuerySessionString((int)targetSession, WTSDomainName);
                string account = string.IsNullOrWhiteSpace(domain) ? userName : $"{domain}\\{userName}";
                try
                {
                    var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
                    if (InteractiveUserResolver.IsInteractiveUserSid(sid.Value))
                    {
                        session = new SessionInfo(sid.Value, (int)targetSession, account, false);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    reason = $"{reason} NTAccount translation for '{account}' failed: {ex.Message}";
                }
            }

            return false;
        }

        private static bool TryFindActiveInteractiveSessionId(out uint sessionId, out string reason)
        {
            sessionId = 0xFFFFFFFF;
            reason = string.Empty;

            uint console = WTSGetActiveConsoleSessionId();
            if (console != 0xFFFFFFFF)
            {
                int? state = QuerySessionDword((int)console, WTSConnectState);
                if (!state.HasValue || state.Value == WTSActive || state.Value == WTSShadow)
                {
                    sessionId = console;
                    return true;
                }
            }

            // Remote / non-console active session fallback via WTSEnumerateSessionsW (e.g., RDP host session)
            IntPtr ppSessionInfo = IntPtr.Zero;
            int count = 0;
            try
            {
                if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out ppSessionInfo, out count) && ppSessionInfo != IntPtr.Zero && count > 0)
                {
                    int structSize = Marshal.SizeOf<WTS_SESSION_INFO>();
                    uint candidate = 0xFFFFFFFF;
                    int activeCandidates = 0;

                    for (int i = 0; i < count; i++)
                    {
                        IntPtr ptr = IntPtr.Add(ppSessionInfo, i * structSize);
                        var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(ptr);
                        if (info.SessionId == 0) continue; // Session 0 is non-interactive services
                        if (info.State != WTSActive && info.State != WTSShadow) continue;

                        string? u = QuerySessionString(info.SessionId, WTSUserName);
                        if (string.IsNullOrWhiteSpace(u)) continue;

                        candidate = (uint)info.SessionId;
                        activeCandidates++;
                    }

                    if (activeCandidates == 1)
                    {
                        sessionId = candidate;
                        return true;
                    }

                    if (activeCandidates > 1)
                    {
                        reason = $"Multiple active interactive WTS sessions ({activeCandidates}) exist; cannot select an unambiguous target user.";
                        return false;
                    }
                }
            }
            catch { }
            finally
            {
                if (ppSessionInfo != IntPtr.Zero) WTSFreeMemory(ppSessionInfo);
            }

            reason = console == 0xFFFFFFFF
                ? "No active interactive console or remote session is attached to this machine."
                : $"Console session {console} is disconnected or locked without an active interactive WTS session.";
            return false;
        }

        private static bool TryAcquireRawUserToken(uint sessionId, out IntPtr rawToken, out string reason)
        {
            rawToken = IntPtr.Zero;
            reason = string.Empty;

            if (WTSQueryUserToken(sessionId, out rawToken) && rawToken != IntPtr.Zero)
                return true;

            int wtsErr = Marshal.GetLastWin32Error();
            string wtsDiag = $"WTSQueryUserToken(session {sessionId}) failed with Win32 {wtsErr} ({DescribeWin32(wtsErr)}).";

            // Fallback: inspect explorer.exe running in the exact active interactive session
            try
            {
                var explorers = Process.GetProcessesByName("explorer");
                try
                {
                    foreach (var exp in explorers)
                    {
                        int expSess;
                        try { expSess = exp.SessionId; } catch { continue; }
                        if (expSess != (int)sessionId) continue;

                        if (!OpenProcessToken(exp.Handle, TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_IMPERSONATE, out IntPtr procTok))
                            continue;

                        try
                        {
                            using var id = new WindowsIdentity(procTok);
                            if (id.User is { } sid && InteractiveUserResolver.IsInteractiveUserSid(sid.Value))
                            {
                                rawToken = procTok;
                                procTok = IntPtr.Zero;
                                return true;
                            }
                        }
                        finally
                        {
                            if (procTok != IntPtr.Zero) CloseHandle(procTok);
                        }
                    }
                }
                finally
                {
                    foreach (var exp in explorers)
                    {
                        try { exp.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                reason = $"{wtsDiag} Explorer fallback failed: {ex.Message}";
                return false;
            }

            reason = wtsDiag;
            return false;
        }

        /// <summary>Duplicates the interactive user's token as a primary token usable with CreateProcessAsUserW.</summary>
        internal static bool TryOpenPrimaryToken(out IntPtr token, out int sessionId, out string reason)
        {
            token = IntPtr.Zero;
            sessionId = -1;
            reason = string.Empty;

            if (!OperatingSystem.IsWindows())
            {
                reason = "Windows user token acquisition is unavailable on non-Windows hosts.";
                return false;
            }

            if (!TryFindActiveInteractiveSessionId(out uint console, out string sessionReason))
            {
                reason = sessionReason;
                return false;
            }

            if (!TryAcquireRawUserToken(console, out IntPtr raw, out string tokenReason))
            {
                reason = tokenReason;
                return false;
            }

            try
            {
                if (!DuplicateTokenEx(raw, TOKEN_ALL_ACCESS, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out IntPtr duplicate))
                {
                    int err = Marshal.GetLastWin32Error();
                    reason = $"DuplicateTokenEx(primary) failed with Win32 {err} ({DescribeWin32(err)}).";
                    return false;
                }

                token = duplicate;
                sessionId = (int)console;
                return true;
            }
            finally
            {
                CloseHandle(raw);
            }
        }

        /// <summary>
        /// Impersonates the interactive user for the lifetime of the returned scope. Returns null when the
        /// user token cannot be obtained or the thread token cannot be set.
        /// </summary>
        internal static IDisposable? TryImpersonate(out string reason)
        {
            reason = string.Empty;

            if (!OperatingSystem.IsWindows())
            {
                reason = "Windows thread impersonation is unavailable on non-Windows hosts.";
                return null;
            }

            if (!TryFindActiveInteractiveSessionId(out uint console, out string sessionReason))
            {
                reason = sessionReason;
                return null;
            }

            if (!TryAcquireRawUserToken(console, out IntPtr raw, out string tokenReason))
            {
                reason = tokenReason;
                return null;
            }

            EnableTokenPrivileges("SeImpersonatePrivilege");

            IntPtr impersonationToken = IntPtr.Zero;
            try
            {
                if (!DuplicateTokenEx(raw, TOKEN_ALL_ACCESS, IntPtr.Zero, SecurityImpersonation, TokenImpersonation, out impersonationToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    reason = $"DuplicateTokenEx(impersonation) failed with Win32 {err} ({DescribeWin32(err)}).";
                    return null;
                }

                // SetThreadToken is what WindowsIdentity.Impersonate uses internally; calling it directly keeps
                // the impersonation on this exact thread, which is the thread the deployment call must run on.
                if (!SetThreadToken(IntPtr.Zero, impersonationToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    reason = $"SetThreadToken(interactive user) failed with Win32 {err} ({DescribeWin32(err)}).";
                    return null;
                }

                IntPtr tokenToClose = impersonationToken;
                impersonationToken = IntPtr.Zero;
                CloseHandle(raw);
                raw = IntPtr.Zero;

                return new RevertScope(() =>
                {
                    try { RevertToSelf(); } catch { }
                    try { CloseHandle(tokenToClose); } catch { }
                });
            }
            catch (Exception ex)
            {
                reason = $"Thread impersonation of the interactive user failed: {ex.Message}";
                return null;
            }
            finally
            {
                if (impersonationToken != IntPtr.Zero) CloseHandle(impersonationToken);
                if (raw != IntPtr.Zero) CloseHandle(raw);
            }
        }

        /// <summary>
        /// Runs a PowerShell script in the interactive user's context. The script is passed with -EncodedCommand
        /// so no quoting/escaping can corrupt it, and it writes its own exception to a scratch file so no
        /// inherited pipe handles are needed.
        /// <paramref name="asSelf"/> means this process already *is* the interactive user (standalone EXE);
        /// otherwise the user's duplicated primary token is used (Session 0 service).
        /// </summary>
        internal static ProcessOutcome RunPowerShellAsUser(string scriptBody, TimeSpan timeout, bool asSelf = false)
        {
            if (asSelf)
            {
                string errorFile = Path.Combine(Path.GetTempPath(), $"eo-appx-{Guid.NewGuid():N}.err");
                string script = BuildScript(scriptBody, errorFile);
                return LaunchHere(script, errorFile, timeout);
            }

            if (!TryOpenPrimaryToken(out IntPtr token, out _, out string tokenReason))
            {
                // Not the user and no way to become them: say exactly that instead of silently running the
                // deployment call as the service account, which is what produced E_ACCESSDENIED.
                return new ProcessOutcome(false, -1, string.Empty, tokenReason, 0);
            }

            try
            {
                string userTempDir = ResolveUserWritableTempDirectory(token);
                string errorFile = Path.Combine(userTempDir, $"eo-appx-{Guid.NewGuid():N}.err");
                string script = BuildScript(scriptBody, errorFile);
                return LaunchWithToken(token, script, errorFile, timeout);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        private static string ResolveUserWritableTempDirectory(IntPtr userToken)
        {
            try
            {
                uint cch = 512;
                var sb = new StringBuilder((int)cch);
                if (GetUserProfileDirectoryW(userToken, sb, ref cch) && sb.Length > 0)
                {
                    string userTemp = Path.Combine(sb.ToString().TrimEnd('\0'), "AppData", "Local", "Temp");
                    if (Directory.Exists(userTemp))
                        return userTemp;
                }
            }
            catch { }

            return Path.GetTempPath();
        }

        private static ProcessOutcome LaunchHere(string script, string errorFile, TimeSpan timeout)
        {
            string powershell = PowerShellPath();
            if (!File.Exists(powershell))
                return new ProcessOutcome(false, -1, string.Empty, $"PowerShell host not found at '{powershell}'.", 0);

            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var startInfo = new ProcessStartInfo
            {
                FileName = powershell,
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using var process = Process.Start(startInfo);
                if (process == null)
                    return new ProcessOutcome(false, -1, string.Empty, "PowerShell process could not be started.", 0);

                // Drain both pipes before waiting so a full buffer can never deadlock the child.
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                uint waitMs = timeout <= TimeSpan.Zero ? 180000u : (uint)Math.Min(int.MaxValue, timeout.TotalMilliseconds);
                if (!process.WaitForExit((int)waitMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return new ProcessOutcome(false, -1, ReadError(errorFile),
                        $"Remove-AppxPackage timed out after {timeout.TotalSeconds:0}s.", 0);
                }

                process.WaitForExit();

                // The script writes its own exception to the scratch file; PowerShell's stderr carries
                // CLIXML-serialized noise instead of the readable message, so the file wins when present.
                string fromFile = ReadError(errorFile);
                string collected = string.IsNullOrWhiteSpace(fromFile) ? stderr.ToString().Trim() : fromFile;
                return new ProcessOutcome(true, process.ExitCode, collected,
                    $"powershell.exe exited with code {process.ExitCode}.", 0);
            }
            catch (Exception ex)
            {
                return new ProcessOutcome(false, -1, string.Empty,
                    $"Launching PowerShell as the current user failed: {ex.Message}", 0);
            }
            finally
            {
                try { if (File.Exists(errorFile)) File.Delete(errorFile); } catch { }
            }
        }

        private static string PowerShellPath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

        private static string BuildScript(string scriptBody, string errorFile)
        {
            string escapedErrorFile = errorFile.Replace("'", "''");
            return string.Join("\n", new[]
            {
                "$ErrorActionPreference = 'Stop'",
                "try {",
                scriptBody,
                "  exit 0",
                "} catch {",
                $"  try {{ $_.Exception.ToString() | Set-Content -LiteralPath '{escapedErrorFile}' -Encoding UTF8 }} catch {{ }}",
                "  exit 1",
                "}"
            });
        }

        private static ProcessOutcome LaunchWithToken(IntPtr token, string script, string errorFile, TimeSpan timeout)
        {
            string powershell = PowerShellPath();

            if (!File.Exists(powershell))
                return new ProcessOutcome(false, -1, string.Empty, $"PowerShell host not found at '{powershell}'.", 0);

            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var commandLine = new StringBuilder($"\"{powershell}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}");

            EnableTokenPrivileges("SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege");

            IntPtr environment = IntPtr.Zero;
            bool haveEnvironment = CreateEnvironmentBlock(out environment, token, false);
            if (!haveEnvironment) environment = IntPtr.Zero;

            // Leave lpDesktop null under CREATE_NO_WINDOW so hidden execution works cleanly across both Console
            // (`winsta0\default`) and RDP/Fast-User-Switch sessions without station DACL rejections.
            var startup = new StartupInfo
            {
                cb = Marshal.SizeOf<StartupInfo>(),
                lpDesktop = IntPtr.Zero
            };

            PROCESS_INFORMATION processInfo = default;
            uint creationFlags = CREATE_NO_WINDOW | (haveEnvironment ? CREATE_UNICODE_ENVIRONMENT : 0u);

            try
            {
                bool started = CreateProcessAsUserW(
                    token,
                    powershell,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    creationFlags,
                    environment,
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    ref startup,
                    out processInfo);

                if (!started)
                {
                    int err = Marshal.GetLastWin32Error();
                    return new ProcessOutcome(false, -1, string.Empty,
                        $"CreateProcessAsUserW as the interactive user failed with Win32 {err} ({DescribeWin32(err)}).", err);
                }

                uint waitMs = timeout <= TimeSpan.Zero ? 180000u : (uint)Math.Min(int.MaxValue, timeout.TotalMilliseconds);
                uint wait = WaitForSingleObject(processInfo.hProcess, waitMs);

                if (wait == 0x00000102 /* WAIT_TIMEOUT */)
                {
                    try { TerminateProcess(processInfo.hProcess, 1); } catch { }
                    return new ProcessOutcome(false, -1, ReadError(errorFile),
                        $"Running Remove-AppxPackage as the interactive user timed out after {timeout.TotalSeconds:0}s.", 0);
                }

                int exitCode = GetExitCodeProcess(processInfo.hProcess, out uint nativeExit) ? unchecked((int)nativeExit) : -1;
                string stderr = ReadError(errorFile);
                return new ProcessOutcome(true, exitCode, stderr,
                    $"powershell.exe run as the interactive user exited with code {exitCode}.", 0);
            }
            finally
            {
                if (processInfo.hThread != IntPtr.Zero) CloseHandle(processInfo.hThread);
                if (processInfo.hProcess != IntPtr.Zero) CloseHandle(processInfo.hProcess);
                if (haveEnvironment && environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
                try { if (File.Exists(errorFile)) File.Delete(errorFile); } catch { }
            }
        }

        private static string ReadError(string errorFile)
        {
            try
            {
                return File.Exists(errorFile) ? File.ReadAllText(errorFile).Trim() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int? QuerySessionDword(int sessionId, int infoClass)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buffer, out int bytes) && bytes >= 4)
                    return Marshal.ReadInt32(buffer);
            }
            catch { }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
            return null;
        }

        private static string? QuerySessionString(int sessionId, int infoClass)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buffer, out int bytes) && bytes > 1)
                    return Marshal.PtrToStringUni(buffer)?.TrimEnd('\0');
            }
            catch { }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
            return null;
        }

        private static string DescribeWin32(int code)
        {
            try { return new Win32Exception(code).Message; }
            catch { return code.ToString(CultureInfo.InvariantCulture); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WTS_SESSION_INFO
        {
            public int SessionId;
            public IntPtr pWinStationName;
            public int State;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSEnumerateSessionsW(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle,
            bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetThreadToken(IntPtr thread, IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool RevertToSelf();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserProfileDirectoryW(IntPtr hToken, StringBuilder lpProfileDir, ref uint lpcchSize);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUserW(
            IntPtr hToken,
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref StartupInfo lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        /// <summary>
        /// Resolves the filesystem profile directory (e.g. C:\Users\Alice) for a given Windows user SID
        /// (local, Microsoft Account, or Entra ID S-1-12-1-*), safely working in Session 0 without loading LocalSystem's profile.
        /// </summary>
        internal static bool TryGetUserProfileDirectory(string? userSid, out string profileDirectory, out string reason)
        {
            profileDirectory = string.Empty;
            if (string.IsNullOrWhiteSpace(userSid))
            {
                reason = "Target user SID is empty.";
                return false;
            }

            string normalizedSid = userSid.Trim();
            try
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
                using var profileKey = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{normalizedSid}", writable: false);
                var rawPath = profileKey?.GetValue("ProfileImagePath") as string;
                if (!string.IsNullOrWhiteSpace(rawPath))
                {
                    string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim());
                    if (Path.IsPathRooted(expanded) && Directory.Exists(expanded))
                    {
                        profileDirectory = expanded;
                        reason = $"Resolved from ProfileList for SID {normalizedSid}.";
                        return true;
                    }

                    if (Path.IsPathRooted(expanded))
                    {
                        profileDirectory = expanded;
                        reason = $"Resolved unverified ProfileList path for SID {normalizedSid}.";
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                reason = $"ProfileList lookup failed for SID {normalizedSid}: {ex.Message}";
                return false;
            }

            if (!IsRunningAsSystem())
            {
                try
                {
                    string? currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                    if (string.Equals(currentSid, normalizedSid, StringComparison.OrdinalIgnoreCase))
                    {
                        string currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        if (!string.IsNullOrWhiteSpace(currentProfile))
                        {
                            profileDirectory = currentProfile;
                            reason = "Resolved from current interactive user environment.";
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            reason = $"No loaded or registered profile directory found for SID {normalizedSid}.";
            return false;
        }

        /// <summary>
        /// Opens the target user's registry hive (HKU\&lt;SID&gt;\subKey when running in Session 0 or elevated,
        /// or HKCU\subKey when running directly as the matching interactive user). Never falls back to HKU\.DEFAULT.
        /// </summary>
        internal static Microsoft.Win32.RegistryKey? OpenUserRegistrySubKey(
            string? userSid,
            string subKey,
            bool writable,
            out string reason)
        {
            if (string.IsNullOrWhiteSpace(userSid))
            {
                reason = "Target user SID is empty.";
                return null;
            }

            string normalizedSid = userSid.Trim();
            try
            {
                if (!IsRunningAsSystem())
                {
                    string? currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                    if (string.Equals(currentSid, normalizedSid, StringComparison.OrdinalIgnoreCase))
                    {
                        var hkcu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable);
                        reason = hkcu != null ? "Opened HKCU for matching current user." : $"HKCU subkey missing: {subKey}";
                        return hkcu;
                    }
                }

                using var hku = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.Users, Microsoft.Win32.RegistryView.Registry64);
                var userSubKey = hku.OpenSubKey($@"{normalizedSid}\{subKey}", writable);
                reason = userSubKey != null
                    ? $@"Opened HKU\{normalizedSid}\{subKey}."
                    : $@"User hive subkey not loaded or missing: HKU\{normalizedSid}\{subKey}";
                return userSubKey;
            }
            catch (Exception ex)
            {
                reason = $@"Failed opening user registry subkey HKU\{normalizedSid}\{subKey}: {ex.Message}";
                return null;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
