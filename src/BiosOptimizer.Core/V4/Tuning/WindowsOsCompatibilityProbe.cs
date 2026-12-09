#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Tuning
{
    /// <summary>
    /// Shared read-only Windows OS edition, build, domain/MDM management, SecurityCenter2 (third-party AV/firewall),
    /// and boot-timestamp probe shared across Windows Update and Windows Security coordinators.
    /// </summary>
    public static class WindowsOsCompatibilityProbe
    {
        /// <summary>Optional async-local test hook to deterministically simulate Windows 10/11 SKUs, third-party AV, or enterprise GPO/MDM devices safely across parallel tests.</summary>
        private static readonly System.Threading.AsyncLocal<Func<WindowsOsCompatibilityDto>?> _probeHook = new();
        private static readonly System.Threading.AsyncLocal<Func<string>?> _bootTimeUtcHook = new();

        public static Func<WindowsOsCompatibilityDto>? ProbeHook
        {
            get => _probeHook.Value;
            set => _probeHook.Value = value;
        }
        public static Func<string>? BootTimeUtcHook
        {
            get => _bootTimeUtcHook.Value;
            set => _bootTimeUtcHook.Value = value;
        }

        public static WindowsOsCompatibilityDto CaptureCompatibility()
        {
            if (ProbeHook != null)
                return ProbeHook();

            var osId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
            var dto = new WindowsOsCompatibilityDto
            {
                OsProductName = osId.ProductName,
                OsEdition = string.IsNullOrWhiteSpace(osId.EditionId) ? osId.Edition : osId.EditionId,
                DisplayVersion = string.IsNullOrWhiteSpace(osId.DisplayVersion)
                    ? BiosOptimizer.Core.Common.CanonicalSystemIdentity.ResolveFeatureUpdate(osId.Build, osId.DisplayVersion, !osId.IsWindows10 && !osId.IsWindows11)
                    : osId.DisplayVersion,
                BuildNumber = osId.Build > 0 ? osId.Build : Environment.OSVersion.Version.Build,
                IsWindows11 = osId.IsWindows11
            };

            dto.IsHomeEdition = dto.OsEdition.StartsWith("Core", StringComparison.OrdinalIgnoreCase) ||
                                dto.OsEdition.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                                dto.OsProductName.Contains("Home", StringComparison.OrdinalIgnoreCase);

            dto.IsDomainJoined = QueryDomainJoined();
            dto.IsMdmManaged = DetectMdmEnrollment();

            ProbeSecurityCenterProducts(dto);
            dto.DefenderPassiveMode = dto.ThirdPartyAntivirusNames.Count > 0 && IsDefenderInPassiveMode();
            dto.CompatibilitySummary = BuildSummary(dto);
            return dto;
        }

        public static string CaptureCurrentBootTimeUtc()
        {
            if (BootTimeUtcHook != null)
                return BootTimeUtcHook();

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return string.Empty;

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string? raw = obj["LastBootUpTime"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        DateTime dt = ManagementDateTimeConverter.ToDateTime(raw).ToUniversalTime();
                        return dt.ToString("O");
                    }
                }
            }
            catch { }

            try
            {
                return (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).ToString("O");
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool QueryDomainJoined()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT PartOfDomain FROM Win32_ComputerSystem");
                foreach (ManagementObject obj in searcher.Get())
                {
                    if (obj["PartOfDomain"] is bool b)
                        return b;
                }
            }
            catch { }
            return false;
        }

        private static bool DetectMdmEnrollment()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var enrollKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments", false);
                if (enrollKey != null)
                {
                    foreach (string sub in enrollKey.GetSubKeyNames())
                    {
                        using var subKey = enrollKey.OpenSubKey(sub, false);
                        if (subKey == null) continue;
                        object? state = subKey.GetValue("EnrollmentState");
                        int enrollType = subKey.GetValue("EnrollmentType") is int et ? et : 0;
                        string provider = subKey.GetValue("ProviderID")?.ToString() ?? string.Empty;
                        string upn = subKey.GetValue("UPN")?.ToString() ?? string.Empty;
                        string discovery = subKey.GetValue("DiscoveryServiceFullURL")?.ToString() ?? string.Empty;
                        // Enterprise MDM/Intune uses EnrollmentType 6 (MDM) or 13 (AzureAD/MDM) with a non-empty UPN or Discovery URL,
                        // excluding built-in consumer Windows Local/Deploy/Cloud Authority and WMI_Bridge_SCCM_Server internal entries.
                        if (state is int st && st == 1 && (enrollType == 6 || enrollType == 13) &&
                            (!string.IsNullOrWhiteSpace(upn) || !string.IsNullOrWhiteSpace(discovery)) &&
                            !string.IsNullOrWhiteSpace(provider))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static void ProbeSecurityCenterProducts(WindowsOsCompatibilityDto dto)
        {
            try
            {
                using var avSearcher = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct");
                foreach (ManagementObject obj in avSearcher.Get())
                {
                    string name = obj["displayName"]?.ToString()?.Trim() ?? string.Empty;
                    uint state = obj["productState"] != null ? Convert.ToUInt32(obj["productState"]) : 0;
                    // Bit 12..15 (0x1000) indicates active/enabled scanner in Windows Security Center productState
                    bool isEnabled = ((state >> 12) & 0xF) == 1;
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !name.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("Microsoft Defender", StringComparison.OrdinalIgnoreCase) &&
                        isEnabled)
                    {
                        if (!dto.ThirdPartyAntivirusNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                            dto.ThirdPartyAntivirusNames.Add(name);
                    }
                }
            }
            catch { }

            try
            {
                using var fwSearcher = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM FirewallProduct");
                foreach (ManagementObject obj in fwSearcher.Get())
                {
                    string name = obj["displayName"]?.ToString()?.Trim() ?? string.Empty;
                    uint state = obj["productState"] != null ? Convert.ToUInt32(obj["productState"]) : 0;
                    bool isEnabled = ((state >> 12) & 0xF) == 1;
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !name.Contains("Windows", StringComparison.OrdinalIgnoreCase) &&
                        isEnabled)
                    {
                        if (!dto.ThirdPartyFirewallNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                            dto.ThirdPartyFirewallNames.Add(name);
                    }
                }
            }
            catch { }
        }

        private static bool IsDefenderInPassiveMode()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows Defender", false);
                if (key?.GetValue("PassiveMode") is int pm && pm != 0)
                    return true;
            }
            catch { }
            return false;
        }

        private static string BuildSummary(WindowsOsCompatibilityDto dto)
        {
            var notes = new List<string>
            {
                $"{(string.IsNullOrWhiteSpace(dto.OsProductName) ? "Windows" : dto.OsProductName)} ({dto.OsEdition}, Build {dto.BuildNumber}{(string.IsNullOrWhiteSpace(dto.DisplayVersion) ? "" : $" {dto.DisplayVersion}")})"
            };

            if (dto.IsHomeEdition)
                notes.Add("Home SKU: local AU Group Policy keys may be ignored by Windows; service/task controls remain authoritative.");
            if (dto.IsDomainJoined || dto.IsMdmManaged)
                notes.Add("Organization-managed device (Domain/MDM): enterprise GPO/Intune policies take precedence and are not bypassed.");
            if (dto.ThirdPartyAntivirusNames.Count > 0)
                notes.Add($"Third-party AV active: {string.Join(", ", dto.ThirdPartyAntivirusNames)}.");
            if (dto.ThirdPartyFirewallNames.Count > 0)
                notes.Add($"Third-party firewall active: {string.Join(", ", dto.ThirdPartyFirewallNames)}.");

            return string.Join(" | ", notes);
        }
    }
}
