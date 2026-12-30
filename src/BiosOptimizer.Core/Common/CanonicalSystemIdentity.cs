#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Common
{
    public sealed class CanonicalWindowsIdentity
    {
        public string OsFamily { get; init; } = string.Empty;
        public string Edition { get; init; } = string.Empty;
        public string EditionId { get; init; } = string.Empty;
        public string ProductName { get; init; } = string.Empty;
        public string DisplayVersion { get; init; } = string.Empty;
        public string EditionAndVersion { get; init; } = string.Empty;
        public string BuildNumber { get; init; } = string.Empty;
        public int Build { get; init; }
        public int Ubr { get; init; }
        public string FullBuild { get; init; } = string.Empty;
        public string Architecture { get; init; } = string.Empty;
        public string ShortArchitecture { get; init; } = string.Empty;
        public string Language { get; init; } = string.Empty;
        public string OsLanguageId { get; init; } = string.Empty;
        public bool IsWindows11 { get; init; }
        public bool IsWindows10 { get; init; }
        public string WmiCaption { get; init; } = string.Empty;
        public string RegistryProductName { get; init; } = string.Empty;
        public bool DiscrepancyDetected { get; init; }
        public string? DiscrepancyNote { get; init; }
        public string SourcesUsed { get; init; } = string.Empty;
        public string Confidence { get; init; } = "High";
        public string FullDisplayString
        {
            get
            {
                string verPart = !string.IsNullOrWhiteSpace(DisplayVersion) ? $"{DisplayVersion}, " : string.Empty;
                string buildPart = !string.IsNullOrWhiteSpace(FullBuild) ? $"Build {FullBuild}" : $"Build {BuildNumber}";
                return $"{ProductName} ({verPart}{buildPart}) {Architecture}".Trim();
            }
        }
    }

    public sealed class CanonicalCpuTopology
    {
        public string Name { get; init; } = string.Empty;
        public int PhysicalCores { get; init; }
        public int LogicalProcessors { get; init; }
        public int PerformanceCores { get; init; }
        public int EfficientCores { get; init; }
        public bool IsHybridCpu { get; init; }
        /// <summary>Distinct processor efficiency classes reported by Windows (1 = uniform cores).</summary>
        public int EfficiencyClassCount { get; init; } = 1;
        public long PerformanceCoreAffinityMask { get; init; }
        public long EfficientCoreAffinityMask { get; init; }
        public List<long> L3CacheSizesBytes { get; init; } = new();
        public int L3CacheInstanceCount { get; init; }
        public bool IsTopologyExact { get; init; }
        public string TopologySource { get; init; } = string.Empty;

        public string TopologySummary => IsHybridCpu && PerformanceCores > 0 && EfficientCores > 0
            ? $"{PhysicalCores} cores ({PerformanceCores}P+{EfficientCores}E) / {LogicalProcessors} threads"
            : $"{PhysicalCores} cores / {LogicalProcessors} threads";
    }

    public enum WindowsSupportTier
    {
        Supported,
        SupportedWithEosWarning,
        Unsupported
    }

    public enum CompatibilityEvaluationStatus
    {
        Applicable,
        NotApplicable,
        Unsupported,
        Blocked,
        NotValidated
    }

    public sealed class TargetCompatibilitySpec
    {
        public string TargetId { get; init; } = string.Empty;
        public string SupportedOsRule { get; init; } = string.Empty;
        public int MinBuild { get; init; }
        public int MaxValidatedBuild { get; init; }
        public string RequiredEdition { get; init; } = string.Empty;
        public string RequiredArchitecture { get; init; } = "x64";
        public bool HasRequiredHardwareCapability { get; init; } = true;
        public string HardwareCapabilityName { get; init; } = string.Empty;
        public bool HasRequiredWindowsFeature { get; init; } = true;
        public string WindowsFeatureName { get; init; } = string.Empty;
        public bool RequiresAdmin { get; init; }
        public bool IsElevated { get; init; } = true;
        public string? PolicyRestrictionReason { get; init; }
        public bool RollbackSupported { get; init; } = true;
    }

    public sealed class TargetCompatibilityResult
    {
        public CompatibilityEvaluationStatus Status { get; init; } = CompatibilityEvaluationStatus.Applicable;
        public bool IsAllowed => Status == CompatibilityEvaluationStatus.Applicable;
        public string Reason { get; init; } = string.Empty;
        public bool RollbackAvailable { get; init; }
        public int EffectiveBuild { get; init; }
        public string FeatureUpdate { get; init; } = string.Empty;
        public WindowsSupportTier SupportTier { get; init; }
    }

    public sealed class WindowsCompatibilityReport
    {
        public WindowsSupportTier Tier { get; init; } = WindowsSupportTier.Supported;
        public bool IsSupported => Tier != WindowsSupportTier.Unsupported;
        public bool IsRuntimeCompatible => SupportsDotNet8AndWebView2 && !IsServer && IsSupportedArchitecture;
        public bool IsMicrosoftServiced { get; init; }
        public string MicrosoftServicingStatus { get; init; } = string.Empty;
        public string ServicingEndDate { get; init; } = string.Empty;
        public bool IsEsuEnrolled { get; init; }
        public bool SupportsDotNet8AndWebView2 { get; init; }
        public bool IsWindows11 { get; init; }
        public bool IsWindows10 { get; init; }
        public bool IsServer { get; init; }
        public bool IsLtscEdition { get; init; }
        public bool IsHomeEdition { get; init; }
        public bool IsEducationOrEnterprise { get; init; }
        public bool IsFutureBuild { get; init; }
        public bool IsSupportedArchitecture { get; init; }
        public int Build { get; init; }
        public string FeatureUpdate { get; init; } = string.Empty;
        public string Edition { get; init; } = string.Empty;
        public string Architecture { get; init; } = string.Empty;
        public string VerdictReason { get; init; } = string.Empty;
        public bool SupportsCpuSets { get; init; }
        public bool SupportsGameMode { get; init; }
        public bool SupportsPowerThrottling { get; init; }
        public bool SupportsGpuPreference { get; init; }
        public bool SupportsUltimatePerformance { get; init; }
        public bool SupportsDwmDarkMode { get; init; }
        public bool SupportsVariableRefreshRate { get; init; }
        public bool SupportsHags { get; init; }
        public bool SupportsEfficiencyMode { get; init; }
        public bool SupportsDwmCornerPreference { get; init; }
        public bool SupportsGlobalTimerRequests { get; init; }
        public bool SupportsWindowedOptimizations { get; init; }
        public bool SupportsBypassIo { get; init; }
        public bool SupportsCopilotPolicy { get; init; }
        public bool SupportsRecallAndSudoPolicy { get; init; }
    }

    /// <summary>
    /// Authoritative single backend provider for Windows OS identity and CPU topology.
    /// Eliminates Registry ProductName ("Windows 10" on Win11 builds >= 22000) and
    /// naive LogicalCores / 2 physical core guesses across all engines and UI pages.
    /// </summary>
    public static class CanonicalSystemIdentity
    {
        private const int RelationProcessorCore = 0;
        private const int RelationCache = 2;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformationEx(
            int relationshipType,
            IntPtr buffer,
            ref int returnedLength);

        private static readonly object _cacheLock = new();
        private static CanonicalWindowsIdentity? _cachedWindows;
        private static DateTime _cachedWindowsAtUtc;
        private static CanonicalCpuTopology? _cachedCpu;
        private static DateTime _cachedCpuAtUtc;
        private static (bool? IsLaptop, bool? HasInternalBattery, string ChassisLabel, string Source)? _cachedChassis;
        private static DateTime _cachedChassisAtUtc;
        private static bool? _cachedModernStandby;
        private static DateTime _cachedModernStandbyAtUtc;

        public static CanonicalWindowsIdentity GetWindowsIdentity(bool forceRefresh = false)
        {
            lock (_cacheLock)
            {
                if (!forceRefresh && _cachedWindows != null && (DateTime.UtcNow - _cachedWindowsAtUtc).TotalMinutes < 10)
                    return _cachedWindows;
            }

            string regProd = string.Empty;
            string regEditionId = string.Empty;
            string regCompEditionId = string.Empty;
            string regDisplayVersion = string.Empty;
            string regReleaseId = string.Empty;
            string regBuild = string.Empty;
            int regUbr = 0;
            string installationType = string.Empty;

            try
            {
                using var winKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                if (winKey != null)
                {
                    regProd = winKey.GetValue("ProductName")?.ToString()?.Trim() ?? string.Empty;
                    regEditionId = winKey.GetValue("EditionID")?.ToString()?.Trim() ?? string.Empty;
                    regCompEditionId = winKey.GetValue("CompositionEditionID")?.ToString()?.Trim() ?? string.Empty;
                    regDisplayVersion = winKey.GetValue("DisplayVersion")?.ToString()?.Trim() ?? string.Empty;
                    regReleaseId = winKey.GetValue("ReleaseId")?.ToString()?.Trim() ?? string.Empty;
                    regBuild = winKey.GetValue("CurrentBuildNumber")?.ToString()?.Trim()
                               ?? winKey.GetValue("CurrentBuild")?.ToString()?.Trim()
                               ?? string.Empty;
                    installationType = winKey.GetValue("InstallationType")?.ToString()?.Trim() ?? string.Empty;
                    object? ubrObj = winKey.GetValue("UBR");
                    if (ubrObj is int uInt) regUbr = uInt;
                    else if (int.TryParse(ubrObj?.ToString(), out int parsedUbr)) regUbr = parsedUbr;
                }
            }
            catch { }

            string wmiCaption = string.Empty;
            string wmiBuild = string.Empty;
            string wmiArch = string.Empty;
            int wmiProductType = 1; // 1 = Workstation/Client
            string osLang = string.Empty;
            string osLangId = string.Empty;

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Caption, Version, BuildNumber, OSArchitecture, ProductType, OSLanguage, MUILanguages FROM Win32_OperatingSystem");
                foreach (ManagementObject obj in searcher.Get())
                {
                    wmiCaption = obj["Caption"]?.ToString()?.Trim() ?? string.Empty;
                    wmiBuild = obj["BuildNumber"]?.ToString()?.Trim() ?? string.Empty;
                    wmiArch = obj["OSArchitecture"]?.ToString()?.Trim() ?? string.Empty;
                    if (int.TryParse(obj["ProductType"]?.ToString(), out int pt)) wmiProductType = pt;
                    if (obj["OSLanguage"] != null) osLangId = obj["OSLanguage"]?.ToString()?.Trim() ?? string.Empty;
                    if (obj["MUILanguages"] is string[] muis && muis.Length > 0 && !string.IsNullOrWhiteSpace(muis[0]))
                    {
                        osLang = muis[0].Trim();
                    }
                    else if (int.TryParse(osLangId, out int lcid) && lcid > 0)
                    {
                        try { osLang = CultureInfo.GetCultureInfo(lcid).Name; } catch { }
                    }
                    break;
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(osLang))
            {
                try { osLang = CultureInfo.InstalledUICulture.Name; } catch { }
            }

            var resolved = ResolveWindowsIdentity(
                regProd,
                regEditionId,
                regCompEditionId,
                string.IsNullOrWhiteSpace(regDisplayVersion) ? regReleaseId : regDisplayVersion,
                !string.IsNullOrWhiteSpace(regBuild) ? regBuild : wmiBuild,
                regUbr,
                installationType,
                wmiCaption,
                wmiBuild,
                wmiArch,
                wmiProductType,
                osLang,
                osLangId);

            lock (_cacheLock)
            {
                _cachedWindows = resolved;
                _cachedWindowsAtUtc = DateTime.UtcNow;
            }

            return resolved;
        }

        /// <summary>
        /// Pure deterministic OS identity resolver (testable without live WMI/Registry dependencies).
        /// Build &gt;= 22000 on Client installations always resolves to Windows 11 even when Registry ProductName says Windows 10.
        /// </summary>
        public static CanonicalWindowsIdentity ResolveWindowsIdentity(
            string? registryProductName,
            string? registryEditionId,
            string? compositionEditionId,
            string? displayVersion,
            string? buildNumber,
            int ubr,
            string? installationType,
            string? wmiCaption,
            string? wmiBuildNumber,
            string? wmiArchitecture,
            int wmiProductType = 1,
            string? language = null,
            string? osLanguageId = null)
        {
            string buildStr = !string.IsNullOrWhiteSpace(buildNumber)
                ? buildNumber.Trim()
                : (!string.IsNullOrWhiteSpace(wmiBuildNumber) ? wmiBuildNumber.Trim() : Environment.OSVersion.Version.Build.ToString());
            int buildInt = int.TryParse(buildStr, out int parsedBuild) && parsedBuild > 0
                ? parsedBuild
                : Environment.OSVersion.Version.Build;

            bool isServer = (wmiProductType > 1) ||
                            string.Equals(installationType, "Server", StringComparison.OrdinalIgnoreCase) ||
                            (wmiCaption?.Contains("Server", StringComparison.OrdinalIgnoreCase) ?? false);

            bool isWin11 = !isServer && buildInt >= 22000;
            bool isWin10 = !isServer && buildInt > 0 && buildInt < 22000;

            string osFamily = isServer
                ? ExtractServerFamily(wmiCaption, registryProductName)
                : (isWin11 ? "Windows 11" : (isWin10 ? "Windows 10" : "Windows"));

            string editionId = (registryEditionId ?? string.Empty).Trim();
            string edition = ResolveEditionLabel(editionId, compositionEditionId, wmiCaption, registryProductName);

            string productName = string.IsNullOrWhiteSpace(edition)
                ? osFamily
                : $"{osFamily} {edition}";

            string dispVer = (displayVersion ?? string.Empty).Trim();
            string editionAndVersion = string.IsNullOrWhiteSpace(dispVer)
                ? productName
                : $"{productName} {dispVer}";

            string fullBuild = ubr > 0 ? $"{buildStr}.{ubr}" : buildStr;
            string shortArch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
            string archText = !string.IsNullOrWhiteSpace(wmiArchitecture)
                ? $"{wmiArchitecture} ({shortArch})"
                : (Environment.Is64BitOperatingSystem ? "64-bit (x64)" : "32-bit (x86)");

            bool discrepancy = !isServer && isWin11 &&
                               (registryProductName?.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) ?? false);
            string? discrepancyNote = discrepancy
                ? $"Build {buildStr} (>= 22000) and Win32_OperatingSystem ('{wmiCaption}') confirm {osFamily}; legacy Registry ProductName ('{registryProductName}') was normalized."
                : null;

            string sources = !string.IsNullOrWhiteSpace(wmiCaption) && !string.IsNullOrWhiteSpace(registryProductName)
                ? "Win32_OperatingSystem + HKLM\\CurrentVersion"
                : (!string.IsNullOrWhiteSpace(wmiCaption) ? "Win32_OperatingSystem" : "HKLM\\CurrentVersion");

            return new CanonicalWindowsIdentity
            {
                OsFamily = osFamily,
                Edition = edition,
                EditionId = editionId,
                ProductName = productName,
                DisplayVersion = dispVer,
                EditionAndVersion = editionAndVersion,
                BuildNumber = buildStr,
                Build = buildInt,
                Ubr = ubr,
                FullBuild = fullBuild,
                Architecture = archText,
                ShortArchitecture = shortArch,
                Language = (language ?? string.Empty).Trim(),
                OsLanguageId = (osLanguageId ?? string.Empty).Trim(),
                IsWindows11 = isWin11,
                IsWindows10 = isWin10,
                WmiCaption = (wmiCaption ?? string.Empty).Trim(),
                RegistryProductName = (registryProductName ?? string.Empty).Trim(),
                DiscrepancyDetected = discrepancy,
                DiscrepancyNote = discrepancyNote,
                SourcesUsed = sources,
                Confidence = !string.IsNullOrWhiteSpace(wmiCaption) ? "High" : "Medium"
            };
        }

        private static string ExtractServerFamily(string? wmiCaption, string? regProduct)
        {
            string raw = !string.IsNullOrWhiteSpace(wmiCaption) ? wmiCaption : (regProduct ?? "Windows Server");
            return raw.Replace("Microsoft ", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        private static string ResolveEditionLabel(
            string editionId,
            string? compositionEditionId,
            string? wmiCaption,
            string? regProduct)
        {
            string mapped = editionId.ToLowerInvariant() switch
            {
                "core" => "Home",
                "coresinglelanguage" => "Home Single Language",
                "corecountryspecific" => "Home China",
                "coren" => "Home N",
                "professional" => "Pro",
                "professionaln" => "Pro N",
                "professionaleducation" => "Pro Education",
                "professionalworkstation" => "Pro for Workstations",
                "enterprise" => "Enterprise",
                "enterprises" => "Enterprise LTSC",
                "iotenterprise" => "IoT Enterprise",
                "iotenterprises" => "IoT Enterprise LTSC",
                "education" => "Education",
                _ => string.Empty
            };

            if (!string.IsNullOrWhiteSpace(mapped))
                return mapped;

            // Preserve full multi-word editions such as "Home Single Language" from WMI Caption or Registry ProductName.
            foreach (string? candidate in new[] { wmiCaption, regProduct })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string cleaned = candidate
                    .Replace("Microsoft ", string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Replace("Windows 11", string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Replace("Windows 10", string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Trim();
                if (!string.IsNullOrWhiteSpace(cleaned))
                    return cleaned;
            }

            if (!string.IsNullOrWhiteSpace(editionId)) return editionId;
            return !string.IsNullOrWhiteSpace(compositionEditionId) ? compositionEditionId.Trim() : string.Empty;
        }

        public static CanonicalCpuTopology GetCpuTopology(bool forceRefresh = false)
        {
            lock (_cacheLock)
            {
                if (!forceRefresh && _cachedCpu != null && (DateTime.UtcNow - _cachedCpuAtUtc).TotalMinutes < 10)
                    return _cachedCpu;
            }

            string cpuName = string.Empty;
            try
            {
                using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                cpuName = cpuKey?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? string.Empty;
            }
            catch { }

            int logical = Math.Max(1, Environment.ProcessorCount);
            int physical = 0;
            int pCores = 0;
            int eCores = 0;
            bool isHybrid = false;
            var efficiencyClasses = new System.Collections.Generic.HashSet<byte>();
            long pMask = 0;
            long eMask = 0;
            bool isExact = false;
            string source = string.Empty;

            try
            {
                int len = 0;
                GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
                if (len > 0)
                {
                    IntPtr ptr = Marshal.AllocHGlobal(len);
                    try
                    {
                        if (GetLogicalProcessorInformationEx(RelationProcessorCore, ptr, ref len))
                        {
                            int totalCores = 0;
                            int pCount = 0;
                            int eCount = 0;
                            long tmpPMask = 0;
                            long tmpEMask = 0;
                            int offset = 0;

                            while (offset + 10 <= len)
                            {
                                int relationship = Marshal.ReadInt32(ptr, offset);
                                int size = Marshal.ReadInt32(ptr, offset + 4);
                                if (size <= 0) break;
                                if (relationship == RelationProcessorCore)
                                {
                                    totalCores++;
                                    byte effClass = Marshal.ReadByte(ptr, offset + 9);
                                    efficiencyClasses.Add(effClass);
                                    long mask = (offset + 40 <= len) ? Marshal.ReadInt64(ptr, offset + 32) : 0;
                                    if (effClass > 0)
                                    {
                                        pCount++;
                                        tmpPMask |= mask;
                                    }
                                    else
                                    {
                                        eCount++;
                                        tmpEMask |= mask;
                                    }
                                }
                                offset += size;
                            }

                            if (totalCores > 0)
                            {
                                physical = totalCores;
                                isExact = true;
                                source = "Win32 GetLogicalProcessorInformationEx";
                                if (pCount > 0 && eCount > 0)
                                {
                                    isHybrid = true;
                                    pCores = pCount;
                                    eCores = eCount;
                                    pMask = tmpPMask;
                                    eMask = tmpEMask;
                                }
                                else
                                {
                                    // Non-hybrid CPU (uniform cores): EfficiencyClass is 0 for all cores
                                    isHybrid = false;
                                    pCores = totalCores;
                                    eCores = 0;
                                    pMask = (tmpPMask | tmpEMask) != 0
                                        ? (tmpPMask | tmpEMask)
                                        : ((1L << Math.Min(62, logical)) - 1);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                }
            }
            catch { }

            if (physical <= 0 || string.IsNullOrWhiteSpace(cpuName))
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
                    int wmiCores = 0;
                    int wmiLogical = 0;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        if (string.IsNullOrWhiteSpace(cpuName))
                            cpuName = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                        if (int.TryParse(obj["NumberOfCores"]?.ToString(), out int c)) wmiCores += c;
                        if (int.TryParse(obj["NumberOfLogicalProcessors"]?.ToString(), out int l)) wmiLogical += l;
                    }
                    if (wmiLogical > 0) logical = wmiLogical;
                    if (physical <= 0 && wmiCores > 0)
                    {
                        physical = wmiCores;
                        pCores = wmiCores;
                        isExact = true;
                        source = "WMI Win32_Processor";
                    }
                }
                catch { }
            }

            if (physical <= 0)
            {
                physical = Math.Max(1, logical / 2);
                pCores = physical;
                source = "Fallback (Logical / 2)";
            }

            var l3Sizes = new List<long>();
            try
            {
                int cacheLen = 0;
                GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref cacheLen);
                if (cacheLen > 0)
                {
                    IntPtr cPtr = Marshal.AllocHGlobal(cacheLen);
                    try
                    {
                        if (GetLogicalProcessorInformationEx(RelationCache, cPtr, ref cacheLen))
                        {
                            int offset = 0;
                            while (offset + 16 <= cacheLen)
                            {
                                int rel = Marshal.ReadInt32(cPtr, offset);
                                int sz = Marshal.ReadInt32(cPtr, offset + 4);
                                if (sz <= 0) break;
                                if (rel == RelationCache)
                                {
                                    byte level = Marshal.ReadByte(cPtr, offset + 8);
                                    int cacheSize = Marshal.ReadInt32(cPtr, offset + 12);
                                    if (level == 3 && cacheSize > 0)
                                        l3Sizes.Add(cacheSize);
                                }
                                offset += sz;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(cPtr);
                    }
                }
            }
            catch { }

            var topo = new CanonicalCpuTopology
            {
                Name = string.IsNullOrWhiteSpace(cpuName) ? "Processor" : cpuName,
                PhysicalCores = physical,
                LogicalProcessors = logical,
                PerformanceCores = pCores,
                EfficientCores = eCores,
                IsHybridCpu = isHybrid,
                EfficiencyClassCount = Math.Max(1, efficiencyClasses.Count),
                PerformanceCoreAffinityMask = pMask,
                EfficientCoreAffinityMask = eMask,
                L3CacheSizesBytes = l3Sizes,
                L3CacheInstanceCount = l3Sizes.Count,
                IsTopologyExact = isExact,
                TopologySource = source
            };

            lock (_cacheLock)
            {
                _cachedCpu = topo;
                _cachedCpuAtUtc = DateTime.UtcNow;
            }

            return topo;
        }

        public static string ResolveFeatureUpdate(int build, string? displayVersion = null, bool isServer = false)
        {
            if (build <= 0) return string.Empty;
            if (!string.IsNullOrWhiteSpace(displayVersion)) return displayVersion.Trim();
            if (isServer) return build.ToString(CultureInfo.InvariantCulture);

            return build switch
            {
                10240 => "1507",
                10586 => "1511",
                14393 => "1607",
                15063 => "1703",
                16299 => "1709",
                17134 => "1803",
                17763 => "1809",
                18362 => "1903",
                18363 => "1909",
                19041 => "2004",
                19042 => "20H2",
                19043 => "21H1",
                19044 => "21H2",
                19045 => "22H2",
                22000 => "21H2",
                22621 => "22H2",
                22631 => "23H2",
                >= 26100 and < 26200 => "24H2",
                >= 26200 and < 26400 => "25H2",
                _ => $"Build {build}"
            };
        }

        public static WindowsCompatibilityReport EvaluateWindowsCompatibility(CanonicalWindowsIdentity? identity = null)
        {
            var id = identity ?? GetWindowsIdentity();
            return EvaluateWindowsCompatibility(id.ProductName, string.IsNullOrWhiteSpace(id.EditionId) ? id.Edition : id.EditionId, id.Build, id.Architecture, id.DisplayVersion);
        }

        public static WindowsCompatibilityReport EvaluateWindowsCompatibility(
            string? productName,
            string? edition,
            int build,
            string? architecture,
            string? displayVersion = null,
            bool isEsuEnrolled = false,
            DateTime? asOfUtc = null)
        {
            string prod = (productName ?? string.Empty).Trim();
            string ed = (edition ?? string.Empty).Trim();
            string arch = (architecture ?? string.Empty).Trim();
            DateTime evalDate = (asOfUtc ?? DateTime.UtcNow).Date;

            bool isServer = prod.Contains("Server", StringComparison.OrdinalIgnoreCase)
                         || ed.Contains("Server", StringComparison.OrdinalIgnoreCase);

            // Fail closed on missing/unknown architecture instead of assuming x64
            bool isX64 = !string.IsNullOrWhiteSpace(arch) &&
                         (arch.Contains("x64", StringComparison.OrdinalIgnoreCase) ||
                          arch.Contains("AMD64", StringComparison.OrdinalIgnoreCase) ||
                          arch.Contains("64-bit", StringComparison.OrdinalIgnoreCase));

            bool isArm64 = arch.Contains("ARM64", StringComparison.OrdinalIgnoreCase);
            bool isWin11 = !isServer && build >= 22000;
            bool isWin10 = !isServer && build >= 10240 && build < 22000;
            bool isIot = prod.Contains("IoT", StringComparison.OrdinalIgnoreCase)
                      || ed.Contains("IoT", StringComparison.OrdinalIgnoreCase);
            bool isLtsc = prod.Contains("LTSC", StringComparison.OrdinalIgnoreCase)
                       || prod.Contains("LTSB", StringComparison.OrdinalIgnoreCase)
                       || ed.Equals("EnterpriseS", StringComparison.OrdinalIgnoreCase)
                       || ed.Equals("IoTEnterpriseS", StringComparison.OrdinalIgnoreCase)
                       || ed.Contains("LTSC", StringComparison.OrdinalIgnoreCase);
            bool isHome = ed.StartsWith("Core", StringComparison.OrdinalIgnoreCase)
                       || ed.Equals("Home", StringComparison.OrdinalIgnoreCase)
                       || (!isLtsc && prod.Contains("Home", StringComparison.OrdinalIgnoreCase));
            bool isEntEdu = ed.Contains("Enterprise", StringComparison.OrdinalIgnoreCase)
                         || ed.Contains("Education", StringComparison.OrdinalIgnoreCase)
                         || prod.Contains("Enterprise", StringComparison.OrdinalIgnoreCase)
                         || prod.Contains("Education", StringComparison.OrdinalIgnoreCase);
            bool isFuture = !isServer && build > 26300;
            bool supportsRuntime = !isServer && isX64 && !isArm64 && build >= 14393;

            var (servicingActive, servicingStatus, endDate) = EvaluateMicrosoftServicingLifecycle(
                build, isServer, isLtsc, isIot, isEntEdu, isWin11, isEsuEnrolled, evalDate);

            WindowsSupportTier tier;
            string reason;
            string verLabel = ResolveFeatureUpdate(build, displayVersion, isServer);

            if (isServer)
            {
                tier = WindowsSupportTier.Unsupported;
                reason = $"Windows Server ({prod}) is outside supported client OS compatibility.";
            }
            else if (isArm64 || !isX64)
            {
                tier = WindowsSupportTier.Unsupported;
                reason = $"Architecture '{(string.IsNullOrWhiteSpace(arch) ? "Unknown" : arch)}' is unsupported; 64-bit (x64) Windows 10/11 is required.";
            }
            else if (build == 0)
            {
                tier = WindowsSupportTier.Unsupported;
                reason = "Windows build number could not be resolved.";
            }
            else if (build < 14393)
            {
                tier = WindowsSupportTier.Unsupported;
                reason = $"Windows build {build} ({verLabel}) is below .NET 8 and WebView2 technical minimum (requires Windows 10 1607 Build 14393+ x64) and ended Microsoft servicing ({endDate}).";
            }
            else if (!servicingActive)
            {
                tier = WindowsSupportTier.SupportedWithEosWarning;
                reason = $"Technically runtime-compatible (x64 Build {build}, {verLabel}), but Microsoft servicing ended on {endDate} ({servicingStatus}). Features remain enabled within OS capability boundaries.";
            }
            else
            {
                tier = WindowsSupportTier.Supported;
                reason = isWin11
                    ? $"Supported Windows 11 x64 ({verLabel}, {(string.IsNullOrWhiteSpace(ed) ? "Client" : ed)}, build {build}; {servicingStatus} until {endDate}){(isFuture ? " [capability-adapted future build]" : "")}."
                    : $"Supported Windows 10 x64 ({verLabel}, {(string.IsNullOrWhiteSpace(ed) ? "Client" : ed)}, build {build}; {servicingStatus} until {endDate}).";
            }

            return new WindowsCompatibilityReport
            {
                Tier = tier,
                IsMicrosoftServiced = servicingActive && tier != WindowsSupportTier.Unsupported,
                MicrosoftServicingStatus = tier == WindowsSupportTier.Unsupported ? "Unsupported Platform" : servicingStatus,
                ServicingEndDate = endDate,
                IsEsuEnrolled = isEsuEnrolled,
                SupportsDotNet8AndWebView2 = supportsRuntime,
                IsWindows11 = isWin11,
                IsWindows10 = isWin10,
                IsServer = isServer,
                IsLtscEdition = isLtsc,
                IsHomeEdition = isHome,
                IsEducationOrEnterprise = isEntEdu,
                IsFutureBuild = isFuture,
                IsSupportedArchitecture = isX64 && !isArm64,
                Build = build,
                FeatureUpdate = verLabel,
                Edition = ed,
                Architecture = arch,
                VerdictReason = reason,
                SupportsCpuSets = build >= 14393,
                SupportsGameMode = build >= 15063,
                SupportsPowerThrottling = build >= 16299,
                SupportsGpuPreference = build >= 17134,
                SupportsUltimatePerformance = build >= 17134,
                SupportsDwmDarkMode = build >= 17763,
                SupportsVariableRefreshRate = build >= 18362,
                SupportsHags = build >= 19041,
                SupportsEfficiencyMode = build >= 22000,
                SupportsDwmCornerPreference = build >= 22000,
                SupportsGlobalTimerRequests = build >= 22000,
                SupportsWindowedOptimizations = build >= 22621,
                SupportsBypassIo = build >= 22621,
                SupportsCopilotPolicy = build >= 22621,
                SupportsRecallAndSudoPolicy = build >= 26100
            };
        }

        private static (bool IsServiced, string Status, string EndDate) EvaluateMicrosoftServicingLifecycle(
            int build,
            bool isServer,
            bool isLtsc,
            bool isIot,
            bool isEntEdu,
            bool isWin11,
            bool isEsuEnrolled,
            DateTime evalDate)
        {
            if (isServer || build <= 0)
                return (false, "Unsupported Server/Unknown", "");

            DateTime eosDate;
            string channelLabel;

            if (!isWin11)
            {
                switch (build)
                {
                    case 10240: eosDate = new DateTime(2017, 5, 9); channelLabel = isLtsc ? "LTSB 2015 (2025-10-14)" : "Win10 1507"; if (isLtsc) eosDate = new DateTime(2025, 10, 14); break;
                    case 10586: eosDate = new DateTime(2017, 10, 10); channelLabel = "Win10 1511"; break;
                    case 14393: eosDate = isLtsc ? new DateTime(2026, 10, 13) : (isEntEdu ? new DateTime(2019, 4, 9) : new DateTime(2018, 4, 10)); channelLabel = isLtsc ? "LTSC 2016" : "Win10 1607"; break;
                    case 15063: eosDate = isEntEdu ? new DateTime(2019, 10, 8) : new DateTime(2018, 10, 9); channelLabel = "Win10 1703"; break;
                    case 16299: eosDate = isEntEdu ? new DateTime(2020, 10, 13) : new DateTime(2019, 4, 9); channelLabel = "Win10 1709"; break;
                    case 17134: eosDate = isEntEdu ? new DateTime(2021, 5, 11) : new DateTime(2019, 11, 12); channelLabel = "Win10 1803"; break;
                    case 17763: eosDate = isLtsc ? new DateTime(2029, 1, 9) : (isEntEdu ? new DateTime(2021, 5, 11) : new DateTime(2020, 11, 10)); channelLabel = isLtsc ? "LTSC 2019 Extended" : "Win10 1809"; break;
                    case 18362: eosDate = new DateTime(2020, 12, 8); channelLabel = "Win10 1903"; break;
                    case 18363: eosDate = isEntEdu ? new DateTime(2022, 5, 10) : new DateTime(2021, 5, 11); channelLabel = "Win10 1909"; break;
                    case 19041: eosDate = new DateTime(2021, 12, 14); channelLabel = "Win10 2004"; break;
                    case 19042: eosDate = isEntEdu ? new DateTime(2023, 5, 9) : new DateTime(2022, 5, 10); channelLabel = "Win10 20H2"; break;
                    case 19043: eosDate = new DateTime(2022, 12, 13); channelLabel = "Win10 21H1"; break;
                    case 19044:
                        if (isLtsc)
                        {
                            eosDate = isIot ? new DateTime(2032, 1, 13) : new DateTime(2027, 1, 12);
                            channelLabel = isIot ? "IoT Enterprise LTSC 2021" : "Enterprise LTSC 2021";
                        }
                        else
                        {
                            eosDate = isEntEdu ? new DateTime(2024, 6, 11) : new DateTime(2023, 6, 13);
                            channelLabel = "Win10 21H2";
                        }
                        break;
                    case 19045:
                        if (isEsuEnrolled)
                        {
                            eosDate = isEntEdu ? new DateTime(2028, 10, 10) : new DateTime(2026, 10, 13);
                            channelLabel = isEntEdu ? "Win10 22H2 Commercial/Edu ESU" : "Win10 22H2 Consumer ESU";
                        }
                        else
                        {
                            eosDate = new DateTime(2025, 10, 14);
                            channelLabel = "Win10 22H2";
                        }
                        break;
                    default:
                        eosDate = new DateTime(2025, 10, 14);
                        channelLabel = $"Win10 Build {build}";
                        break;
                }
            }
            else
            {
                if (build < 22621) // 21H2
                {
                    eosDate = isEntEdu ? new DateTime(2024, 10, 8) : new DateTime(2023, 10, 10);
                    channelLabel = "Win11 21H2";
                }
                else if (build < 22631) // 22H2
                {
                    eosDate = isEntEdu ? new DateTime(2025, 10, 14) : new DateTime(2024, 10, 8);
                    channelLabel = "Win11 22H2";
                }
                else if (build < 26100) // 23H2
                {
                    eosDate = isEntEdu ? new DateTime(2026, 11, 10) : new DateTime(2025, 11, 11);
                    channelLabel = "Win11 23H2";
                }
                else if (build < 26200) // 24H2
                {
                    if (isLtsc)
                    {
                        eosDate = isIot ? new DateTime(2034, 10, 10) : new DateTime(2029, 10, 9);
                        channelLabel = isIot ? "Win11 IoT LTSC 2024" : "Win11 LTSC 2024";
                    }
                    else if (isEntEdu)
                    {
                        eosDate = new DateTime(2027, 10, 12);
                        channelLabel = "Win11 24H2 Ent/Edu";
                    }
                    else
                    {
                        eosDate = new DateTime(2026, 10, 13);
                        channelLabel = "Win11 24H2 Home/Pro";
                    }
                }
                else if (build < 26300) // 25H2
                {
                    eosDate = isEntEdu ? new DateTime(2028, 10, 10) : new DateTime(2027, 10, 12);
                    channelLabel = "Win11 25H2";
                }
                else // 26H2 / Future builds
                {
                    return (true, build > 26300 ? "Active / Future Preview Build" : "Active Servicing (26H2+)", "Ongoing");
                }
            }

            bool active = evalDate <= eosDate;
            string status = active
                ? (isEsuEnrolled ? $"Active (ESU: {channelLabel})" : isLtsc ? $"Active ({channelLabel})" : $"Active ({channelLabel})")
                : $"End of Servicing ({channelLabel})";

            return (active, status, eosDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        public static TargetCompatibilityResult EvaluateTargetCompatibility(
            TargetCompatibilitySpec spec,
            CanonicalWindowsIdentity? identity = null)
        {
            var id = identity ?? GetWindowsIdentity();
            var compat = EvaluateWindowsCompatibility(id);
            return EvaluateTargetCompatibility(spec, compat);
        }

        public static TargetCompatibilityResult EvaluateTargetCompatibility(
            TargetCompatibilitySpec spec,
            WindowsCompatibilityReport compat)
        {
            if (!string.IsNullOrWhiteSpace(spec.PolicyRestrictionReason))
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.Blocked,
                    Reason = spec.PolicyRestrictionReason,
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (spec.RequiresAdmin && !spec.IsElevated)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.Blocked,
                    Reason = "Administrator elevation or SYSTEM service privilege is required.",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!compat.SupportsDotNet8AndWebView2 || compat.IsServer ||
                (!string.IsNullOrWhiteSpace(spec.RequiredArchitecture) &&
                 spec.RequiredArchitecture.Equals("x64", StringComparison.OrdinalIgnoreCase) &&
                 !compat.IsSupportedArchitecture))
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.Unsupported,
                    Reason = compat.VerdictReason,
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!compat.IsSupported)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.Unsupported,
                    Reason = compat.VerdictReason,
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (spec.MinBuild > 0 && compat.Build < spec.MinBuild)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.NotApplicable,
                    Reason = $"Requires Windows build {spec.MinBuild}+ (detected build {compat.Build}).",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!string.IsNullOrWhiteSpace(spec.SupportedOsRule) &&
                !IsWindowsRuleSupported(spec.SupportedOsRule, compat.Build, compat.Architecture, null, compat.Edition))
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.NotApplicable,
                    Reason = $"OS rule '{spec.SupportedOsRule}' is not applicable on {compat.FeatureUpdate} (Build {compat.Build}, {compat.Edition}).",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!string.IsNullOrWhiteSpace(spec.RequiredEdition) &&
                !IsEditionRuleSatisfied(spec.RequiredEdition, compat))
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.NotApplicable,
                    Reason = $"Requires Windows {spec.RequiredEdition} edition (detected {(string.IsNullOrWhiteSpace(compat.Edition) ? "Home/Unknown" : compat.Edition)}).",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!spec.HasRequiredWindowsFeature)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.Unsupported,
                    Reason = string.IsNullOrWhiteSpace(spec.WindowsFeatureName)
                        ? "Required Windows OS API or feature is not exposed on this build."
                        : $"Required Windows feature '{spec.WindowsFeatureName}' is not exposed on build {compat.Build}.",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (!spec.HasRequiredHardwareCapability)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.NotApplicable,
                    Reason = string.IsNullOrWhiteSpace(spec.HardwareCapabilityName)
                        ? "Required hardware capability is not present on this device."
                        : $"Required hardware capability '{spec.HardwareCapabilityName}' was not detected.",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            if (spec.MaxValidatedBuild > 0 && compat.Build > spec.MaxValidatedBuild)
            {
                return new TargetCompatibilityResult
                {
                    Status = CompatibilityEvaluationStatus.NotValidated,
                    Reason = $"Windows build {compat.Build} exceeds validated maximum build {spec.MaxValidatedBuild} for '{spec.TargetId}'.",
                    RollbackAvailable = spec.RollbackSupported,
                    EffectiveBuild = compat.Build,
                    FeatureUpdate = compat.FeatureUpdate,
                    SupportTier = compat.Tier
                };
            }

            return new TargetCompatibilityResult
            {
                Status = CompatibilityEvaluationStatus.Applicable,
                Reason = $"Compatible with {compat.FeatureUpdate} (Build {compat.Build}).",
                RollbackAvailable = spec.RollbackSupported,
                EffectiveBuild = compat.Build,
                FeatureUpdate = compat.FeatureUpdate,
                SupportTier = compat.Tier
            };
        }

        private static bool IsEditionRuleSatisfied(string rule, WindowsCompatibilityReport compat)
        {
            if (string.IsNullOrWhiteSpace(rule)) return true;
            bool requiresProOrEnt = (rule.Contains("Pro", StringComparison.OrdinalIgnoreCase) ||
                                     rule.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
                                     rule.Contains("Education", StringComparison.OrdinalIgnoreCase)) &&
                                    !rule.Contains("Home", StringComparison.OrdinalIgnoreCase) &&
                                    !rule.Contains("All", StringComparison.OrdinalIgnoreCase);

            if (requiresProOrEnt && compat.IsHomeEdition)
                return false;

            return true;
        }

        public static bool IsWindowsRuleSupported(
            string? supportedOsRule,
            int build,
            string? architecture = "x64",
            string? productName = null,
            string? edition = null)
        {
            var compat = EvaluateWindowsCompatibility(productName, edition, build, architecture);
            if (!compat.IsSupported)
                return false;

            if (string.IsNullOrWhiteSpace(supportedOsRule))
                return true;

            string rule = supportedOsRule.Trim();
            if (rule.Equals("All", StringComparison.OrdinalIgnoreCase) ||
                rule.Equals("Universal", StringComparison.OrdinalIgnoreCase))
                return true;

            bool mentionsWin10 = System.Text.RegularExpressions.Regex.IsMatch(rule, @"(?:Windows\s+10|\bWin10\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            bool mentionsWin11 = System.Text.RegularExpressions.Regex.IsMatch(rule, @"(?:Windows\s+11|\bWin11\b|/\s*11\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (mentionsWin11 && !mentionsWin10 && build < 22000)
                return false;

            if (mentionsWin10 && !mentionsWin11 && build >= 22000)
                return false;

            var buildMatch = System.Text.RegularExpressions.Regex.Match(rule, @"Build\s+(\d{5})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (buildMatch.Success && int.TryParse(buildMatch.Groups[1].Value, out int explicitMinBuild) && build < explicitMinBuild)
                return false;

            if (rule.Contains("25H2", StringComparison.OrdinalIgnoreCase) && !mentionsWin10 && build < 26200)
                return false;

            if (rule.Contains("24H2", StringComparison.OrdinalIgnoreCase) && !mentionsWin10 && build < 26100)
                return false;

            if (rule.Contains("23H2", StringComparison.OrdinalIgnoreCase) && !mentionsWin10 && build < 22631)
                return false;

            if (rule.Contains("22H2", StringComparison.OrdinalIgnoreCase) && !mentionsWin10 && build < 22621)
                return false;

            if (rule.Contains("21H2", StringComparison.OrdinalIgnoreCase) && mentionsWin11 && !mentionsWin10 && build < 22000)
                return false;

            if (rule.Contains("2004+", StringComparison.OrdinalIgnoreCase) && build < 19041)
                return false;

            if (rule.Contains("1903+", StringComparison.OrdinalIgnoreCase) && build < 18362)
                return false;

            if (rule.Contains("1803+", StringComparison.OrdinalIgnoreCase) && build < 17134)
                return false;

            if (rule.Contains("1709+", StringComparison.OrdinalIgnoreCase) && build < 16299)
                return false;

            if (rule.Contains("1703+", StringComparison.OrdinalIgnoreCase) && build < 15063)
                return false;

            if (!IsEditionRuleSatisfied(rule, compat))
                return false;

            return true;
        }

        private static readonly HashSet<int> LaptopChassisTypes = new() { 8, 9, 10, 11, 12, 14, 18, 21, 30, 31, 32 };
        private static readonly HashSet<int> DesktopChassisTypes = new() { 3, 4, 5, 6, 7, 13, 15, 16, 24, 34, 35, 36 };

        /// <summary>
        /// Authoritative Desktop vs Laptop chassis and internal battery detector.
        /// Uses Win32_SystemEnclosure.ChassisTypes + Win32_Battery (excluding external HID/USB UPS units)
        /// so Desktops with UPS units or battery.sys are never misclassified as Laptops.
        /// </summary>
        public static (bool? IsLaptop, bool? HasInternalBattery, string ChassisLabel, string Source) DetectChassisAndBattery(bool forceRefresh = false)
        {
            lock (_cacheLock)
            {
                if (!forceRefresh && _cachedChassis.HasValue && (DateTime.UtcNow - _cachedChassisAtUtc).TotalMinutes < 10)
                    return _cachedChassis.Value;
            }

            bool? isLaptop = null;
            bool? hasInternalBattery = null;
            string chassisLabel = "Unknown";
            string source = "Unprobed";

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var encSearcher = new ManagementObjectSearcher("SELECT ChassisTypes FROM Win32_SystemEnclosure");
                    foreach (ManagementObject obj in encSearcher.Get())
                    {
                        if (obj["ChassisTypes"] is ushort[] types && types.Length > 0)
                        {
                            if (types.Any(t => LaptopChassisTypes.Contains(t)))
                            {
                                isLaptop = true;
                                chassisLabel = "Laptop/Portable";
                                source = "Win32_SystemEnclosure.ChassisTypes";
                                break;
                            }
                            if (types.Any(t => DesktopChassisTypes.Contains(t)))
                            {
                                isLaptop = false;
                                chassisLabel = "Desktop/Workstation";
                                source = "Win32_SystemEnclosure.ChassisTypes";
                            }
                        }
                        else if (obj["ChassisTypes"] is short[] stypes && stypes.Length > 0)
                        {
                            if (stypes.Any(t => LaptopChassisTypes.Contains(t)))
                            {
                                isLaptop = true;
                                chassisLabel = "Laptop/Portable";
                                source = "Win32_SystemEnclosure.ChassisTypes";
                                break;
                            }
                            if (stypes.Any(t => DesktopChassisTypes.Contains(t)))
                            {
                                isLaptop = false;
                                chassisLabel = "Desktop/Workstation";
                                source = "Win32_SystemEnclosure.ChassisTypes";
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    bool foundInternal = false;
                    bool foundAnyBattery = false;
                    using var batSearcher = new ManagementObjectSearcher("SELECT Name, Description, DeviceID FROM Win32_Battery");
                    foreach (ManagementObject bat in batSearcher.Get())
                    {
                        foundAnyBattery = true;
                        string bName = bat["Name"]?.ToString() ?? string.Empty;
                        string bDesc = bat["Description"]?.ToString() ?? string.Empty;
                        string bDev = bat["DeviceID"]?.ToString() ?? string.Empty;
                        bool looksLikeUps = bName.Contains("UPS", StringComparison.OrdinalIgnoreCase) ||
                                            bDesc.Contains("UPS", StringComparison.OrdinalIgnoreCase) ||
                                            bDev.Contains("HID", StringComparison.OrdinalIgnoreCase);
                        if (!looksLikeUps)
                        {
                            foundInternal = true;
                            break;
                        }
                    }

                    if (foundInternal)
                    {
                        hasInternalBattery = true;
                        if (isLaptop == null)
                        {
                            isLaptop = true;
                            chassisLabel = "Portable (Internal Battery)";
                            source = "Win32_Battery";
                        }
                    }
                    else if (isLaptop == false || !foundAnyBattery)
                    {
                        hasInternalBattery = false;
                    }
                }
                catch { }
            }

            var result = (isLaptop, hasInternalBattery, chassisLabel, source);
            lock (_cacheLock)
            {
                _cachedChassis = result;
                _cachedChassisAtUtc = DateTime.UtcNow;
            }
            return result;
        }

        /// <summary>
        /// Authoritative Windows Modern Standby (S0 Low Power Idle) detector:
        /// honors explicit PlatformAoAcOverride registry overrides and queries powercfg /a
        /// available sleep states (specifically before the "not available" section).
        /// </summary>
        public static bool DetectModernStandbySupport(bool forceRefresh = false)
        {
            if (!OperatingSystem.IsWindows())
                return false;

            lock (_cacheLock)
            {
                if (!forceRefresh && _cachedModernStandby.HasValue && (DateTime.UtcNow - _cachedModernStandbyAtUtc).TotalMinutes < 10)
                    return _cachedModernStandby.Value;
            }

            bool isModernStandby = false;
            try
            {
                bool explicitS3Override = false;
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var pwrKey = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power", false);
                if (pwrKey != null)
                {
                    object? aoAcOverride = pwrKey.GetValue("PlatformAoAcOverride");
                    if (aoAcOverride != null)
                    {
                        int ov = Convert.ToInt32(aoAcOverride);
                        if (ov == 0)
                            explicitS3Override = true;
                        else if (ov == 1)
                            isModernStandby = true;
                    }

                    if (!explicitS3Override && !isModernStandby)
                    {
                        object? csEnabled = pwrKey.GetValue("CsEnabled");
                        if (csEnabled != null && Convert.ToInt32(csEnabled) == 1)
                            isModernStandby = true;
                    }
                }

                if (!explicitS3Override && !isModernStandby)
                {
                    string powerCfgPath = System.IO.Path.Combine(Environment.SystemDirectory, "powercfg.exe");
                    if (!System.IO.File.Exists(powerCfgPath)) powerCfgPath = "powercfg.exe";
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(powerCfgPath, "/a")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    });
                    if (p != null)
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(2000);
                        int notAvailIdx = output.IndexOf("not available", StringComparison.OrdinalIgnoreCase);
                        string availableSection = notAvailIdx > 0 ? output[..notAvailIdx] : output;
                        if (availableSection.Contains("S0 Low Power Idle", StringComparison.OrdinalIgnoreCase))
                        {
                            isModernStandby = true;
                        }
                    }
                }
            }
            catch { }

            lock (_cacheLock)
            {
                _cachedModernStandby = isModernStandby;
                _cachedModernStandbyAtUtc = DateTime.UtcNow;
            }
            return isModernStandby;
        }
    }
}
