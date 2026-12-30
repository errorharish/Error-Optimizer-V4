#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Updates.Notifications;

/// <summary>
/// Manages Windows 10/11 desktop notification identity registration and recovery:
/// <c>SetCurrentProcessExplicitAppUserModelID</c>, <c>HKCU\Software\Classes\AppUserModelId\ErrorOptimizerV4</c>,
/// <c>HKCU\...\Notifications\Settings\ErrorOptimizerV4</c>, <c>eo-update://</c> protocol activation,
/// and non-duplicated Start Menu <c>.lnk</c> identity shortcuts.
/// </summary>
[SupportedOSPlatform("windows")]
public static class UpdateNotificationRegistrar
{
    public const string AppUserModelId = "ErrorOptimizerV4";
    public const string DisplayName = "ERROR OPTIMIZER V4";
    public const string ProtocolScheme = UpdateNotificationProtocol.Scheme;
    public const string ShortcutFileName = "ERROR OPTIMIZER V4.lnk";
    internal const string EmbeddedIconResourceName = "BiosOptimizer.Core.Assets.app_icon.ico";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static void EnsureCurrentProcessAppId()
    {
        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch { }
    }

    public static bool IsRegisteredForCurrentUser()
    {
        try
        {
            using var appIdKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}", writable: false);
            using var cmdKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProtocolScheme}\shell\open\command", writable: false);
            if (appIdKey == null || cmdKey == null)
                return false;

            string? iconUri = appIdKey.GetValue("IconUri") as string;
            string? cmd = cmdKey.GetValue(string.Empty) as string;
            if (string.IsNullOrWhiteSpace(cmd))
                return false;

            string exe = ExtractExeFromCommand(cmd);
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;

            if (!string.IsNullOrWhiteSpace(iconUri) && !File.Exists(iconUri))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool EnsureRegistered(
        string? preferredExePath = null,
        string? iconDirectoryOverride = null,
        string? startMenuProgramsDirOverride = null,
        string? commonStartMenuProgramsDirOverride = null,
        bool forceRefresh = false,
        bool skipRegistryAndShellMutationInTests = false)
    {
        try
        {
            EnsureCurrentProcessAppId();

            var (hostExe, notifierExe) = ResolveExecutablePair(preferredExePath);
            string protocolTarget = !string.IsNullOrWhiteSpace(notifierExe) && File.Exists(notifierExe)
                ? notifierExe
                : hostExe;
            string protocolArgs = !string.IsNullOrWhiteSpace(notifierExe) &&
                                  string.Equals(protocolTarget, notifierExe, StringComparison.OrdinalIgnoreCase)
                ? "--open \"%1\""
                : "--eo-open-updates \"%1\"";

            if (string.IsNullOrWhiteSpace(protocolTarget) || !File.Exists(protocolTarget))
                return false;

            string shortcutTarget = !string.IsNullOrWhiteSpace(hostExe) && File.Exists(hostExe)
                ? hostExe
                : protocolTarget;
            string iconPath = ResolveOrMaterializeIconPath(shortcutTarget, protocolTarget, iconDirectoryOverride);

            if (skipRegistryAndShellMutationInTests)
                return !string.IsNullOrWhiteSpace(iconPath);

            using (var appIdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}", true))
            {
                if (appIdKey != null)
                {
                    appIdKey.SetValue("DisplayName", DisplayName, RegistryValueKind.String);
                    appIdKey.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
                    appIdKey.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);
                    if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                        appIdKey.SetValue("IconUri", iconPath, RegistryValueKind.String);
                }
            }

            // Ensure entry exists in Windows Settings -> App notifications without overriding a user who disabled it.
            using (var settingsKey = Registry.CurrentUser.CreateSubKey($@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\{AppUserModelId}", true))
            {
                if (settingsKey != null)
                {
                    if (settingsKey.GetValue("ShowInActionCenter") == null)
                        settingsKey.SetValue("ShowInActionCenter", 1, RegistryValueKind.DWord);
                    if (settingsKey.GetValue("Enabled") == null)
                        settingsKey.SetValue("Enabled", 1, RegistryValueKind.DWord);
                }
            }

            using (var protoKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProtocolScheme}", true))
            {
                if (protoKey != null)
                {
                    protoKey.SetValue(string.Empty, "URL:ERROR OPTIMIZER V4 Update Notification", RegistryValueKind.String);
                    protoKey.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);
                    using var iconKey = protoKey.CreateSubKey("DefaultIcon", true);
                    string defIcon = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath)
                        ? $"\"{iconPath}\",0"
                        : $"\"{shortcutTarget}\",0";
                    iconKey?.SetValue(string.Empty, defIcon, RegistryValueKind.String);
                    using var cmdKey = protoKey.CreateSubKey(@"shell\open\command", true);
                    cmdKey?.SetValue(string.Empty, $"\"{protocolTarget}\" {protocolArgs}", RegistryValueKind.String);
                }
            }

            EnsureStartMenuIdentityWithoutDuplicates(
                shortcutTarget,
                iconPath,
                forceRefresh,
                startMenuProgramsDirOverride,
                commonStartMenuProgramsDirOverride);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static (string HostExe, string NotifierExe) ResolveExecutablePair(string? hintPath = null)
    {
        string hostExe = string.Empty;
        string notifierExe = string.Empty;

        static bool IsHostName(string fileName) =>
            fileName.Equals("ERROR OPTIMIZER V4.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("ERROR OPTIMIZER V4 Standalone.exe", StringComparison.OrdinalIgnoreCase);

        void ProbeDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            if (string.IsNullOrWhiteSpace(hostExe))
            {
                foreach (string name in new[] { "ERROR OPTIMIZER V4.exe", "ERROR OPTIMIZER V4 Standalone.exe" })
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        hostExe = candidate;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(notifierExe))
            {
                string candidate = Path.Combine(dir, UpdateCheckScheduler.NotifierExeName);
                if (File.Exists(candidate))
                    notifierExe = candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(hintPath))
        {
            try
            {
                string full = Path.GetFullPath(hintPath);
                string fileName = Path.GetFileName(full);
                if (fileName.Equals(UpdateCheckScheduler.NotifierExeName, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    notifierExe = full;
                else if (IsHostName(fileName) && File.Exists(full))
                    hostExe = full;

                ProbeDir(Path.GetDirectoryName(full));
            }
            catch { }
        }

        ProbeDir(Path.GetFullPath(AppContext.BaseDirectory));

        if (UpdateNotificationContextStore.TryLoad(out var ctx) && !string.IsNullOrWhiteSpace(ctx?.HostExePath))
        {
            try
            {
                string ctxHost = Path.GetFullPath(ctx.HostExePath);
                if (string.IsNullOrWhiteSpace(hostExe) && File.Exists(ctxHost))
                    hostExe = ctxHost;
                ProbeDir(Path.GetDirectoryName(ctxHost));
            }
            catch { }
        }

        string pfInstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Error Optimizer V4");
        ProbeDir(pfInstallDir);

        return (hostExe, notifierExe);
    }

    public static string ResolveOrMaterializeIconPath(
        string? primaryExePath,
        string? fallbackExePath = null,
        string? iconDirectoryOverride = null)
    {
        foreach (string? exe in new[] { primaryExePath, fallbackExePath })
        {
            string? dir = string.IsNullOrWhiteSpace(exe) ? null : Path.GetDirectoryName(exe);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string ico = Path.Combine(dir, "assets", "Error Optimizer V3.ico");
                if (File.Exists(ico))
                    return ico;
            }
        }

        string baseAssetsIco = Path.Combine(AppContext.BaseDirectory, "assets", "Error Optimizer V3.ico");
        if (File.Exists(baseAssetsIco))
            return baseAssetsIco;

        try
        {
            string cacheDir = !string.IsNullOrWhiteSpace(iconDirectoryOverride)
                ? iconDirectoryOverride!
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ErrorOptimizer",
                    "assets");
            Directory.CreateDirectory(cacheDir);
            string cachedIco = Path.Combine(cacheDir, "Error Optimizer V3.ico");

            Assembly asm = typeof(UpdateNotificationRegistrar).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(EmbeddedIconResourceName);
            if (stream != null)
            {
                if (!File.Exists(cachedIco) || new FileInfo(cachedIco).Length != stream.Length)
                {
                    using var fs = File.Create(cachedIco);
                    stream.CopyTo(fs);
                }
                return cachedIco;
            }
        }
        catch { }

        return string.Empty;
    }

    /// <summary>
    /// Avoids creating duplicate Start Menu shortcuts when Setup.exe already placed the machine
    /// Start Menu shortcut targeting the same installed EXE with <c>AppUserModelID=ErrorOptimizerV4</c>.
    /// For Standalone EXE (or when no common Start Menu shortcut exists), creates/repairs the
    /// per-user Start Menu shortcut with explicit <c>System.AppUserModel.ID</c>.
    /// </summary>
    public static bool EnsureStartMenuIdentityWithoutDuplicates(
        string targetExePath,
        string? iconPath = null,
        bool forceRefresh = false,
        string? userProgramsDirOverride = null,
        string? commonProgramsDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
            return false;

        try
        {
            string userPrograms = !string.IsNullOrWhiteSpace(userProgramsDirOverride)
                ? userProgramsDirOverride!
                : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string commonPrograms = !string.IsNullOrWhiteSpace(commonProgramsDirOverride)
                ? commonProgramsDirOverride!
                : Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);

            string userShortcut = string.IsNullOrWhiteSpace(userPrograms)
                ? string.Empty
                : Path.Combine(userPrograms, ShortcutFileName);

            bool hasMatchingCommonShortcut = false;
            if (!string.IsNullOrWhiteSpace(commonPrograms))
            {
                string[] commonCandidates =
                {
                    Path.Combine(commonPrograms, DisplayName, ShortcutFileName),
                    Path.Combine(commonPrograms, ShortcutFileName)
                };
                foreach (string c in commonCandidates)
                {
                    if (File.Exists(c) && ShortcutTargetsExe(c, targetExePath))
                    {
                        hasMatchingCommonShortcut = true;
                        break;
                    }
                }
            }

            if (hasMatchingCommonShortcut && !forceRefresh)
            {
                // Remove redundant per-user copy if a matching common installer shortcut already exists.
                if (!string.IsNullOrWhiteSpace(userShortcut) && File.Exists(userShortcut))
                {
                    try { File.Delete(userShortcut); } catch { }
                }
                return true;
            }

            if (string.IsNullOrWhiteSpace(userShortcut))
                return hasMatchingCommonShortcut;

            if (!forceRefresh && File.Exists(userShortcut) && ShortcutTargetsExe(userShortcut, targetExePath))
                return true;

            Directory.CreateDirectory(userPrograms);
            return WriteShortcutWithAumid(userShortcut, targetExePath, iconPath);
        }
        catch
        {
            return false;
        }
    }

    public static bool WriteShortcutWithAumid(string shortcutPath, string targetExePath, string? iconPath)
    {
        var linkObj = new ShellLink();
        try
        {
            var shellLink = (IShellLinkW)linkObj;
            shellLink.SetPath(targetExePath);
            string? workDir = Path.GetDirectoryName(targetExePath);
            if (!string.IsNullOrWhiteSpace(workDir))
                shellLink.SetWorkingDirectory(workDir);
            shellLink.SetDescription("ERROR OPTIMIZER V4");
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                shellLink.SetIconLocation(iconPath, 0);

            var propStore = (IPropertyStore)linkObj;
            var aumidKey = PropertyKey.AppUserModelId;
            var pv = PropVariant.FromString(AppUserModelId);
            try
            {
                propStore.SetValue(ref aumidKey, ref pv);
                propStore.Commit();
            }
            finally
            {
                pv.Dispose();
            }

            var persistFile = (IPersistFile)linkObj;
            persistFile.Save(shortcutPath, true);
            return File.Exists(shortcutPath);
        }
        finally
        {
            if (Marshal.IsComObject(linkObj))
                Marshal.ReleaseComObject(linkObj);
        }
    }

    private static bool ShortcutTargetsExe(string shortcutPath, string expectedExePath)
    {
        try
        {
            var linkObj = new ShellLink();
            try
            {
                ((IPersistFile)linkObj).Load(shortcutPath, 0);
                var sb = new System.Text.StringBuilder(520);
                ((IShellLinkW)linkObj).GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                string resolved = sb.ToString().Trim();
                if (string.IsNullOrWhiteSpace(resolved))
                    return false;
                return string.Equals(
                    Path.GetFullPath(resolved),
                    Path.GetFullPath(expectedExePath),
                    StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (Marshal.IsComObject(linkObj))
                    Marshal.ReleaseComObject(linkObj);
            }
        }
        catch
        {
            return false;
        }
    }

    public static void UnregisterCurrentUser(string? userProgramsDirOverride = null)
    {
        foreach (string subKey in new[]
        {
            $@"Software\Classes\AppUserModelId\{AppUserModelId}",
            $@"Software\Classes\{ProtocolScheme}",
            $@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\{AppUserModelId}"
        })
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false); } catch { }
        }

        try
        {
            string programsDir = !string.IsNullOrWhiteSpace(userProgramsDirOverride)
                ? userProgramsDirOverride!
                : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (!string.IsNullOrWhiteSpace(programsDir))
            {
                string lnk = Path.Combine(programsDir, ShortcutFileName);
                if (File.Exists(lnk)) File.Delete(lnk);
            }
        }
        catch { }
    }

    public static void UnregisterAllLoadedUserProfiles()
    {
        UnregisterCurrentUser();
        try
        {
            foreach (string subKeyName in Registry.Users.GetSubKeyNames())
            {
                if (subKeyName.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) ||
                    subKeyName.StartsWith(".DEFAULT", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (string rel in new[]
                {
                    $@"Software\Classes\AppUserModelId\{AppUserModelId}",
                    $@"Software\Classes\{ProtocolScheme}",
                    $@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\{AppUserModelId}"
                })
                {
                    try { Registry.Users.DeleteSubKeyTree($@"{subKeyName}\{rel}", throwOnMissingSubKey: false); } catch { }
                }
            }
        }
        catch { }
    }

    private static string ExtractExeFromCommand(string commandLine)
    {
        string trimmed = commandLine.Trim();
        if (trimmed.StartsWith("\"", StringComparison.Ordinal))
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : string.Empty;
        }
        int sp = trimmed.IndexOf(' ');
        return sp > 0 ? trimmed[..sp] : trimmed;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        uint GetCount(out uint cProps);
        uint GetAt(uint iProp, out PropertyKey pkey);
        uint GetValue(ref PropertyKey key, out PropVariant pv);
        uint SetValue(ref PropertyKey key, ref PropVariant pv);
        uint Commit();
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public static PropertyKey AppUserModelId => new()
        {
            fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            pid = 5
        };
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant : IDisposable
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pwszVal;

        public static PropVariant FromString(string val) => new()
        {
            vt = 31, // VT_LPWSTR
            pwszVal = Marshal.StringToCoTaskMemUni(val)
        };

        public void Dispose()
        {
            if (pwszVal != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pwszVal);
                pwszVal = IntPtr.Zero;
            }
            vt = 0;
        }
    }
}
