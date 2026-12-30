#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Debloat
{
    public sealed record RegistryUninstallRecord(
        string SubKeyName,
        string HiveScope,
        string InstallSourceType,
        string DisplayName,
        string Publisher,
        string DisplayVersion,
        string InstallDate,
        string InstallLocation,
        string UninstallString,
        string QuietUninstallString,
        bool SystemComponent,
        bool WindowsInstaller,
        string ReleaseType,
        string ParentKeyName,
        bool NoRemove = false,
        string OwnerSid = "",
        long EstimatedSizeKb = 0,
        string DisplayIcon = "");

    public sealed record RunningProcessSample(int ProcessId, string ProcessName, string? ExecutablePath);

    public sealed record UninstallExecResult(bool Started, int ExitCode, string StdOut, string StdErr, bool TimedOut, bool RebootRequired = false)
    {
        public bool IsMsiSuccess => Started && !TimedOut && ExitCode is 0 or 1641 or 3010 or 1605;
        public bool IsExeSuccess => Started && !TimedOut && (ExitCode == 0 || ExitCode is 1641 or 3010);
        public bool IsRebootExit => Started && !TimedOut && ExitCode is 1641 or 3010;
        public string CombinedError => string.IsNullOrWhiteSpace(StdErr) ? StdOut : $"{StdOut}\n{StdErr}".Trim();
    }

    public sealed record ParsedUninstallCommand(
        bool IsValid,
        string Mechanism, // MsiExec, ExeUninstaller, None
        string FilePath,
        IReadOnlyList<string> Arguments,
        string ProductCode,
        bool QuietSupported,
        string DisplayCommand,
        string InvalidReason,
        string RawArguments = ""); // vendor argument text exactly as registered

    public interface IInstalledAppHostAdapter
    {
        WindowsOsInfoDto DetectWindowsVersion();
        IReadOnlyList<RegistryUninstallRecord> ReadRegistryUninstallEntries();
        IReadOnlyList<RunningProcessSample> GetRunningProcesses();
        Task<UninstallExecResult> ExecuteProcessAsync(string filePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);
        Task<UninstallExecResult> ExecuteProcessAsync(
            string filePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            bool interactive,
            bool requireElevation,
            CancellationToken ct) => ExecuteProcessAsync(filePath, arguments, timeout, ct);
        Task<UninstallExecResult> ExecuteRegisteredUninstallerAsync(
            ParsedUninstallCommand command,
            bool perUser,
            bool requireElevation,
            Func<bool> isStillRegistered,
            CancellationToken ct) =>
            ExecuteProcessAsync(command.FilePath, command.Arguments, Timeout.InfiniteTimeSpan, true, requireElevation, ct);
        bool FileExists(string path);
        bool IsSystemSession => false;
        bool SupportsInteractiveUi => true;
        string? ActiveUserSid => null;
    }

    public sealed class WindowsInstalledAppHostAdapter : IInstalledAppHostAdapter
    {
        public WindowsOsInfoDto DetectWindowsVersion()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new WindowsOsInfoDto
                {
                    OsName = RuntimeInformation.OSDescription,
                    Architecture = RuntimeInformation.OSArchitecture.ToString(),
                    IsSupportedOs = false
                };
            }

            var winId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
            var winCompat = BiosOptimizer.Core.Common.CanonicalSystemIdentity.EvaluateWindowsCompatibility(winId);
            int build = winId.Build > 0 ? winId.Build : Environment.OSVersion.Version.Build;
            int ubr = winId.Ubr;
            string productName = string.IsNullOrWhiteSpace(winId.ProductName) ? "Windows" : winId.ProductName;
            string displayVersion = !string.IsNullOrWhiteSpace(winId.DisplayVersion) ? winId.DisplayVersion : winCompat.FeatureUpdate;

            return new WindowsOsInfoDto
            {
                OsName = winId.IsWindows11 ? "Windows 11" : winId.IsWindows10 ? "Windows 10" : productName,
                Edition = productName,
                Version = ubr > 0 ? $"10.0.{build}.{ubr}" : $"10.0.{build}",
                BuildNumber = build,
                DisplayVersion = displayVersion,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                IsWindows10 = winId.IsWindows10,
                IsWindows11 = winId.IsWindows11,
                IsSupportedOs = winCompat.SupportsDotNet8AndWebView2 && (winId.IsWindows10 || winId.IsWindows11)
            };
        }

        public bool IsSystemSession => !Environment.UserInteractive || BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem();
        public bool SupportsInteractiveUi => Environment.UserInteractive && !BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem();

        public string? ActiveUserSid
        {
            get
            {
                try
                {
                    if (!BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem() && OperatingSystem.IsWindows())
                    {
                        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                        if (!string.IsNullOrWhiteSpace(identity.User?.Value))
                            return identity.User.Value;
                    }
                    var active = InteractiveUserResolver.ResolveActiveUser();
                    if (active.IsAvailable && !string.IsNullOrWhiteSpace(active.UserSid))
                        return active.UserSid;
                }
                catch { }
                return null;
            }
        }

        public IReadOnlyList<RegistryUninstallRecord> ReadRegistryUninstallEntries()
        {
            var results = new List<RegistryUninstallRecord>();
            if (!OperatingSystem.IsWindows()) return results;

            const string uninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            const string uninstallWowSubKey = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

            // 1. Machine-wide Uninstall keys (64-bit native & 32-bit WOW6432Node)
            ReadHiveView(RegistryHive.LocalMachine, RegistryView.Registry64, uninstallSubKey, "Machine", "Win32 Registry (x64)", string.Empty, results);
            ReadHiveView(RegistryHive.LocalMachine, RegistryView.Registry32, uninstallSubKey, "Machine", "Win32 Registry (x86)", string.Empty, results);

            // 2. Per-user Uninstall keys: target active user's own hive (64-bit and WOW6432Node) cleanly without silently switching users
            string? activeSid = ActiveUserSid;
            if (IsSystemSession)
            {
                if (!string.IsNullOrWhiteSpace(activeSid))
                {
                    ReadHiveView(RegistryHive.Users, RegistryView.Registry64, $@"{activeSid}\{uninstallSubKey}", "User:Registry64", "Win32 Registry (User)", activeSid, results);
                    ReadHiveView(RegistryHive.Users, RegistryView.Registry64, $@"{activeSid}\{uninstallWowSubKey}", "User:Registry32", "Win32 Registry (User x86)", activeSid, results);
                }
                else
                {
                    // Headless Session-0 without resolved active interactive user: inspect loaded S-1-5-21-* SIDs with explicit OwnerSid tagging
                    try
                    {
                        foreach (string subKey in Registry.Users.GetSubKeyNames())
                        {
                            if (!subKey.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ||
                                subKey.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                                continue;

                            ReadHiveView(RegistryHive.Users, RegistryView.Registry64, $@"{subKey}\{uninstallSubKey}", "User:Registry64", "Win32 Registry (User)", subKey, results);
                            ReadHiveView(RegistryHive.Users, RegistryView.Registry64, $@"{subKey}\{uninstallWowSubKey}", "User:Registry32", "Win32 Registry (User x86)", subKey, results);
                        }
                    }
                    catch { }
                }
            }
            else
            {
                string userOwnerSid = activeSid ?? string.Empty;
                ReadHiveView(RegistryHive.CurrentUser, RegistryView.Registry64, uninstallSubKey, "User:Registry64", "Win32 Registry (User)", userOwnerSid, results);
                ReadHiveView(RegistryHive.CurrentUser, RegistryView.Registry64, uninstallWowSubKey, "User:Registry32", "Win32 Registry (User x86)", userOwnerSid, results);
                ReadHiveView(RegistryHive.CurrentUser, RegistryView.Registry32, uninstallSubKey, "User:Registry32", "Win32 Registry (User x86)", userOwnerSid, results);
            }

            return results;
        }

        private static void ReadHiveView(
            RegistryHive hive,
            RegistryView view,
            string subKeyPath,
            string scope,
            string defaultSourceType,
            string ownerSid,
            List<RegistryUninstallRecord> output)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(subKeyPath, writable: false);
                if (root == null) return;

                foreach (var subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = root.OpenSubKey(subName, writable: false);
                        if (appKey == null) continue;

                        string dispName = ReadLocalizedValue(appKey, "DisplayName");
                        if (string.IsNullOrWhiteSpace(dispName)) continue;

                        string publisher = ReadLocalizedValue(appKey, "Publisher");
                        string version = appKey.GetValue("DisplayVersion")?.ToString()?.Trim() ?? string.Empty;
                        string installDate = appKey.GetValue("InstallDate")?.ToString()?.Trim() ?? string.Empty;
                        // Programs and Features shows the key's last write date unless InstallDate is a valid yyyyMMdd.
                        if (!DateTime.TryParseExact(installDate, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out _))
                            installDate = ReadKeyLastWriteDate(appKey);
                        long sizeKb = appKey.GetValue("EstimatedSize") is int size ? unchecked((uint)size) : 0;
                        string installLoc = appKey.GetValue("InstallLocation")?.ToString()?.Trim() ?? string.Empty;
                        string uninst = appKey.GetValue("UninstallString")?.ToString()?.Trim() ?? string.Empty;
                        string quietUninst = appKey.GetValue("QuietUninstallString")?.ToString()?.Trim() ?? string.Empty;
                        string releaseType = appKey.GetValue("ReleaseType")?.ToString()?.Trim() ?? string.Empty;
                        string parentKey = appKey.GetValue("ParentKeyName")?.ToString()?.Trim() ?? string.Empty;
                        string displayIcon = appKey.GetValue("DisplayIcon")?.ToString()?.Trim() ?? string.Empty;

                        bool sysComp = TryReadDwordBool(appKey.GetValue("SystemComponent"));
                        bool winInst = TryReadDwordBool(appKey.GetValue("WindowsInstaller"));
                        bool noRemove = TryReadDwordBool(appKey.GetValue("NoRemove"));

                        string sourceType = winInst ? "MSI" : defaultSourceType;
                        string effectiveHiveScope = scope.Contains(':') ? scope : $"{scope}:{view}";

                        output.Add(new RegistryUninstallRecord(
                            SubKeyName: subName,
                            HiveScope: effectiveHiveScope,
                            InstallSourceType: sourceType,
                            DisplayName: dispName,
                            Publisher: publisher,
                            DisplayVersion: version,
                            InstallDate: installDate,
                            InstallLocation: installLoc,
                            UninstallString: uninst,
                            QuietUninstallString: quietUninst,
                            SystemComponent: sysComp,
                            WindowsInstaller: winInst,
                            ReleaseType: releaseType,
                            ParentKeyName: parentKey,
                            NoRemove: noRemove,
                            OwnerSid: ownerSid,
                            EstimatedSizeKb: sizeKb,
                            DisplayIcon: displayIcon));
                    }
                    catch (SecurityException) { }
                    catch (UnauthorizedAccessException) { }
                    catch { }
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch { }
        }

        private static string ReadLocalizedValue(RegistryKey key, string name)
        {
            // "<name>_Localized" is a MUI reference such as "@C:\Windows\System32\mstsc.exe,-4000".
            if (key.GetValue(name + "_Localized")?.ToString() is { Length: > 0 } reference)
            {
                var buffer = new System.Text.StringBuilder(1024);
                if (SHLoadIndirectString(reference, buffer, buffer.Capacity, IntPtr.Zero) == 0 && buffer.Length > 0)
                    return buffer.ToString().Trim();
            }
            return key.GetValue(name)?.ToString()?.Trim() ?? string.Empty;
        }

        private static string ReadKeyLastWriteDate(RegistryKey key)
        {
            int status = RegQueryInfoKey(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long fileTime);
            return status == 0 && fileTime > 0
                ? DateTime.FromFileTime(fileTime).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int SHLoadIndirectString(string source, System.Text.StringBuilder output, int outputLength, IntPtr reserved);

        [DllImport("advapi32.dll")]
        private static extern int RegQueryInfoKey(Microsoft.Win32.SafeHandles.SafeRegistryHandle key,
            IntPtr className, IntPtr classLength, IntPtr reserved, IntPtr subKeys, IntPtr maxSubKeyLength,
            IntPtr maxClassLength, IntPtr values, IntPtr maxValueNameLength, IntPtr maxValueLength,
            IntPtr securityDescriptor, out long lastWriteFileTime);

        private static bool TryReadDwordBool(object? raw)
        {
            if (raw is int i) return i == 1;
            if (raw is long l) return l == 1;
            if (raw is string s && int.TryParse(s, out int p)) return p == 1;
            return false;
        }

        public IReadOnlyList<RunningProcessSample> GetRunningProcesses()
        {
            var list = new List<RunningProcessSample>();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        list.Add(new RunningProcessSample(p.Id, p.ProcessName, exe));
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return list;
        }

        public Task<UninstallExecResult> ExecuteProcessAsync(
            string filePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct) =>
            RegisteredUninstallerLauncher.RunAsync(
                filePath,
                string.Join(" ", arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
                perUser: false, requireElevation: false, () => true, ct);

        public Task<UninstallExecResult> ExecuteRegisteredUninstallerAsync(
            ParsedUninstallCommand command,
            bool perUser,
            bool requireElevation,
            Func<bool> isStillRegistered,
            CancellationToken ct) =>
            RegisteredUninstallerLauncher.RunAsync(
                command.FilePath, command.RawArguments, perUser, requireElevation, isStillRegistered, ct);
        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    public sealed class InstalledApplicationsService
    {
        private static readonly Regex MsiGuidRegex = new(
            @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}",
            RegexOptions.Compiled);


        private readonly IPackageManager _packageManager;
        private readonly IInstalledAppHostAdapter _host;
        private readonly IBackupManager? _backupManager;
        private readonly List<DebloatHistoryEntryDto> _history = new();
        private readonly object _histLock = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _inProgressKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _restartRequiredKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _failedMessagesByKey = new(StringComparer.OrdinalIgnoreCase);

        public InstalledApplicationsService(
            IPackageManager packageManager,
            IInstalledAppHostAdapter? host = null,
            IBackupManager? backupManager = null)
        {
            _packageManager = packageManager;
            _host = host ?? new WindowsInstalledAppHostAdapter();
            _backupManager = backupManager;
        }

        public WindowsOsInfoDto GetOsInfo() => _host.DetectWindowsVersion();

        public IReadOnlyList<DebloatHistoryEntryDto> GetHistorySnapshot()
        {
            lock (_histLock) return _history.OrderByDescending(x => x.TimestampUtc).ToList();
        }

        public void RecordHistory(DebloatHistoryEntryDto entry)
        {
            lock (_histLock)
            {
                _history.Add(entry);
                if (_history.Count > 500) _history.RemoveRange(0, _history.Count - 500);
            }
        }

        private static readonly Regex KbUpdateSubKeyRegex = new(@"^KB\d{6,8}\b|^Package_for_", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsVisibleInProgramsAndFeatures(RegistryUninstallRecord rec)
        {
            if (string.IsNullOrWhiteSpace(rec.DisplayName))
                return false;

            // Hidden system components (SystemComponent = 1) are never top-level user apps
            if (rec.SystemComponent)
                return false;

            // Nested update / patch entries with ParentKeyName belong under their parent, never top-level
            if (!string.IsNullOrWhiteSpace(rec.ParentKeyName))
                return false;

            // Windows updates, hotfixes, security updates, rollups, and service packs are excluded
            if (rec.ReleaseType.Equals("Hotfix", StringComparison.OrdinalIgnoreCase) ||
                rec.ReleaseType.Equals("Security Update", StringComparison.OrdinalIgnoreCase) ||
                rec.ReleaseType.Equals("Update Rollup", StringComparison.OrdinalIgnoreCase) ||
                rec.ReleaseType.Equals("Service Pack", StringComparison.OrdinalIgnoreCase) ||
                rec.ReleaseType.Equals("Update", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (KbUpdateSubKeyRegex.IsMatch(rec.SubKeyName ?? string.Empty))
                return false;

            // Skip ms-appx: stubs because MSIX/Store apps are scanned authoritatively via IPackageManager
            string combinedCmd = $"{rec.UninstallString} {rec.QuietUninstallString}".Trim();
            if (combinedCmd.StartsWith("ms-appx:", StringComparison.OrdinalIgnoreCase) ||
                combinedCmd.StartsWith("RemoveAppx:", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        private static string GetRegistryPriorityKey(string hiveScope)
        {
            // Prefer 64-bit views over 32-bit WOW64 views during cross-view deduplication
            if (hiveScope.Contains("Registry64", StringComparison.OrdinalIgnoreCase)) return "0";
            return "1";
        }

        public Task<InstalledAppsScanResponse> ScanInstalledApplicationsAsync(CancellationToken ct = default)
        {
            var os = _host.DetectWindowsVersion();
            var runningProcs = _host.GetRunningProcesses();
            var apps = new List<InstalledAppDto>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenUserSubKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCanonicalIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenMsiProductCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Win32 / MSI / EXE Programs and Features (HKLM 64, HKLM 32, HKCU 64, HKCU WOW6432Node/32)
            var orderedEntries = _host.ReadRegistryUninstallEntries()
                .Where(IsVisibleInProgramsAndFeatures)
                .OrderBy(r => GetRegistryPriorityKey(r.HiveScope), StringComparer.Ordinal)
                .ToList();

            foreach (var rec in orderedEntries)
            {
                ct.ThrowIfCancellationRequested();

                bool isUserScope = rec.HiveScope.StartsWith("User", StringComparison.OrdinalIgnoreCase);
                string key = $"REG:{rec.HiveScope}:{rec.SubKeyName}";
                if (!seenKeys.Add(key)) continue;

                // Deduplicate same per-user subkey appearing under both HKCU64 and HKCU\WOW6432Node
                if (isUserScope)
                {
                    string userDedupeKey = $"{rec.OwnerSid}|{rec.SubKeyName}";
                    if (!seenUserSubKeys.Add(userDedupeKey)) continue;
                }

                var parsed = ResolveEffectiveUninstallCommand(rec, _host.FileExists);

                if (!string.IsNullOrEmpty(parsed.ProductCode))
                {
                    string scopeProduct = $"{(isUserScope ? "User" : "Machine")}|{rec.OwnerSid}|{parsed.ProductCode}";
                    if (!seenMsiProductCodes.Add(scopeProduct)) continue;
                }

                string canonicalIdentity = $"{(isUserScope ? "Per-User" : "Per-Machine")}|{rec.OwnerSid}|{rec.DisplayName.Trim()}|{rec.DisplayVersion.Trim()}|{(parsed.IsValid ? parsed.DisplayCommand : rec.UninstallString.Trim())}";
                if (!seenCanonicalIdentities.Add(canonicalIdentity)) continue;

                string effectiveSafetyCmd = !string.IsNullOrWhiteSpace(rec.UninstallString) ? rec.UninstallString : rec.QuietUninstallString;
                var verdict = SafetyKernel.Instance.EvaluateSoftwareRemoval(
                    rec.DisplayName,
                    rec.Publisher,
                    rec.InstallLocation,
                    effectiveSafetyCmd,
                    rec.SystemComponent,
                    isNonRemovableOrFramework: false,
                    isAppxPackage: false,
                    packageOrProductId: !string.IsNullOrEmpty(parsed.ProductCode) ? parsed.ProductCode : rec.SubKeyName,
                    out string ruleCode,
                    out string safetyReason);

                var (hasWarning, warningMsg) = ProtectedApplicationPolicy.Instance.EvaluateInstalledSoftwareSafeguardWarning(
                    rec.DisplayName,
                    rec.Publisher,
                    rec.InstallSourceType);

                var runningMatches = DetectRunningProcessesForApp(rec.DisplayName, rec.InstallLocation, parsed.FilePath, runningProcs);
                bool requiresElev = !isUserScope;

                string classification;
                string eligibilityState;
                string eligibilityReason;

                if (_inProgressKeys.ContainsKey(key))
                {
                    classification = "UNINSTALL_IN_PROGRESS";
                    eligibilityState = "UNINSTALL_IN_PROGRESS";
                    eligibilityReason = "Uninstallation is currently in progress.";
                }
                else if (_restartRequiredKeys.ContainsKey(key))
                {
                    classification = "RESTART_REQUIRED";
                    eligibilityState = "RESTART_REQUIRED";
                    eligibilityReason = "Uninstaller requested a Windows restart to complete removal.";
                }
                else if (verdict != SafetyVerdict.Allow)
                {
                    classification = "INSTALLED";
                    eligibilityState = "PROTECTED";
                    eligibilityReason = safetyReason;
                }
                else if (rec.NoRemove)
                {
                    classification = "UNSUPPORTED";
                    eligibilityState = "UNSUPPORTED";
                    eligibilityReason = "Windows registration specifies NoRemove=1 (uninstall disabled by vendor/policy).";
                }
                else if (!parsed.IsValid)
                {
                    classification = "UNSUPPORTED";
                    eligibilityState = "UNSUPPORTED";
                    eligibilityReason = parsed.InvalidReason;
                }
                else
                {
                    classification = _failedMessagesByKey.TryGetValue(key, out string? failMsg) ? "UNINSTALL_FAILED" : "UNINSTALLABLE";
                    eligibilityState = _failedMessagesByKey.ContainsKey(key) ? "UNINSTALL_FAILED" : "UNINSTALLABLE";
                    string scopeNote = requiresElev && !BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated()
                        ? " (administrator elevation required when uninstalling)"
                        : string.Empty;
                    eligibilityReason = _failedMessagesByKey.TryGetValue(key, out failMsg)
                        ? $"Previous uninstall attempt failed: {failMsg}. Ready to retry."
                        : runningMatches.Count > 0
                            ? $"Running ({string.Join(", ", runningMatches)}); its uninstaller may ask you to close it{scopeNote}."
                            : $"Ready to uninstall via {parsed.Mechanism}{scopeNote}.";
                }

                apps.Add(new InstalledAppDto
                {
                    AppKey = key,
                    Name = rec.DisplayName,
                    Publisher = rec.Publisher, // blank when unregistered, as in Programs and Features
                    Version = rec.DisplayVersion,
                    EstimatedSizeKb = rec.EstimatedSizeKb,
                    InstallDate = FormatInstallDate(rec.InstallDate),
                    InstallLocation = rec.InstallLocation,
                    InstallSourceType = rec.InstallSourceType,
                    Scope = isUserScope ? "Per-User" : "Per-Machine",
                    Category = ClassifyUiCategory(eligibilityState, ruleCode, isAppx: false),
                    UninstallMechanism = parsed.Mechanism,
                    HasValidUninstallMechanism = parsed.IsValid && !rec.NoRemove,
                    UninstallCommandDisplay = parsed.DisplayCommand,
                    QuietUninstallSupported = parsed.QuietSupported,
                    ProductCode = parsed.ProductCode,
                    IsSystemComponent = rec.SystemComponent,
                    NoRemove = rec.NoRemove,
                    IsRunning = runningMatches.Count > 0,
                    RunningProcessNames = runningMatches,
                    RequiresElevation = requiresElev,
                    HasSafeguardWarning = hasWarning,
                    SafeguardWarningMessage = warningMsg,
                    Classification = classification,
                    EligibilityState = eligibilityState,
                    EligibilityReason = eligibilityReason,
                    ProtectionRuleCode = ruleCode,
                    IconBase64 = ResolveAppIconBase64(rec.DisplayIcon, parsed.ProductCode, parsed.IsValid ? parsed.FilePath : string.Empty)
                });
            }

            // 2. MSIX / AppX Applications (Windows Settings -> Apps -> Installed apps parity)
            try
            {
                string activeSid = _host.ActiveUserSid ?? string.Empty;
                var packages = _packageManager.GetInstalledPackages();
                var seenAppxFullNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var pkg in packages)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(pkg.FullName) || !seenAppxFullNames.Add(pkg.FullName))
                        continue;

                    // Skip OS frameworks, language resource packs, and deep Windows SystemApps runtime hosts
                    if (pkg.IsFramework || pkg.IsResource || pkg.IsSystemComponent ||
                        pkg.InstallLocation.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase) ||
                        pkg.InstallLocation.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string displayName = string.IsNullOrWhiteSpace(pkg.DisplayName) ? pkg.Name : pkg.DisplayName;
                    string publisher = string.IsNullOrWhiteSpace(pkg.PublisherDisplayName) ? pkg.Publisher : pkg.PublisherDisplayName;
                    string appKey = $"APPX:{pkg.FullName}";
                    string sourceType = pkg.Provisioned ? "MSIX (Provisioned)" : "MSIX / Store";
                    string scopeLabel = (pkg.Provisioned || !pkg.IsInstalledForActiveUser) ? "All Users / Provisioned" : "Per-User";

                    var verdict = SafetyKernel.Instance.EvaluateSoftwareRemoval(
                        displayName,
                        publisher,
                        pkg.InstallLocation,
                        "RemoveAppxPackage",
                        pkg.IsSystemComponent,
                        pkg.IsNonRemovable,
                        isAppxPackage: true,
                        packageOrProductId: pkg.FullName,
                        out string ruleCode,
                        out string safetyReason);

                    var (hasWarning, warningMsg) = ProtectedApplicationPolicy.Instance.EvaluateInstalledSoftwareSafeguardWarning(
                        displayName,
                        publisher,
                        sourceType);

                    var runningMatches = DetectRunningProcessesForApp(displayName, pkg.InstallLocation, string.Empty, runningProcs);
                    var installedUsers = new List<string>();
                    if (pkg.IsInstalledForActiveUser)
                        installedUsers.Add(!string.IsNullOrWhiteSpace(activeSid) ? activeSid : "CurrentUser");
                    if (!pkg.IsInstalledForActiveUser && !pkg.IsStagedOnly)
                        installedUsers.Add("OtherUsers");
                    if (pkg.Provisioned)
                        installedUsers.Add("ProvisionedImage");

                    bool hasDependencies = pkg.DependentPackages != null && pkg.DependentPackages.Count > 0;
                    bool isAppxProtected = verdict != SafetyVerdict.Allow;

                    string classification;
                    string eligibilityState;
                    string eligibilityReason;

                    if (_inProgressKeys.ContainsKey(appKey))
                    {
                        classification = "UNINSTALL_IN_PROGRESS";
                        eligibilityState = "UNINSTALL_IN_PROGRESS";
                        eligibilityReason = "MSIX package removal is currently in progress.";
                    }
                    else if (pkg.IsPendingRemoval || _restartRequiredKeys.ContainsKey(appKey))
                    {
                        classification = "RESTART_REQUIRED";
                        eligibilityState = "RESTART_REQUIRED";
                        eligibilityReason = "Package is marked pending removal by Windows; sign out or restart to finalize.";
                    }
                    else if (isAppxProtected)
                    {
                        classification = "INSTALLED";
                        eligibilityState = "PROTECTED";
                        eligibilityReason = safetyReason;
                    }
                    else if (hasDependencies)
                    {
                        classification = "UNSUPPORTED";
                        eligibilityState = "UNSUPPORTED";
                        eligibilityReason = $"Required by dependent packages: {string.Join(", ", pkg.DependentPackages!)}.";
                    }
                    else if (!pkg.IsInstalledForActiveUser && !pkg.Provisioned)
                    {
                        classification = "UNSUPPORTED";
                        eligibilityState = "UNSUPPORTED";
                        eligibilityReason = "Registered only for another user profile; deferred because no interactive token exists for that profile.";
                    }
                    else if ((pkg.Provisioned || !pkg.IsInstalledForActiveUser) &&
                             !BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated())
                    {
                        classification = "PROTECTED";
                        eligibilityState = "PROTECTED";
                        eligibilityReason = "Administrator elevation is required to deprovision a provisioned / all-user MSIX package.";
                    }
                    else
                    {
                        classification = _failedMessagesByKey.ContainsKey(appKey) ? "UNINSTALL_FAILED" : "UNINSTALLABLE";
                        eligibilityState = _failedMessagesByKey.ContainsKey(appKey) ? "UNINSTALL_FAILED" : "UNINSTALLABLE";
                        eligibilityReason = _failedMessagesByKey.TryGetValue(appKey, out string? failMsg)
                            ? $"Previous uninstall attempt failed: {failMsg}. Ready to retry."
                            : (pkg.Provisioned
                                ? "Provisioned MSIX package; uninstall will remove from user and deprovision image."
                                : "Installed Store/MSIX package ready for removal and readback verification.");
                    }

                    apps.Add(new InstalledAppDto
                    {
                        AppKey = appKey,
                        Name = displayName,
                        Publisher = string.IsNullOrWhiteSpace(publisher) ? "Unknown publisher" : publisher,
                        Version = pkg.Version,
                        InstallDate = string.Empty,
                        InstallLocation = pkg.InstallLocation,
                        InstallSourceType = sourceType,
                        Scope = scopeLabel,
                        Category = ClassifyUiCategory(eligibilityState, ruleCode, isAppx: true),
                        UninstallMechanism = eligibilityState is "UNINSTALLABLE" or "UNINSTALL_FAILED" or "INSTALLED" or "PROTECTED" ? "AppxRemoval" : "None",
                        HasValidUninstallMechanism = !pkg.IsNonRemovable && !hasDependencies && (pkg.IsInstalledForActiveUser || pkg.Provisioned),
                        UninstallCommandDisplay = $"Remove-AppxPackage {pkg.FullName}" + (pkg.Provisioned ? " (AllUsers + Provisioned)" : string.Empty),
                        QuietUninstallSupported = true,
                        PackageFullName = pkg.FullName,
                        IsSystemComponent = pkg.IsSystemComponent,
                        NoRemove = pkg.IsNonRemovable,
                        IsProvisioned = pkg.Provisioned,
                        InstalledUsers = installedUsers,
                        IsRunning = runningMatches.Count > 0,
                        RunningProcessNames = runningMatches,
                        RequiresElevation = pkg.Provisioned || !pkg.IsInstalledForActiveUser,
                        HasSafeguardWarning = hasWarning,
                        SafeguardWarningMessage = warningMsg,
                        Classification = classification,
                        EligibilityState = eligibilityState,
                        EligibilityReason = eligibilityReason,
                        ProtectionRuleCode = ruleCode
                    });
                }
            }
            catch { }

            apps = apps
                .OrderBy(a => a.EligibilityState is "UNINSTALLABLE" or "ELIGIBLE" or "UNINSTALL_FAILED" ? 0
                            : a.EligibilityState == "RESTART_REQUIRED" ? 1
                            : a.EligibilityState == "UNSUPPORTED" ? 2 : 3)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Task.FromResult(new InstalledAppsScanResponse
            {
                Success = true,
                Message = $"Discovered {apps.Count} installed application(s) ({apps.Count(a => a.CanUninstall)} uninstallable, {apps.Count(a => a.EligibilityState == "PROTECTED")} protected, {apps.Count(a => a.EligibilityState == "UNSUPPORTED")} unsupported).",
                OsInfo = os,
                Apps = apps,
                TotalCount = apps.Count,
                EligibleCount = apps.Count(a => a.CanUninstall),
                ProtectedCount = apps.Count(a => a.EligibilityState == "PROTECTED"),
                UnsupportedCount = apps.Count(a => a.EligibilityState == "UNSUPPORTED"),
                ScannedAtUtc = DateTime.UtcNow
            });
        }

        public string? CheckSession0UninstallDeferral(UninstallAppsRequest request)
        {
            if (!_host.IsSystemSession || request?.AppKeys == null || request.AppKeys.Count == 0)
                return null;

            var entries = _host.ReadRegistryUninstallEntries()
                .Where(IsVisibleInProgramsAndFeatures)
                .GroupBy(r => $"REG:{r.HiveScope}:{r.SubKeyName}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (string key in request.AppKeys.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (key.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!entries.TryGetValue(key, out var rec))
                    continue;

                var parsed = ResolveEffectiveUninstallCommand(rec, _host.FileExists);
                bool isUserScope = rec.HiveScope.StartsWith("User", StringComparison.OrdinalIgnoreCase);

                if (isUserScope)
                {
                    return $"Session 0 service cannot safely run Per-User uninstaller '{rec.DisplayName}' under LocalSystem; executing in interactive user desktop session.";
                }

                if (parsed.IsValid && !parsed.QuietSupported)
                {
                    return $"Session 0 service cannot display interactive uninstaller UI for '{rec.DisplayName}'; executing in interactive user desktop session.";
                }

                if (!request.CallerIsElevated)
                {
                    return $"Session 0 service requires interactive UAC elevation from desktop host to uninstall '{rec.DisplayName}'.";
                }
            }

            return null;
        }

        // Programs and Features runs UninstallString first; fall back to QuietUninstallString only when UninstallString is absent.
        private static ParsedUninstallCommand ResolveEffectiveUninstallCommand(RegistryUninstallRecord rec, Func<string, bool> fileExists)
        {
            bool useQuiet = string.IsNullOrWhiteSpace(rec.UninstallString) && !string.IsNullOrWhiteSpace(rec.QuietUninstallString);
            string cmd = useQuiet ? rec.QuietUninstallString : rec.UninstallString;
            return ParseUninstallCommand(rec.SubKeyName, cmd, rec.UninstallString, isQuietCommand: useQuiet, rec.WindowsInstaller, fileExists);
        }
        public async Task<UninstallAppsBatchResponse> UninstallApplicationsAsync(
            UninstallAppsRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var batch = new UninstallAppsBatchResponse();

            if (request == null || !request.Confirmed || request.AppKeys == null || request.AppKeys.Count == 0)
            {
                batch.Success = false;
                batch.Message = "Permanent uninstall requires explicit user confirmation and at least one selected application.";
                return batch;
            }

            progress?.Invoke(5, "Evaluating installed applications and safety policies...");
            _packageManager.InvalidateCache();
            var initialScan = await ScanInstalledApplicationsAsync(ct).ConfigureAwait(false);
            var appMap = initialScan.Apps.ToDictionary(a => a.AppKey, StringComparer.OrdinalIgnoreCase);

            var uniqueKeys = request.AppKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            batch.RequestedCount = uniqueKeys.Count;

            var regLookup = _host.ReadRegistryUninstallEntries()
                .Where(IsVisibleInProgramsAndFeatures)
                .GroupBy(r => $"REG:{r.HiveScope}:{r.SubKeyName}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < uniqueKeys.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string key = uniqueKeys[i];
                int pct = 10 + (int)((i + 1) * 75.0 / Math.Max(1, uniqueKeys.Count));

                if (!appMap.TryGetValue(key, out var app))
                {
                    batch.AlreadyUninstalledCount++;
                    batch.Results.Add(new UninstallAppResultDto
                    {
                        AppKey = key,
                        Name = key,
                        Outcome = "ALREADY_UNINSTALLED",
                        Verified = true,
                        Success = true,
                        ResultingState = "Removed",
                        Message = "Application is no longer present in Windows installed inventory."
                    });
                    continue;
                }

                progress?.Invoke(pct, $"Evaluating & uninstalling {app.Name} ({i + 1}/{uniqueKeys.Count})...");

                bool isAppx = app.AppKey.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase);

                // Non-bypassable backend SafetyKernel re-check
                string rawCmdForSafety = !isAppx && regLookup.TryGetValue(key, out var rawReg)
                    ? (!string.IsNullOrWhiteSpace(rawReg.UninstallString) ? rawReg.UninstallString : rawReg.QuietUninstallString)
                    : app.UninstallCommandDisplay;

                var verdict = SafetyKernel.Instance.EvaluateSoftwareRemoval(
                    app.Name,
                    app.Publisher,
                    app.InstallLocation,
                    rawCmdForSafety,
                    app.IsSystemComponent,
                    app.NoRemove && isAppx,
                    isAppxPackage: isAppx,
                    !string.IsNullOrEmpty(app.ProductCode) ? app.ProductCode : (!string.IsNullOrEmpty(app.PackageFullName) ? app.PackageFullName : key),
                    out _,
                    out string denyReason);

                if (verdict != SafetyVerdict.Allow)
                {
                    batch.ProtectedSkippedCount++;
                    batch.Results.Add(new UninstallAppResultDto
                    {
                        AppKey = app.AppKey,
                        Name = app.Name,
                        Publisher = app.Publisher,
                        Mechanism = app.UninstallMechanism,
                        Outcome = "BLOCKED_BY_POLICY",
                        Message = denyReason
                    });
                    continue;
                }

                if ((!isAppx && app.NoRemove) || app.EligibilityState == "UNSUPPORTED" || !app.HasValidUninstallMechanism)
                {
                    batch.UnsupportedSkippedCount++;
                    batch.Results.Add(new UninstallAppResultDto
                    {
                        AppKey = app.AppKey,
                        Name = app.Name,
                        Publisher = app.Publisher,
                        Mechanism = "None",
                        Outcome = "UNSUPPORTED_UNINSTALLER",
                        Message = app.EligibilityReason
                    });
                    continue;
                }

                using var targetLock = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(app.AppKey, TimeSpan.FromMilliseconds(500));
                if (targetLock == null)
                {
                    batch.FailedCount++;
                    batch.Results.Add(new UninstallAppResultDto
                    {
                        AppKey = app.AppKey,
                        Name = app.Name,
                        Publisher = app.Publisher,
                        Mechanism = app.UninstallMechanism,
                        Outcome = "UNINSTALL_FAILED",
                        Message = $"Application '{app.Name}' is currently being uninstalled by another active operation."
                    });
                    continue;
                }

                _inProgressKeys[app.AppKey] = 1;
                try
                {
                    if (isAppx)
                    {
                        var livePkg = _packageManager.GetPackage(app.PackageFullName, activeUserOnly: false) ??
                                      _packageManager.GetPackage(app.PackageFullName, activeUserOnly: true);
                        if (livePkg == null)
                        {
                            _failedMessagesByKey.TryRemove(app.AppKey, out _);
                            _restartRequiredKeys.TryRemove(app.AppKey, out _);
                            batch.AlreadyUninstalledCount++;
                            batch.Results.Add(new UninstallAppResultDto
                            {
                                AppKey = app.AppKey,
                                Name = app.Name,
                                Publisher = app.Publisher,
                                Mechanism = "AppxRemoval",
                                PreviousState = "Installed",
                                ResultingState = "Removed",
                                Outcome = "ALREADY_UNINSTALLED",
                                Verified = true,
                                Success = true,
                                Message = "MSIX/AppX package is already absent on live pre-execution verification."
                            });
                            continue;
                        }

                        if (livePkg.IsPendingRemoval)
                        {
                            _restartRequiredKeys[app.AppKey] = 1;
                            batch.PendingRebootCount++;
                            batch.Results.Add(new UninstallAppResultDto
                            {
                                AppKey = app.AppKey,
                                Name = app.Name,
                                Publisher = app.Publisher,
                                Mechanism = "AppxRemoval",
                                PreviousState = "Installed",
                                ResultingState = "Restart Required",
                                Outcome = "RESTART_REQUIRED",
                                Message = "MSIX/AppX package is already queued pending removal; restart Windows to finalize cleanup."
                            });
                            continue;
                        }

                        var appxProcs = DetectRunningProcessesForApp(app.Name, livePkg.InstallLocation, string.Empty, _host.GetRunningProcesses());
                        if (appxProcs.Count > 0)
                        {
                            batch.RunningBlockedCount++;
                            batch.Results.Add(new UninstallAppResultDto
                            {
                                AppKey = app.AppKey,
                                Name = app.Name,
                                Publisher = app.Publisher,
                                Mechanism = "AppxRemoval",
                                Outcome = "BLOCKED_BY_POLICY",
                                Message = $"Application is currently running ({string.Join(", ", appxProcs)}). Please close it before uninstalling."
                            });
                            continue;
                        }

                        if (!livePkg.IsInstalledForActiveUser && !livePkg.Provisioned)
                        {
                            batch.Results.Add(new UninstallAppResultDto
                            {
                                AppKey = app.AppKey,
                                Name = app.Name,
                                Publisher = app.Publisher,
                                Mechanism = "AppxRemoval",
                                Outcome = "UNSUPPORTED_UNINSTALLER",
                                Message = $"MSIX package '{app.Name}' is registered only under another user profile and was deferred cleanly."
                            });
                            batch.UnsupportedSkippedCount++;
                            continue;
                        }

                        // Scope is authoritative, not caller elevation: the executor removes the active user's
                        // registration in that user's own token and deprovisions the staged copy when elevated.
                        bool allUsers = livePkg.Provisioned || !livePkg.IsInstalledForActiveUser;
                        var rm = _packageManager.RemovePackageDetailed(livePkg.FullName, allUsers);
                        _packageManager.InvalidateCache();
                        var rescanPkg = _packageManager.GetPackage(livePkg.FullName, activeUserOnly: false);

                        string appxOutcome;
                        bool appxOk = false;
                        string appxMsg;
                        string resulting;
                        if (rm.PendingReboot || (rescanPkg != null && rescanPkg.IsPendingRemoval))
                        {
                            appxOutcome = "RESTART_REQUIRED";
                            resulting = "Restart Required";
                            _restartRequiredKeys[app.AppKey] = 1;
                            _failedMessagesByKey.TryRemove(app.AppKey, out _);
                            appxMsg = $"MSIX package '{app.Name}' queued for removal; Windows sign-out or restart required to unload remaining files.";
                            batch.PendingRebootCount++;
                        }
                        // Success means: no registration remains for the interactive user AND the staged copy is
                        // gone (and when nothing was owed to active user/provisioned store, DeferredOtherUsers is not treated as removed).
                        bool activeRegistrationGone = rescanPkg == null ||
                                                      (!rescanPkg.IsInstalledForActiveUser && !rescanPkg.Provisioned);

                        if (rm.Success && rm.VerifiedRemoved && activeRegistrationGone && !(rm.DeferredOtherUsers && !livePkg.IsInstalledForActiveUser && !livePkg.Provisioned))
                        {
                            appxOutcome = "UNINSTALL_SUCCESS";
                            resulting = "Removed";
                            appxOk = true;
                            _failedMessagesByKey.TryRemove(app.AppKey, out _);
                            _restartRequiredKeys.TryRemove(app.AppKey, out _);
                            appxMsg = rescanPkg == null
                                ? $"Uninstalled MSIX package '{app.Name}' via {rm.ExecutionMethod} and verified absent."
                                : $"Uninstalled MSIX package '{app.Name}' via {rm.ExecutionMethod} and verified absent for the current user; the staged copy is gone and registrations belonging to other profiles were left untouched.";
                            batch.RemovedCount++;
                            batch.VerifiedCount++;
                        }
                        else
                        {
                            appxOutcome = "UNINSTALL_FAILED";
                            resulting = "Installed";
                            appxMsg = string.IsNullOrWhiteSpace(rm.ErrorMessage)
                                ? $"Failed to remove MSIX package '{app.Name}'."
                                : rm.ErrorMessage;
                            _failedMessagesByKey[app.AppKey] = appxMsg;
                            batch.FailedCount++;
                        }

                        var appxRes = new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = rm.ExecutionMethod,
                            PreviousState = "Installed",
                            ResultingState = resulting,
                            Outcome = appxOutcome,
                            Verified = appxOk,
                            Success = appxOk,
                            Message = appxMsg
                        };
                        batch.Results.Add(appxRes);
                        RecordHistory(new DebloatHistoryEntryDto
                        {
                            Kind = "AppUninstall",
                            TargetId = app.AppKey,
                            Title = app.Name,
                            Mechanism = rm.ExecutionMethod,
                            Outcome = appxOutcome,
                            Verified = appxOk,
                            Message = appxMsg
                        });
                        continue;
                    }

                    // Win32 / MSI Live pre-execution registry revalidation
                    var liveRegEntries = _host.ReadRegistryUninstallEntries()
                        .Where(IsVisibleInProgramsAndFeatures)
                        .GroupBy(r => $"REG:{r.HiveScope}:{r.SubKeyName}", StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                    if (!liveRegEntries.TryGetValue(key, out var liveRec))
                    {
                        _failedMessagesByKey.TryRemove(app.AppKey, out _);
                        batch.AlreadyUninstalledCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = app.UninstallMechanism,
                            PreviousState = "Installed",
                            ResultingState = "Removed",
                            Outcome = "ALREADY_UNINSTALLED",
                            Verified = true,
                            Success = true,
                            Message = "Application registration is already absent on live pre-execution registry check."
                        });
                        continue;
                    }

                    bool isUserScope = liveRec.HiveScope.StartsWith("User", StringComparison.OrdinalIgnoreCase);
                    if (isUserScope && !string.IsNullOrWhiteSpace(liveRec.OwnerSid) && !string.IsNullOrWhiteSpace(_host.ActiveUserSid) &&
                        !liveRec.OwnerSid.Equals(_host.ActiveUserSid, StringComparison.OrdinalIgnoreCase))
                    {
                        batch.FailedCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = app.UninstallMechanism,
                            Outcome = "BLOCKED_BY_POLICY",
                            Message = $"Cross-user uninstall blocked: registration belongs to SID '{liveRec.OwnerSid}', active user is '{_host.ActiveUserSid}'."
                        });
                        continue;
                    }

                    var parsedLive = ResolveEffectiveUninstallCommand(liveRec, _host.FileExists);
                    if (!parsedLive.IsValid)
                    {
                        batch.UnsupportedSkippedCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = "None",
                            Outcome = "UNSUPPORTED_UNINSTALLER",
                            Message = parsedLive.InvalidReason
                        });
                        continue;
                    }

                    bool needElevation = !isUserScope && (!BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated() || !request.CallerIsElevated);
                    if (needElevation && !_host.SupportsInteractiveUi)
                    {
                        batch.FailedCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = parsedLive.Mechanism,
                            Outcome = "BLOCKED_BY_POLICY",
                            Message = "Administrator elevation is required for machine-wide uninstallation in non-interactive mode."
                        });
                        continue;
                    }

                    if (_host.IsSystemSession && isUserScope)
                    {
                        batch.FailedCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = parsedLive.Mechanism,
                            Outcome = "BLOCKED_BY_POLICY",
                            Message = "Cannot run per-user (HKCU) uninstaller from Session 0 LocalSystem without active user token."
                        });
                        continue;
                    }

                    try
                    {
                        _backupManager?.CaptureGenericTweak(
                            "Debloat",
                            app.AppKey,
                            app.Name,
                            "InstalledSoftware",
                            parsedLive.Mechanism,
                            $"Installed ({app.Version})",
                            "Uninstalled",
                            parsedLive.DisplayCommand,
                            false,
                            "HIGH");
                    }
                    catch { }

                    if (!_host.SupportsInteractiveUi)
                    {
                        batch.FailedCount++;
                        batch.Results.Add(new UninstallAppResultDto
                        {
                            AppKey = app.AppKey,
                            Name = app.Name,
                            Publisher = app.Publisher,
                            Mechanism = parsedLive.Mechanism,
                            Outcome = "UNINSTALL_FAILED",
                            Message = $"Interactive uninstaller for '{app.Name}' cannot show UI inside non-interactive Session 0."
                        });
                        continue;
                    }

                    var runRes = await _host.ExecuteRegisteredUninstallerAsync(
                        parsedLive,
                        perUser: isUserScope,
                        requireElevation: needElevation,
                        isStillRegistered: () => _host.ReadRegistryUninstallEntries()
                            .Any(r => $"REG:{r.HiveScope}:{r.SubKeyName}".Equals(key, StringComparison.OrdinalIgnoreCase)),
                        ct: ct).ConfigureAwait(false);
                    bool execOk = parsedLive.Mechanism == "MsiExec" ? runRes.IsMsiSuccess : runRes.IsExeSuccess;
                    bool rebootExit = runRes.RebootRequired || runRes.IsRebootExit;
                    string execDetail = runRes.TimedOut
                        ? "Uninstaller timed out."
                        : !runRes.Started
                            ? (!string.IsNullOrWhiteSpace(runRes.CombinedError) ? runRes.CombinedError : "Uninstaller failed to start.")
                            : $"Exit code {runRes.ExitCode}{(string.IsNullOrWhiteSpace(runRes.CombinedError) ? "" : $": {runRes.CombinedError}")}";

                    // Mandatory read-back verification against a fresh Windows Uninstall registry scan
                    var readbackScan = await ScanInstalledApplicationsAsync(ct).ConfigureAwait(false);
                    bool stillPresent = readbackScan.Apps.Any(a =>
                        a.AppKey.Equals(app.AppKey, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(app.ProductCode) && a.ProductCode.Equals(app.ProductCode, StringComparison.OrdinalIgnoreCase)));

                    // The registration is authoritative: vendor uninstallers do not use exit codes consistently.
                    bool userCancelled = stillPresent && runRes.ExitCode is 1223 or 1602;
                    bool alreadyUninstExit = !stillPresent && parsedLive.Mechanism == "MsiExec" && runRes.ExitCode == 1605;
                    bool verifiedRemoved = !stillPresent && runRes.Started;
                    bool pendingReboot = stillPresent && rebootExit;

                    string outcome = userCancelled
                        ? "USER_CANCELLED"
                        : alreadyUninstExit
                            ? "ALREADY_UNINSTALLED"
                            : verifiedRemoved
                                ? "UNINSTALL_SUCCESS"
                                : pendingReboot
                                    ? "RESTART_REQUIRED"
                                    : "UNINSTALL_FAILED";
                    string resultingState = verifiedRemoved || alreadyUninstExit
                        ? "Removed"
                        : pendingReboot
                            ? "Restart Required"
                            : "Installed";

                    string msg = outcome switch
                    {
                        "USER_CANCELLED" => $"Uninstall cancelled by user (exit code {runRes.ExitCode}).",
                        "ALREADY_UNINSTALLED" => "Windows Installer reported product already uninstalled (exit code 1605) and registration is absent.",
                        "UNINSTALL_SUCCESS" => rebootExit
                            ? $"Uninstalled via {parsedLive.Mechanism} and verified absent (restart recommended to finalize cleanup; exit code {runRes.ExitCode})."
                            : $"Uninstalled via {parsedLive.Mechanism} and verified absent on fresh Windows inventory scan (exit code {runRes.ExitCode}).",
                        "RESTART_REQUIRED" => $"Uninstaller finished with reboot-required exit code {runRes.ExitCode}; application remains registered until Windows restarts.",
                        _ => execOk
                            ? $"Uninstaller exited with code {runRes.ExitCode}, but application remains registered in Windows. It was cancelled, or is still finishing in another window; refresh to check."
                            : $"Uninstaller failed ({execDetail})."
                    };

                    if (outcome == "RESTART_REQUIRED")
                    {
                        _restartRequiredKeys[app.AppKey] = 1;
                        _failedMessagesByKey.TryRemove(app.AppKey, out _);
                    }
                    else if (outcome is "UNINSTALL_SUCCESS" or "ALREADY_UNINSTALLED")
                    {
                        _restartRequiredKeys.TryRemove(app.AppKey, out _);
                        _failedMessagesByKey.TryRemove(app.AppKey, out _);
                    }
                    else if (outcome == "UNINSTALL_FAILED")
                    {
                        _failedMessagesByKey[app.AppKey] = msg;
                    }

                    var itemResult = new UninstallAppResultDto
                    {
                        AppKey = app.AppKey,
                        Name = app.Name,
                        Publisher = app.Publisher,
                        Mechanism = parsedLive.Mechanism,
                        PreviousState = "Installed",
                        ResultingState = resultingState,
                        Outcome = outcome,
                        ExitCode = runRes.ExitCode,
                        Verified = verifiedRemoved || alreadyUninstExit,
                        Success = verifiedRemoved || alreadyUninstExit,
                        Message = msg
                    };

                    batch.Results.Add(itemResult);
                    RecordHistory(new DebloatHistoryEntryDto
                    {
                        Kind = "AppUninstall",
                        TargetId = app.AppKey,
                        Title = app.Name,
                        Mechanism = parsedLive.Mechanism,
                        Outcome = itemResult.Outcome,
                        Verified = itemResult.Verified,
                        Message = itemResult.Message
                    });

                    switch (outcome)
                    {
                        case "UNINSTALL_SUCCESS":
                            batch.RemovedCount++;
                            batch.VerifiedCount++;
                            break;
                        case "ALREADY_UNINSTALLED":
                            batch.AlreadyUninstalledCount++;
                            break;
                        case "USER_CANCELLED":
                            batch.UserCancelledCount++;
                            break;
                        case "RESTART_REQUIRED":
                            batch.PendingRebootCount++;
                            break;
                        default:
                            batch.FailedCount++;
                            break;
                    }
                }
                finally
                {
                    _inProgressKeys.TryRemove(app.AppKey, out _);
                }
            }

            progress?.Invoke(95, "Refreshing final Windows application inventory...");
            batch.UpdatedAppsScan = await ScanInstalledApplicationsAsync(ct).ConfigureAwait(false);
            batch.Success = batch.FailedCount == 0 && batch.RunningBlockedCount == 0 && batch.UnsupportedSkippedCount == 0;
            batch.Message = $"Uninstall complete: {batch.VerifiedCount} uninstalled, {batch.AlreadyUninstalledCount} already uninstalled" +
                            (batch.PendingRebootCount > 0 ? $", {batch.PendingRebootCount} restart required" : "") +
                            (batch.UserCancelledCount > 0 ? $", {batch.UserCancelledCount} cancelled" : "") +
                            $", {batch.ProtectedSkippedCount + batch.RunningBlockedCount} blocked, {batch.UnsupportedSkippedCount} unsupported, {batch.FailedCount} failed.";
            progress?.Invoke(100, batch.Message);
            return batch;
        }

        public static ParsedUninstallCommand ParseUninstallCommand(
            string subKeyName,
            string preferredCommand,
            string rawUninstallString,
            bool isQuietCommand,
            bool isWindowsInstaller,
            Func<string, bool> fileExists)
        {
            // 1. Check strict MSI GUID product code first (SubKey or MsiExec command)
            var guidMatch = MsiGuidRegex.Match(subKeyName ?? string.Empty);
            if (!guidMatch.Success && !string.IsNullOrWhiteSpace(preferredCommand) &&
                preferredCommand.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            {
                guidMatch = MsiGuidRegex.Match(preferredCommand);
            }
            if (!guidMatch.Success && !string.IsNullOrWhiteSpace(rawUninstallString) &&
                rawUninstallString.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            {
                guidMatch = MsiGuidRegex.Match(rawUninstallString);
            }

            if (guidMatch.Success && Guid.TryParse(guidMatch.Value, out var parsedGuid) &&
                (isWindowsInstaller ||
                 (!string.IsNullOrWhiteSpace(preferredCommand) && preferredCommand.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(rawUninstallString) && rawUninstallString.Contains("msiexec", StringComparison.OrdinalIgnoreCase))))
            {
                string canonicalGuid = $"{{{parsedGuid.ToString().ToUpperInvariant()}}}";
                string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string msiExe = Path.Combine(string.IsNullOrEmpty(sysDir) ? @"C:\Windows\System32" : sysDir, "msiexec.exe");
                // Interactive, as from Control Panel: Windows Installer asks to confirm and handles any restart itself.
                var args = new[] { "/x", canonicalGuid };
                return new ParsedUninstallCommand(
                    IsValid: true,
                    Mechanism: "MsiExec",
                    FilePath: msiExe,
                    Arguments: args,
                    ProductCode: canonicalGuid,
                    QuietSupported: false,
                    DisplayCommand: $"msiexec.exe /x {canonicalGuid}",
                    InvalidReason: string.Empty,
                    RawArguments: $"/x {canonicalGuid}");
            }

            string cmd = (preferredCommand ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cmd))
            {
                return new ParsedUninstallCommand(false, "None", "", Array.Empty<string>(), "", false, "", "Missing uninstall command in Windows registry.");
            }


            string lower = cmd.ToLowerInvariant();
            if (lower.StartsWith("http://", StringComparison.Ordinal) ||
                lower.StartsWith("https://", StringComparison.Ordinal) ||
                lower.StartsWith("ms-settings:", StringComparison.Ordinal) ||
                lower.Contains("explorer.exe", StringComparison.Ordinal))
            {
                return new ParsedUninstallCommand(false, "None", "", Array.Empty<string>(), "", false, cmd, "URL/browser/explorer uninstaller is not a verifiable local uninstaller.");
            }

            if (!SplitExecutableAndArguments(cmd, fileExists, out string exePath, out string rawArgs))
            {
                return new ParsedUninstallCommand(false, "None", "", Array.Empty<string>(), "", false, cmd, "Uninstaller executable path not found or ambiguous.");
            }

            bool isScript = exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            if (HasShellOperator(rawArgs) || cmd.Contains('\n') || cmd.Contains('\r') || (isScript && exePath.IndexOfAny(new[] { '&', '|', '<', '>', '^' }) >= 0))
            {
                return new ParsedUninstallCommand(false, "None", "", Array.Empty<string>(), "", false, cmd, "Unsafe shell metacharacters in uninstall string; blocked by security policy.");
            }

            // Reject bare cmd / powershell strings in untrusted registry entries
            string exeName = Path.GetFileName(exePath);
            if (exeName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("wscript.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("cscript.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedUninstallCommand(false, "None", "", Array.Empty<string>(), "", false, cmd, $"Script/shell wrapper uninstaller '{exeName}' is blocked for safety.");
            }

            string display = rawArgs.Length > 0 ? $"\"{exePath}\" {rawArgs}" : $"\"{exePath}\"";
            return new ParsedUninstallCommand(
                IsValid: true,
                Mechanism: "ExeUninstaller",
                FilePath: exePath,
                Arguments: TokenizeArgs(rawArgs),
                ProductCode: string.Empty,
                QuietSupported: isQuietCommand,
                DisplayCommand: display,
                InvalidReason: string.Empty,
                RawArguments: rawArgs);
        }

        // Quoted text is data (paths such as "AT&T"); an unquoted operator means the entry expects a shell.
        private static bool HasShellOperator(string arguments)
        {
            bool inQuotes = false;
            foreach (char c in arguments)
            {
                if (c == '"') inQuotes = !inQuotes;
                else if (!inQuotes && c is '&' or '|' or ';' or '<' or '>' or '`') return true;
            }
            return false;
        }

        // Bare names such as "rundll32.exe" resolve only against the Windows directories, never PATH or the cwd.
        private static bool TryResolveExecutable(string candidate, Func<string, bool> fileExists, out string resolved)
        {
            resolved = candidate;
            if (candidate.IndexOfAny(new[] { '\\', '/' }) >= 0) return fileExists(candidate);

            foreach (var folder in new[] { Environment.SpecialFolder.System, Environment.SpecialFolder.Windows })
            {
                resolved = Path.Combine(Environment.GetFolderPath(folder), candidate);
                if (fileExists(resolved)) return true;
            }
            return false;
        }

        private static bool SplitExecutableAndArguments(
            string commandLine,
            Func<string, bool> fileExists,
            out string exePath,
            out string rawArguments)
        {
            exePath = string.Empty;
            rawArguments = string.Empty;
            string expanded = Environment.ExpandEnvironmentVariables(commandLine.Trim());

            if (expanded.StartsWith("\"", StringComparison.Ordinal))
            {
                int close = expanded.IndexOf('"', 1);
                if (close <= 1 || !TryResolveExecutable(expanded[1..close].Trim(), fileExists, out exePath)) return false;
                rawArguments = expanded[(close + 1)..].Trim();
                return true;
            }

            // Try matching `.exe`, `.bat`, or `.cmd` boundary cleanly, validating existence
            int idx = 0;
            while (idx < expanded.Length)
            {
                int nextPos = -1;
                foreach (string ext in new[] { ".exe", ".bat", ".cmd" })
                {
                    int p = expanded.IndexOf(ext, idx, StringComparison.OrdinalIgnoreCase);
                    if (p >= 0 && (nextPos < 0 || p < nextPos))
                        nextPos = p;
                }
                if (nextPos < 0) break;
                int end = nextPos + 4;
                if (end == expanded.Length || char.IsWhiteSpace(expanded[end]))
                {
                    if (TryResolveExecutable(expanded[..end].Trim(), fileExists, out exePath))
                    {
                        rawArguments = expanded[end..].Trim();
                        return true;
                    }
                }
                idx = nextPos + 4;
            }

            if (fileExists(expanded))
            {
                exePath = expanded;
                return true;
            }

            // Extensionless system tool, e.g. "rundll32 dfshim.dll,ShArpMaintain ..."
            string first = expanded.Split(' ', 2)[0];
            if (first.Length > 0 && !Path.HasExtension(first) && first.IndexOfAny(new[] { '\\', '/' }) < 0 &&
                TryResolveExecutable(first + ".exe", fileExists, out exePath))
            {
                rawArguments = expanded[first.Length..].Trim();
                return true;
            }

            return false;
        }
        private static List<string> TokenizeArgs(string remainder)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(remainder)) return tokens;

            var current = new System.Text.StringBuilder();
            bool inQuotes = false;
            foreach (char c in remainder)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }
                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                    continue;
                }
                current.Append(c);
            }
            if (current.Length > 0) tokens.Add(current.ToString());
            return tokens;
        }

        private static List<string> DetectRunningProcessesForApp(
            string displayName,
            string installLocation,
            string uninstallerPath,
            IReadOnlyList<RunningProcessSample> processes)
        {
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string normLoc = (installLocation ?? string.Empty).Trim().TrimEnd('\\').Replace('/', '\\');
            bool hasValidLoc = normLoc.Length >= 8 &&
                               !normLoc.EndsWith(@"\Program Files", StringComparison.OrdinalIgnoreCase) &&
                               !normLoc.EndsWith(@"\Program Files (x86)", StringComparison.OrdinalIgnoreCase) &&
                               !normLoc.EndsWith(@"\Windows", StringComparison.OrdinalIgnoreCase);

            foreach (var p in processes)
            {
                if (p.ProcessId <= 4) continue;
                string procExe = (p.ExecutablePath ?? string.Empty).Trim().Replace('/', '\\');

                // Match process running directly inside the app's own InstallLocation directory (excluding the uninstaller itself)
                if (hasValidLoc && !string.IsNullOrEmpty(procExe) &&
                    procExe.StartsWith(normLoc + @"\", StringComparison.OrdinalIgnoreCase) &&
                    !procExe.Equals(uninstallerPath, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(p.ProcessName);
                }
            }

            return matched.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string FormatInstallDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            if (raw.Length == 8 && int.TryParse(raw[..4], out int y) && int.TryParse(raw.Substring(4, 2), out int m) && int.TryParse(raw.Substring(6, 2), out int d))
            {
                if (y is >= 1995 and <= 2099 && m is >= 1 and <= 12 && d is >= 1 and <= 31)
                    return $"{y:0000}-{m:00}-{d:00}";
            }
            return raw;
        }

        private static string ClassifyUiCategory(string eligibilityState, string ruleCode, bool isAppx)
        {
            if (eligibilityState == "PROTECTED")
            {
                if (ruleCode == "RUNTIME_DEPENDENCY") return "Runtime & Framework";
                if (ruleCode is "DRIVER_AUDIO_GPU" or "OEM_DEVICE_MGMT") return "Driver & Hardware";
                return "System Component";
            }
            return isAppx ? "Store / AppX" : "Desktop App";
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _appIconCache =
            new(StringComparer.OrdinalIgnoreCase);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private static string? ResolveAppIconBase64(string displayIcon, string productCode, string uninstallExePath)
        {
            if (!OperatingSystem.IsWindows()) return null;

            string? resolved = ExtractFromDisplayIconSpec(displayIcon);
            if (!string.IsNullOrEmpty(resolved)) return resolved;

            string? msiProductIcon = ResolveMsiProductIconSpec(productCode);
            if (!string.IsNullOrEmpty(msiProductIcon))
            {
                resolved = ExtractFromDisplayIconSpec(msiProductIcon);
                if (!string.IsNullOrEmpty(resolved)) return resolved;
            }

            if (!string.IsNullOrWhiteSpace(uninstallExePath))
            {
                string fileName = Path.GetFileName(uninstallExePath);
                if (!fileName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Equals("regsvr32.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ExtractFromDisplayIconSpec(uninstallExePath);
                }
            }

            return null;
        }

        private static string? ResolveMsiProductIconSpec(string productCode)
        {
            if (string.IsNullOrWhiteSpace(productCode) || !Guid.TryParse(productCode, out var guid))
                return null;

            string raw = guid.ToString("N").ToUpperInvariant(); // 32 hex chars
            if (raw.Length != 32) return null;

            // Windows Installer packed GUID format used under Installer\Products\<packedGuid>\ProductIcon
            char[] packed = new char[32];
            for (int i = 0; i < 8; i++) packed[i] = raw[7 - i];
            for (int i = 0; i < 4; i++) packed[8 + i] = raw[11 - i];
            for (int i = 0; i < 4; i++) packed[12 + i] = raw[15 - i];
            for (int i = 16; i < 32; i += 2)
            {
                packed[i] = raw[i + 1];
                packed[i + 1] = raw[i];
            }
            string packedGuid = new(packed);

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey($@"SOFTWARE\Classes\Installer\Products\{packedGuid}", writable: false);
                string? val = hklm?.GetValue("ProductIcon")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) return val;

                using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
                    .OpenSubKey($@"Software\Microsoft\Installer\Products\{packedGuid}", writable: false);
                val = hkcu?.GetValue("ProductIcon")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
            catch { }

            return null;
        }

        private static string? ExtractFromDisplayIconSpec(string? rawSpec)
        {
            if (string.IsNullOrWhiteSpace(rawSpec)) return null;
            string cacheKey = rawSpec.Trim();
            if (_appIconCache.TryGetValue(cacheKey, out string? cached))
                return cached;

            string? dataUri = null;
            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(cacheKey);
                int iconIndex = 0;
                string pathPart = expanded;

                int lastComma = expanded.LastIndexOf(',');
                if (lastComma > 0)
                {
                    string idxStr = expanded[(lastComma + 1)..].Trim().Trim('"');
                    if (int.TryParse(idxStr, out int parsedIdx))
                    {
                        iconIndex = parsedIdx == -1 ? 0 : parsedIdx;
                        pathPart = expanded[..lastComma];
                    }
                }

                pathPart = pathPart.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(pathPart) || !File.Exists(pathPart))
                {
                    _appIconCache[cacheKey] = null;
                    return null;
                }

                string ext = Path.GetExtension(pathPart);
                if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
                {
                    using var ico = new System.Drawing.Icon(pathPart, 32, 32);
                    dataUri = IconToPngDataUri(ico);
                }
                else
                {
                    // Prefer indexed icon extraction when an explicit index, resource DLL, or extensionless MSI ProductIcon is specified
                    if (iconIndex != 0 || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(ext))
                    {
                        IntPtr[] large = new IntPtr[1];
                        IntPtr[] small = new IntPtr[1];
                        uint count = ExtractIconEx(pathPart, iconIndex, large, small, 1);
                        IntPtr hIcon = large[0] != IntPtr.Zero ? large[0] : small[0];
                        if (count > 0 && hIcon != IntPtr.Zero)
                        {
                            try
                            {
                                using var ico = System.Drawing.Icon.FromHandle(hIcon);
                                dataUri = IconToPngDataUri(ico);
                            }
                            finally
                            {
                                if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                                if (small[0] != IntPtr.Zero) DestroyIcon(small[0]);
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(dataUri) && (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(ext)))
                    {
                        try
                        {
                            using var ico = System.Drawing.Icon.ExtractAssociatedIcon(pathPart);
                            if (ico != null)
                                dataUri = IconToPngDataUri(ico);
                        }
                        catch { }
                    }

                    if (string.IsNullOrEmpty(dataUri) && string.IsNullOrEmpty(ext))
                    {
                        try
                        {
                            using var ico = new System.Drawing.Icon(pathPart, 32, 32);
                            dataUri = IconToPngDataUri(ico);
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                dataUri = null;
            }

            _appIconCache[cacheKey] = dataUri;
            return dataUri;
        }

        private static string IconToPngDataUri(System.Drawing.Icon icon)
        {
            using var bmp = icon.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return $"data:image/png;base64,{Convert.ToBase64String(ms.ToArray())}";
        }
    }
}
