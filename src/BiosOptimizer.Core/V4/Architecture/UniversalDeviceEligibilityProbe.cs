#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using BiosOptimizer.Core.Services;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Architecture
{
    public sealed class RegistryWriteProbeResult
    {
        public bool Exists { get; set; }
        public bool KeyExists { get; set; }
        public bool ParentExists { get; set; }
        public bool ValueExists { get; set; }
        public object? CurrentValue { get; set; }
        public RegistryValueKind? CurrentValueKind { get; set; }
        public bool CanWrite { get; set; }
        public bool RequiresAdmin { get; set; }
        public bool PermissionDeniedByAcl { get; set; }
        public bool RequiresActiveUserSession { get; set; }
        public bool TypeMatches { get; set; } = true;
        public string ResolvedPath { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public int? NativeErrorCode { get; set; }
    }

    public sealed class ServiceProbeResult
    {
        public bool Exists { get; set; }
        public int? StartType { get; set; }
        public string ImagePath { get; set; } = string.Empty;
        public bool CanWriteConfig { get; set; }
        public bool RequiresAdmin { get; set; }
        public bool PermissionDeniedByAcl { get; set; }
        public string[] DependentServices { get; set; } = Array.Empty<string>();
        public string Reason { get; set; } = string.Empty;
        public int? NativeErrorCode { get; set; }
    }

    public sealed class DeviceOsContextSnapshot
    {
        public string OsName { get; set; } = string.Empty;
        public string EditionId { get; set; } = string.Empty;
        public int BuildNumber { get; set; }
        public string Architecture { get; set; } = RuntimeInformation.OSArchitecture.ToString();
        public bool IsElevated { get; set; }
        public bool IsRunningAsSystem { get; set; }
        public bool IsOnAcPower { get; set; } = true;
        public bool IsModernStandby { get; set; }
        public bool HasPendingServicingReboot { get; set; }
        public string? ActiveUserSid { get; set; }
        public bool IsHomeEdition =>
            EditionId.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
            OsName.Contains("Home", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class OperationExecutionAuditRecord
    {
        public string DeviceContext { get; set; } = string.Empty;
        public string OptimizationId { get; set; } = string.Empty;
        public string AuthoritativeOwner { get; set; } = string.Empty;
        public string EligibilityResult { get; set; } = string.Empty;
        public List<string> PrerequisiteChecks { get; set; } = new();
        public string ExecutionMethod { get; set; } = string.Empty;
        public string BeforeState { get; set; } = string.Empty;
        public string OperationResult { get; set; } = string.Empty;
        public string AfterState { get; set; } = string.Empty;
        public bool ReadbackVerified { get; set; }
        public string FailureReason { get; set; } = string.Empty;
        public string? NativeErrorCode { get; set; }
    }

    public interface IEligibilityDeviceAdapter
    {
        DeviceOsContextSnapshot CaptureDeviceContext();
        bool IsElevated();
        bool IsRunningAsSystem();
        string? ResolveActiveUserSid(out string unavailableReason);
        bool IsOnAcPower();
        bool IsModernStandby();
        bool HasPendingServicingReboot();
        RegistryWriteProbeResult ProbeRegistryWrite(
            string hive,
            string subKey,
            string? valueName,
            RegistryValueKind? expectedKind = null,
            bool allowCreateSubKey = true);
        ServiceProbeResult ProbeServiceAccess(string serviceName);
        bool ServiceKeyExists(string serviceKeyName);
        bool HasEnumSubKeys(string relativeSubKeyPath);
        bool HasRegistrySubKeys(string hive, string subKey, string? namePrefix = null);
        bool FileExists(string path);
        bool DirectoryExists(string path);
    }

    public sealed class WindowsEligibilityDeviceAdapter : IEligibilityDeviceAdapter
    {
        public static WindowsEligibilityDeviceAdapter Default { get; } = new();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out NativePowerMethodsStatus lpSystemPowerStatus);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePowerMethodsStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        public DeviceOsContextSnapshot CaptureDeviceContext()
        {
            var winId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
            string productName = !string.IsNullOrWhiteSpace(winId.ProductName) ? winId.ProductName : RuntimeInformation.OSDescription;
            string editionId = winId.EditionId;
            int build = winId.Build > 0 ? winId.Build : Environment.OSVersion.Version.Build;

            string? sid = ResolveActiveUserSid(out _);
            return new DeviceOsContextSnapshot
            {
                OsName = productName,
                EditionId = editionId,
                BuildNumber = build,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                IsElevated = IsElevated(),
                IsRunningAsSystem = IsRunningAsSystem(),
                IsOnAcPower = IsOnAcPower(),
                IsModernStandby = IsModernStandby(),
                HasPendingServicingReboot = HasPendingServicingReboot(),
                ActiveUserSid = sid
            };
        }

        public bool IsElevated()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                if (id.IsSystem) return true;
                var principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public bool IsRunningAsSystem()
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

        public string? ResolveActiveUserSid(out string unavailableReason)
        {
            if (!OperatingSystem.IsWindows())
            {
                unavailableReason = "Windows user session resolution is unavailable on non-Windows hosts.";
                return null;
            }

            if (!IsRunningAsSystem())
            {
                try
                {
                    using var id = WindowsIdentity.GetCurrent();
                    unavailableReason = string.Empty;
                    return id.User?.Value;
                }
                catch (Exception ex)
                {
                    unavailableReason = ex.Message;
                    return null;
                }
            }

            var info = InteractiveUserResolver.ResolveActiveUser();
            if (!info.IsAvailable || string.IsNullOrWhiteSpace(info.UserSid))
            {
                unavailableReason = string.IsNullOrWhiteSpace(info.IneligibilityReason)
                    ? "No active interactive Windows user session is logged in for per-user operations."
                    : info.IneligibilityReason;
                return null;
            }

            // Confirm the active user's registry hive is mounted under HKEY_USERS\{SID}
            try
            {
                using var hku = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                using var userHive = hku.OpenSubKey(info.UserSid, false);
                if (userHive == null)
                {
                    unavailableReason = $"Interactive user registry hive (HKEY_USERS\\{info.UserSid}) is not currently loaded.";
                    return null;
                }
            }
            catch (Exception ex)
            {
                unavailableReason = $"Unable to access user registry hive: {ex.Message}";
                return null;
            }

            unavailableReason = string.Empty;
            return info.UserSid;
        }

        public bool IsOnAcPower()
        {
            if (!OperatingSystem.IsWindows()) return true;
            try
            {
                if (GetSystemPowerStatus(out var st))
                    return st.ACLineStatus != 0;
            }
            catch { }
            return true;
        }

        public bool IsModernStandby()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var pwrKey = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power", false);
                if (pwrKey != null)
                {
                    object? csEnabled = pwrKey.GetValue("CsEnabled");
                    if (csEnabled != null && Convert.ToInt32(csEnabled) == 1)
                        return true;

                    object? aoAc = pwrKey.GetValue("PlatformAoAcOverride");
                    if (aoAc != null && Convert.ToInt32(aoAc) == 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        public bool HasPendingServicingReboot()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using (var cbs = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", false))
                {
                    if (cbs != null) return true;
                }
                using (var cbsInProg = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootInProgress", false))
                {
                    if (cbsInProg != null) return true;
                }
                using (var wu = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", false))
                {
                    if (wu != null) return true;
                }
            }
            catch { }
            return false;
        }

        public RegistryWriteProbeResult ProbeRegistryWrite(
            string hive,
            string subKey,
            string? valueName,
            RegistryValueKind? expectedKind = null,
            bool allowCreateSubKey = true)
        {
            var result = new RegistryWriteProbeResult();
            if (!OperatingSystem.IsWindows())
            {
                result.Reason = "Registry probing is only supported on Windows.";
                return result;
            }

            string cleanSubKey = (subKey ?? string.Empty).Trim().TrimStart('\\');
            bool isElevated = IsElevated();

            if (!TryResolveHiveTarget(hive, cleanSubKey, out RegistryHive targetHive, out string effectiveSubKey, out string resolvedPath, out bool requiresActiveSession, out string resolveError))
            {
                result.RequiresActiveUserSession = requiresActiveSession;
                result.ResolvedPath = resolvedPath;
                result.Reason = resolveError;
                return result;
            }
            result.ResolvedPath = resolvedPath;

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(targetHive, RegistryView.Registry64);

                // Determine exact vs ancestor existence via read-only handle
                using var readKey = baseKey.OpenSubKey(effectiveSubKey, false);
                if (readKey != null)
                {
                    result.Exists = true;
                    result.KeyExists = true;
                    if (!string.IsNullOrWhiteSpace(valueName))
                    {
                        var val = readKey.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (val != null)
                        {
                            result.ValueExists = true;
                            result.CurrentValue = val;
                            try
                            {
                                var actualKind = readKey.GetValueKind(valueName);
                                result.CurrentValueKind = actualKind;
                                if (expectedKind.HasValue && actualKind != expectedKind.Value)
                                {
                                    result.TypeMatches = false;
                                }
                            }
                            catch { }
                        }
                    }
                }
                else
                {
                    int lastSlash = effectiveSubKey.LastIndexOf('\\');
                    string parentPath = lastSlash > 0 ? effectiveSubKey[..lastSlash] : string.Empty;
                    if (!string.IsNullOrEmpty(parentPath))
                    {
                        using var parentKey = baseKey.OpenSubKey(parentPath, false);
                        result.ParentExists = parentKey != null;
                    }
                }

                // If machine hive requires elevation and caller is standard user, classify explicitly BEFORE opening writable
                if (targetHive != RegistryHive.CurrentUser && targetHive != RegistryHive.Users && !isElevated)
                {
                    result.RequiresAdmin = true;
                    result.CanWrite = false;
                    result.Reason = $"Administrator privileges required to modify '{result.ResolvedPath}'.";
                    return result;
                }

                // Key missing and subkey creation is disabled for this target
                if (!result.KeyExists && !allowCreateSubKey)
                {
                    result.CanWrite = false;
                    result.Reason = $"Registry key '{result.ResolvedPath}' does not exist on this device.";
                    return result;
                }

                // Walk to the target key OR deepest existing ancestor to verify actual write/create ACL permissions
                string? probePath = FindDeepestExistingSubKey(baseKey, effectiveSubKey);
                if (probePath == null)
                {
                    result.CanWrite = false;
                    result.Reason = $"Registry ancestor path does not exist for '{result.ResolvedPath}'.";
                    return result;
                }

                RegistryRights requiredRights = result.KeyExists
                    ? RegistryRights.SetValue | RegistryRights.ReadKey
                    : RegistryRights.CreateSubKey | RegistryRights.ReadKey;

                try
                {
                    using var writeCheck = baseKey.OpenSubKey(
                        probePath,
                        RegistryKeyPermissionCheck.ReadWriteSubTree,
                        requiredRights);

                    if (writeCheck != null)
                    {
                        bool isDshWidgetsPolicy = targetHive == RegistryHive.LocalMachine &&
                                                  effectiveSubKey.Equals(@"SOFTWARE\Policies\Microsoft\Dsh", StringComparison.OrdinalIgnoreCase) &&
                                                  string.Equals(valueName, "AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase);

                        bool alreadyZero = result.ValueExists &&
                                           string.Equals(result.CurrentValue?.ToString()?.Trim(), "0", StringComparison.OrdinalIgnoreCase);

                        if (isDshWidgetsPolicy && !alreadyZero && UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected())
                        {
                            result.CanWrite = false;
                            result.PermissionDeniedByAcl = true;
                            result.NativeErrorCode = unchecked((int)0x80070005);
                            result.Reason = "Protected by active Windows kernel driver UCPD.sys (Feature=UCPDWIDGETS), which blocks programmatic writes to HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\\AllowNewsAndInterests (0x80070005).";
                        }
                        else
                        {
                            result.CanWrite = true;
                            result.Reason = "Registry target passed path, type, and write-access prerequisite checks.";
                        }
                    }
                    else
                    {
                        result.CanWrite = false;
                        result.Reason = $"Unable to open writable handle to '{probePath}'.";
                    }
                }
                catch (SecurityException secEx)
                {
                    result.CanWrite = false;
                    result.RequiresAdmin = !isElevated;
                    result.PermissionDeniedByAcl = isElevated;
                    result.NativeErrorCode = secEx.HResult;
                    result.Reason = isElevated
                        ? $"Registry key '{probePath}' is ACL-locked (e.g. TrustedInstaller/System policy protection): {secEx.Message}"
                        : $"Administrator privileges required for '{probePath}': {secEx.Message}";
                }
                catch (UnauthorizedAccessException unauthEx)
                {
                    result.CanWrite = false;
                    result.RequiresAdmin = !isElevated;
                    result.PermissionDeniedByAcl = isElevated;
                    result.NativeErrorCode = unauthEx.HResult;
                    result.Reason = isElevated
                        ? $"Registry key '{probePath}' denied write access (ACL/System policy): {unauthEx.Message}"
                        : $"Administrator privileges required for '{probePath}': {unauthEx.Message}";
                }
            }
            catch (Exception ex)
            {
                result.CanWrite = false;
                result.NativeErrorCode = ex.HResult;
                result.Reason = $"Registry prerequisite probe failed: {ex.Message}";
            }

            return result;
        }

        public ServiceProbeResult ProbeServiceAccess(string serviceName)
        {
            var res = new ServiceProbeResult();
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(serviceName))
            {
                res.Reason = "Service name is empty or OS is unsupported.";
                return res;
            }

            string cleanName = serviceName.Trim();
            string subKey = $@"SYSTEM\CurrentControlSet\Services\{cleanName}";
            bool isElevated = IsElevated();

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var readKey = baseKey.OpenSubKey(subKey, false);
                if (readKey == null)
                {
                    res.Exists = false;
                    res.Reason = $"Windows service '{cleanName}' is not installed on this device.";
                    return res;
                }

                res.Exists = true;
                var startRaw = readKey.GetValue("Start");
                if (startRaw != null && int.TryParse(startRaw.ToString(), out int startVal))
                    res.StartType = startVal;
                res.ImagePath = readKey.GetValue("ImagePath")?.ToString() ?? string.Empty;
                if (readKey.GetValue("DependOnService") is string[] deps)
                    res.DependentServices = deps.Where(d => !string.IsNullOrWhiteSpace(d)).ToArray();

                if (!isElevated)
                {
                    res.RequiresAdmin = true;
                    res.CanWriteConfig = false;
                    res.Reason = $"Administrator privileges required to modify Windows service '{cleanName}'.";
                    return res;
                }

                try
                {
                    using var writeCheck = baseKey.OpenSubKey(
                        subKey,
                        RegistryKeyPermissionCheck.ReadWriteSubTree,
                        RegistryRights.SetValue | RegistryRights.ReadKey);

                    if (writeCheck != null)
                    {
                        res.CanWriteConfig = true;
                        res.Reason = $"Service '{cleanName}' exists and startup configuration is writable.";
                    }
                    else
                    {
                        res.CanWriteConfig = false;
                        res.Reason = $"Unable to obtain writable handle for service '{cleanName}'.";
                    }
                }
                catch (SecurityException secEx)
                {
                    res.CanWriteConfig = false;
                    res.PermissionDeniedByAcl = true;
                    res.NativeErrorCode = secEx.HResult;
                    res.Reason = $"Service '{cleanName}' is protected by Windows service ACL / PPL: {secEx.Message}";
                }
                catch (UnauthorizedAccessException unauthEx)
                {
                    res.CanWriteConfig = false;
                    res.PermissionDeniedByAcl = true;
                    res.NativeErrorCode = unauthEx.HResult;
                    res.Reason = $"Service '{cleanName}' denied startup modification access: {unauthEx.Message}";
                }
            }
            catch (Exception ex)
            {
                res.NativeErrorCode = ex.HResult;
                res.Reason = $"Failed to probe Windows service '{cleanName}': {ex.Message}";
            }

            return res;
        }

        public bool ServiceKeyExists(string serviceKeyName)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(serviceKeyName)) return false;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceKeyName.Trim()}", false);
                return key != null;
            }
            catch
            {
                return false;
            }
        }

        public bool HasEnumSubKeys(string relativeSubKeyPath)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(relativeSubKeyPath)) return false;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(relativeSubKeyPath.Trim().TrimStart('\\'), false);
                return key != null && key.SubKeyCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public bool HasRegistrySubKeys(string hive, string subKey, string? namePrefix = null)
        {
            if (!OperatingSystem.IsWindows()) return false;
            string cleanSubKey = (subKey ?? string.Empty).Trim().TrimStart('\\');
            if (!TryResolveHiveTarget(hive, cleanSubKey, out RegistryHive targetHive, out string effectiveSubKey, out _, out _, out _))
                return false;

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(targetHive, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(effectiveSubKey, false);
                if (key == null) return false;
                if (string.IsNullOrEmpty(namePrefix))
                    return key.SubKeyCount > 0;
                return key.GetSubKeyNames().Any(n => n.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        private bool TryResolveHiveTarget(
            string hive,
            string cleanSubKey,
            out RegistryHive targetHive,
            out string effectiveSubKey,
            out string resolvedPath,
            out bool requiresActiveUserSession,
            out string errorReason)
        {
            targetHive = RegistryHive.CurrentUser;
            effectiveSubKey = cleanSubKey;
            resolvedPath = $"{NormalizeHiveName(hive)}\\{cleanSubKey}";
            requiresActiveUserSession = false;
            errorReason = string.Empty;

            string normHive = NormalizeHiveName(hive);
            if (normHive == "HKCU")
            {
                if (IsRunningAsSystem())
                {
                    string? activeSid = ResolveActiveUserSid(out string sidErr);
                    if (string.IsNullOrWhiteSpace(activeSid))
                    {
                        requiresActiveUserSession = true;
                        errorReason = sidErr;
                        return false;
                    }
                    targetHive = RegistryHive.Users;
                    effectiveSubKey = string.IsNullOrEmpty(cleanSubKey) ? activeSid : $"{activeSid}\\{cleanSubKey}";
                    resolvedPath = $"HKU\\{effectiveSubKey}";
                    return true;
                }

                targetHive = RegistryHive.CurrentUser;
                resolvedPath = $"HKCU\\{cleanSubKey}";
                return true;
            }

            if (normHive == "HKLM") { targetHive = RegistryHive.LocalMachine; return true; }
            if (normHive == "HKCR") { targetHive = RegistryHive.ClassesRoot; return true; }
            if (normHive == "HKU") { targetHive = RegistryHive.Users; return true; }

            errorReason = $"Unsupported registry hive '{hive}'.";
            return false;
        }

        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

        public static string NormalizeHiveName(string hive)
        {
            string h = (hive ?? string.Empty).Trim().ToUpperInvariant();
            return h switch
            {
                "HKEY_LOCAL_MACHINE" or "HKLM" => "HKLM",
                "HKEY_CURRENT_USER" or "HKCU" => "HKCU",
                "HKEY_CLASSES_ROOT" or "HKCR" => "HKCR",
                "HKEY_USERS" or "HKU" => "HKU",
                _ => h
            };
        }

        private static string? FindDeepestExistingSubKey(RegistryKey baseKey, string subKeyPath)
        {
            string cur = subKeyPath;
            while (!string.IsNullOrEmpty(cur))
            {
                using var check = baseKey.OpenSubKey(cur, false);
                if (check != null) return cur;

                int slash = cur.LastIndexOf('\\');
                cur = slash > 0 ? cur[..slash] : string.Empty;
            }
            return string.Empty;
        }
    }

    /// <summary>
    /// Shared process-wide prerequisite & execution verification facade.
    /// Allows cross-device test suites to override the underlying device adapter deterministically.
    /// </summary>
    public static class UniversalDeviceEligibilityProbe
    {
        private static readonly object _sync = new();
        private static IEligibilityDeviceAdapter _adapter = WindowsEligibilityDeviceAdapter.Default;

        public static IEligibilityDeviceAdapter Current
        {
            get { lock (_sync) return _adapter; }
        }

        public static void SetAdapter(IEligibilityDeviceAdapter? adapter)
        {
            lock (_sync) _adapter = adapter ?? WindowsEligibilityDeviceAdapter.Default;
        }

        public static void ResetAdapter()
        {
            lock (_sync) _adapter = WindowsEligibilityDeviceAdapter.Default;
        }

        /// <summary>
        /// Optional test hook allowing automated unit tests to deterministically simulate active or inactive UCPD.sys Widgets kernel protection.
        /// </summary>
        public static Func<bool>? UcpdWidgetsProtectionHook { get; set; }

        /// <summary>
        /// Non-mutating detection of active Windows UserChoice Protection Driver (UCPD.sys) kernel protection for Widgets policy keys.
        /// Never modifies UCPD, scheduled tasks, ownership, or DACLs.
        /// </summary>
        public static bool IsUcpdWidgetsPolicyProtected()
        {
            if (UcpdWidgetsProtectionHook != null)
            {
                try { return UcpdWidgetsProtectionHook(); } catch { return false; }
            }

            if (!OperatingSystem.IsWindows()) return false;

            try
            {
                bool ucpdRunning = false;
                try
                {
                    using var sc = new System.ServiceProcess.ServiceController("UCPD");
                    ucpdRunning = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
                }
                catch { }

                if (!ucpdRunning) return false;

                using var ucpdKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SYSTEM\CurrentControlSet\Services\UCPD", false);
                if (ucpdKey == null) return false;

                string partnerCode = ucpdKey.GetValue("NalAndWigetsPartnerCode")?.ToString() ?? string.Empty;
                if (partnerCode.Contains("WIDGETS", StringComparison.OrdinalIgnoreCase))
                    return true;

                // Some builds encode Widgets protection under FeatureV2/FeatureV3 while UCPD service is actively filtering.
                object? featureV2 = ucpdKey.GetValue("FeatureV2");
                object? featureV3 = ucpdKey.GetValue("FeatureV3");
                return featureV2 != null || featureV3 != null;
            }
            catch
            {
                return false;
            }
        }

        public static string InspectRegistryAccessDiagnostics(string hive, string subKey, string? valueName)
        {
            if (!OperatingSystem.IsWindows()) return "Non-Windows host.";

            var parts = new List<string>();
            string normHive = WindowsEligibilityDeviceAdapter.NormalizeHiveName(hive);
            string cleanSub = (subKey ?? string.Empty).Trim().TrimStart('\\');

            // 1. Check UCPD (UserChoice Protection Driver) kernel filter state for protected Win11 policy paths (e.g., Dsh\AllowNewsAndInterests)
            try
            {
                using var ucpdKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SYSTEM\CurrentControlSet\Services\UCPD", false);
                if (ucpdKey != null)
                {
                    object? startObj = ucpdKey.GetValue("Start");
                    string partnerCode = ucpdKey.GetValue("NalAndWigetsPartnerCode")?.ToString() ?? string.Empty;
                    bool ucpdRunning = false;
                    try
                    {
                        using var sc = new System.ServiceProcess.ServiceController("UCPD");
                        ucpdRunning = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
                    }
                    catch { }

                    bool isDshTarget = normHive == "HKLM" &&
                                       cleanSub.Equals(@"SOFTWARE\Policies\Microsoft\Dsh", StringComparison.OrdinalIgnoreCase) &&
                                       string.Equals(valueName, "AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase);

                    if (ucpdRunning || isDshTarget)
                    {
                        parts.Add($"UCPD.sys=(Running={ucpdRunning}, Start={startObj ?? "?"}, Feature={partnerCode})");
                    }
                }
            }
            catch { }

            // 2. Inspect actual key owner & ACLs cleanly (read-only; never mutates ownership or DACLs)
            try
            {
                RegistryHive targetHive = normHive switch
                {
                    "HKLM" => RegistryHive.LocalMachine,
                    "HKCU" => RegistryHive.CurrentUser,
                    "HKCR" => RegistryHive.ClassesRoot,
                    "HKU" => RegistryHive.Users,
                    _ => RegistryHive.LocalMachine
                };
                string effectiveSub = cleanSub;
                if (targetHive == RegistryHive.CurrentUser && Current.IsRunningAsSystem())
                {
                    string? sid = Current.ResolveActiveUserSid(out _);
                    if (!string.IsNullOrWhiteSpace(sid))
                    {
                        targetHive = RegistryHive.Users;
                        effectiveSub = $@"{sid}\{cleanSub}";
                    }
                }

                using var baseKey = RegistryKey.OpenBaseKey(targetHive, RegistryView.Registry64);
                string cur = effectiveSub;
                RegistryKey? opened = null;
                while (!string.IsNullOrEmpty(cur))
                {
                    opened = baseKey.OpenSubKey(cur, false);
                    if (opened != null) break;
                    int idx = cur.LastIndexOf('\\');
                    cur = idx > 0 ? cur[..idx] : string.Empty;
                }
                if (opened != null)
                {
                    using (opened)
                    {
                        var sec = opened.GetAccessControl();
                        string owner = sec.GetOwner(typeof(System.Security.Principal.NTAccount))?.Value ?? "Unknown";
                        parts.Add($"InspectedKey={normHive}\\{cur}, Owner={owner}, View=Registry64");
                    }
                }
            }
            catch { }

            return string.Join("; ", parts);
        }

        public static bool TryParseRegistryPath(string fullPath, out string hive, out string subKey, out string valueName)
        {
            hive = string.Empty;
            subKey = string.Empty;
            valueName = string.Empty;

            if (string.IsNullOrWhiteSpace(fullPath)) return false;

            string p = fullPath.Trim();
            if (p.StartsWith("REG:", StringComparison.OrdinalIgnoreCase))
                p = p[4..];

            int firstSlash = p.IndexOf('\\');
            int lastSlash = p.LastIndexOf('\\');
            if (firstSlash <= 0 || lastSlash <= firstSlash) return false;

            hive = WindowsEligibilityDeviceAdapter.NormalizeHiveName(p[..firstSlash]);
            subKey = p[(firstSlash + 1)..lastSlash];
            valueName = p[(lastSlash + 1)..];
            return !string.IsNullOrEmpty(hive) && !string.IsNullOrEmpty(subKey);
        }
    }
}
