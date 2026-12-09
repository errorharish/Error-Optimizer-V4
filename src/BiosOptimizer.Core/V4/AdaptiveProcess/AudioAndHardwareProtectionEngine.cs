#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public enum ProtectionCategory
    {
        None = 0,
        SelfOptimizer,
        AudioInfrastructure,
        AudioVendorRealtek,
        AudioVendorIntelSst,
        AudioVendorNahimic,
        AudioVendorRazerOrUsbAudio,
        AudioAmbiguousFailClosed,
        WindowsCore,
        WindowsSecurity,
        HardwareDriverOrKernel,
        GpuDisplayInfrastructure,
        InputHidUsbHardware,
        NetworkStorageDriver,
        OemHardwareMonitorOrController
    }

    public sealed record HardwareAudioProtectionVerdict(
        bool IsProtected,
        ProtectionCategory Category,
        string Reason,
        string EvidenceSource);

    /// <summary>
    /// Non-bypassable Audio, Hardware, Driver, Security, and Windows Core protection engine.
    /// Does NOT rely solely on executable names: inspects Windows service dependencies, PnP MEDIA /
    /// AudioEndpoint device registry classes, MMDevices APO/FX COM registrations, DriverStore paths,
    /// signed/FileVersionInfo publisher identity, and process/service dependency graphs.
    ///
    /// Ambiguous or unknown audio-related entities fail closed as PROTECTED.
    /// User-selected aggressive modes can NEVER bypass this layer.
    /// </summary>
    public sealed class AudioAndHardwareProtectionEngine
    {
        private static readonly Lazy<AudioAndHardwareProtectionEngine> _instance =
            new(() => new AudioAndHardwareProtectionEngine());
        public static AudioAndHardwareProtectionEngine Instance => _instance.Value;

        private readonly object _cacheLock = new();
        private DateTime _lastRegistryScanUtc = DateTime.MinValue;
        private readonly TimeSpan _registryCacheTtl = TimeSpan.FromSeconds(15);

        private HashSet<string> _dynamicAudioBinaries = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _dynamicAudioServices = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _dynamicAudioApoPaths = new(StringComparer.OrdinalIgnoreCase);

        // Mandatory core Windows audio services & RPC/COM/PnP dependencies
        private static readonly HashSet<string> CoreAudioServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "Audiosrv", "AudioEndpointBuilder", "MMCSS",
            "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay", "BthAvctpSvc", "BTAGService", "BthServ"
        };

        // Known Realtek audio services & executables
        private static readonly HashSet<string> RealtekAudioServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "RtkAudioUniversalService", "RtkAudioService", "RealtekAudioService",
            "RtkUWPService", "RtkBtManServ", "RtkAudUService", "RtkAudUService64",
            "Realtek Audio Universal Service"
        };

        private static readonly HashSet<string> RealtekAudioProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "rtkauduservice64", "rtkauduservice", "rtkngui64", "ravcpl64", "ravbg64",
            "rtkbtmanserv", "realtekaudioservice", "rtkuwpservice", "fmapo", "rtk"
        };

        // Known Intel Smart Sound Technology (SST) & Intel Audio services/processes
        private static readonly HashSet<string> IntelSstAudioServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "IntcAudioBus", "IntcOED", "IntcSDW", "IntcDMic", "IntcBTau", "IntcUSB",
            "IntelAudioService", "cAVS", "iSST", "Intel(R) Audio Service"
        };

        private static readonly HashSet<string> IntelSstAudioProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "intelaudioservice", "intcoed", "intcaudiobus", "isstagentsvc", "intelcphdcpsvc", "igfxem", "igfxhk", "igfxtray"
        };

        // Known Nahimic / A-Volute / Dolby / DTS / Waves audio APO/VAD/Mirroring services & processes
        private static readonly HashSet<string> NahimicAudioServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "NahimicService", "Nahimic2Svc", "Nahimic3Svc", "NahimicMirroring", "NahimicAPO",
            "A-Volute", "AVoluteSS3Vad", "SSAudioSvc", "DolbyDAXAPI", "DtsApoService",
            "WavesSysSvc", "WavesAudioService", "RtkWavesAudioService"
        };

        private static readonly HashSet<string> NahimicAudioProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "nahimicservice", "nahimic3", "nahimicsvc64", "nahimicsvc32", "nahimicnotifsrv",
            "nahimicvr", "nahimic2uilauncher", "ss3svc32", "ss3svc64", "wavessyssvc64",
            "dax3api", "dtsapo4service", "avolutenhbt"
        };

        // Known Razer & USB/Headset/Microphone audio services & processes
        private static readonly HashSet<string> RazerAndUsbAudioServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "RazerAudioService", "RzSynapseAudio", "THXSpatial", "THXService", "THXAudioService",
            "Razer Chroma SDK Server", "Razer Game Manager Service", "Razer Central Service",
            "RzActionSvc", "USBAudio", "usbaudio2", "BthHfAud", "BthA2dp"
        };

        private static readonly HashSet<string> RazerAndUsbAudioProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "razeraudioservice", "thxspatial", "thxservice", "thxaudio", "rzsynapseaudio",
            "rzaudioengine", "audiodg"
        };

        // Core Windows system executables (non-exhaustive; combined with System32/SysWOW64/WinSxS path checks)
        private static readonly HashSet<string> WindowsCoreExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "lsaiso",
            "svchost", "winlogon", "dwm", "explorer", "taskhostw", "sihost", "ctfmon", "fontdrvhost",
            "spoolsv", "runtimebroker", "searchhost", "shellexperiencehost", "startmenuexperiencehost",
            "textinputhost", "applicationframehost", "conhost", "dllhost", "wmiprvse", "dashost",
            "audiodg", "audiodg.exe", "LockApp", "Widgets", "SecurityHealthService", "SecurityHealthSystray",
            "MsMpEng", "NisSrv", "MpDefenderCoreService", "AggregatorHost", "Memory Compression",
            "WUDFHost", "UMDF", "wlanext", "CompPkgSrv", "vgc", "vgk"
        };

        // Audio keywords used strictly as a fail-closed safety net when ownership/classification is uncertain
        private static readonly string[] AmbiguousAudioKeywords =
        {
            "audiosrv", "audioendpoint", "audiodg", "realtek", "rtkaud", "nahimic", "a-volute", "avolute",
            "intel smart sound", "intcaudio", "intcoed", "intcsdw", "intcdmic", "isst", "cavs",
            "thxspatial", "thxaudio", "razer audio", "usbaudio", "hdaudio", "microphone", "speaker",
            "audioeffect", "audioapo", "aposervice", "audio_apo", "soundfx", "surround", "spdif", "headset"
        };

        internal static readonly string[] HardwareDriverVendors =
        {
            "NVIDIA", "Realtek", "Intel", "Advanced Micro Devices", "AMD", "Lenovo",
            "ASUSTeK", "Dell", "HP Inc.", "Hewlett-Packard", "Qualcomm", "MediaTek",
            "Broadcom", "Killer", "Dolby", "DTS", "Waves", "A-Volute", "Nahimic",
            "Razer", "THX", "Logitech", "Corsair", "SteelSeries", "Synaptics", "ELAN", "Wacom", "HID"
        };

        private static readonly string[] ProtectedSystemPathMarkers =
        {
            @"\windows\system32\",
            @"\windows\syswow64\",
            @"\windows\winsxs\",
            @"\windows\systemapps\",
            @"\windows\systemresources\",
            @"\driverstore\filerepository\",
            @"\windows\servicing\"
        };

        /// <summary>
        /// Refreshes live audio device class, PnP driver, APO COM, and DriverStore registrations from Windows Registry.
        /// Safe to call repeatedly (cached for 15s unless forceRefresh is set).
        /// </summary>
        public void EnsureLiveAudioHardwareInventory(bool forceRefresh = false)
        {
            lock (_cacheLock)
            {
                if (!forceRefresh && DateTime.UtcNow - _lastRegistryScanUtc < _registryCacheTtl)
                {
                    return;
                }

                var binaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var apoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    // 1. MEDIA Class Drivers ({4d36e96c-e325-11ce-bfc1-08002be10318})
                    ScanDriverClassSubkeys(
                        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}",
                        binaries, services, apoPaths);

                    // 2. Audio Endpoint Class Drivers ({c166523c-fe0c-4a94-a586-f1a80cfbbf3e})
                    ScanDriverClassSubkeys(
                        @"SYSTEM\CurrentControlSet\Control\Class\{c166523c-fe0c-4a94-a586-f1a80cfbbf3e}",
                        binaries, services, apoPaths);

                    // 3. MMDevices Render & Capture FxProperties APO COM CLSIDs
                    ScanMmDeviceApos(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render", apoPaths);
                    ScanMmDeviceApos(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture", apoPaths);
                }
                catch { }

                _dynamicAudioBinaries = binaries;
                _dynamicAudioServices = services;
                _dynamicAudioApoPaths = apoPaths;
                _lastRegistryScanUtc = DateTime.UtcNow;
            }
        }

        private static void ScanDriverClassSubkeys(
            string regPath,
            HashSet<string> binaries,
            HashSet<string> services,
            HashSet<string> apoPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(regPath, writable: false);
                if (key == null) return;

                foreach (string subName in key.GetSubKeyNames())
                {
                    if (!int.TryParse(subName, out _)) continue;
                    using var sub = key.OpenSubKey(subName, writable: false);
                    if (sub == null) continue;

                    CollectServiceValue(sub.GetValue("Service") as string, services);
                    CollectMultiString(sub.GetValue("UpperFilters"), services);
                    CollectMultiString(sub.GetValue("LowerFilters"), services);
                    CollectMultiString(sub.GetValue("AssociatedFilters"), services);

                    string? driverDesc = sub.GetValue("DriverDesc") as string;
                    string? provider = sub.GetValue("ProviderName") as string;
                    if (!string.IsNullOrWhiteSpace(driverDesc) || !string.IsNullOrWhiteSpace(provider))
                    {
                        using var settings = sub.OpenSubKey("Settings", writable: false);
                        if (settings != null)
                        {
                            CollectPathLikeValues(settings, binaries, apoPaths);
                        }
                    }
                }
            }
            catch { }
        }

        private static void ScanMmDeviceApos(string mmRegPath, HashSet<string> apoPaths)
        {
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(mmRegPath, writable: false);
                if (root == null) return;

                foreach (string devId in root.GetSubKeyNames())
                {
                    using var devKey = root.OpenSubKey(devId, writable: false);
                    using var fxKey = devKey?.OpenSubKey("FxProperties", writable: false);
                    if (fxKey == null) continue;

                    foreach (string valName in fxKey.GetValueNames())
                    {
                        if (fxKey.GetValue(valName) is not string valStr) continue;
                        if (Guid.TryParse(valStr, out var clsid))
                        {
                            string? path = ResolveComClsidPath(clsid);
                            if (!string.IsNullOrWhiteSpace(path))
                            {
                                apoPaths.Add(path);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static string? ResolveComClsidPath(Guid clsid)
        {
            string braced = clsid.ToString("B");
            foreach (string serverSub in new[] { "InprocServer32", "LocalServer32" })
            {
                try
                {
                    using var k = Registry.ClassesRoot.OpenSubKey($@"CLSID\{braced}\{serverSub}", writable: false);
                    if (k?.GetValue(null) is string raw && !string.IsNullOrWhiteSpace(raw))
                    {
                        return NormalizePath(Environment.ExpandEnvironmentVariables(raw));
                    }
                }
                catch { }
            }
            return null;
        }

        private static void CollectServiceValue(string? val, HashSet<string> services)
        {
            if (!string.IsNullOrWhiteSpace(val))
                services.Add(val.Trim());
        }

        private static void CollectMultiString(object? raw, HashSet<string> services)
        {
            if (raw is string[] arr)
            {
                foreach (var s in arr)
                    if (!string.IsNullOrWhiteSpace(s))
                        services.Add(s.Trim());
            }
            else if (raw is string s && !string.IsNullOrWhiteSpace(s))
            {
                foreach (var part in s.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    services.Add(part.Trim());
            }
        }

        private static void CollectPathLikeValues(RegistryKey key, HashSet<string> binaries, HashSet<string> apoPaths)
        {
            try
            {
                foreach (string name in key.GetValueNames())
                {
                    if (key.GetValue(name) is string s && (s.Contains(".exe", StringComparison.OrdinalIgnoreCase) || s.Contains(".dll", StringComparison.OrdinalIgnoreCase)))
                    {
                        string norm = NormalizePath(Environment.ExpandEnvironmentVariables(s));
                        if (norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            binaries.Add(norm);
                        else
                            apoPaths.Add(norm);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Non-bypassable evaluation of a running process for Windows, Security, Driver, Hardware, and Audio protection.
        /// Works with both live system inspection and deterministic test inputs.
        /// </summary>
        public HardwareAudioProtectionVerdict EvaluateProcess(
            int pid,
            string processName,
            string? executablePath,
            string? publisher,
            string? fileDescription = null,
            string? commandLine = null,
            string? hostedServiceName = null,
            uint serviceType = 0,
            bool isSignedByMicrosoftOrVendor = false)
        {
            EnsureLiveAudioHardwareInventory();

            string cleanName = NormalizeName(processName);
            string normPath = NormalizePath(executablePath);
            string pub = publisher ?? string.Empty;
            string desc = fileDescription ?? string.Empty;
            string cmd = commandLine ?? string.Empty;
            string svc = hostedServiceName ?? string.Empty;

            // 1. Self & Error Optimizer host/service/children protection
            var selfDto = new ProcessIdentityDto
            {
                ProcessId = pid,
                ProcessName = cleanName,
                ExecutablePath = normPath
            };
            if (ProtectedProcessPolicy.IsSelfOrOptimizerHost(selfDto, out string selfReason))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.SelfOptimizer, selfReason, "ProtectedProcessPolicy");
            }

            // 2. Non-bypassable Audio Infrastructure (Audiosrv, AudioEndpointBuilder, audiodg, MMCSS)
            if (cleanName.Equals("audiodg", StringComparison.OrdinalIgnoreCase) ||
                normPath.EndsWith(@"\audiodg.exe", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(svc) && CoreAudioServices.Contains(svc)))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioInfrastructure,
                    $"Windows core audio infrastructure ({cleanName}{(string.IsNullOrEmpty(svc) ? "" : "/" + svc)}) is permanently protected.",
                    "CoreAudioGuard");
            }

            // 3. Realtek Audio protection (service, process, path, publisher, description, APO registry)
            if (IsRealtekAudio(cleanName, svc, normPath, pub, desc, cmd))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioVendorRealtek,
                    $"Realtek audio driver/APO/service component ({cleanName}) is permanently protected.",
                    "RealtekAudioGuard");
            }

            // 4. Intel Smart Sound Technology (SST) & Intel Audio protection
            if (IsIntelSstAudio(cleanName, svc, normPath, pub, desc, cmd))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioVendorIntelSst,
                    $"Intel Smart Sound Technology / Intel Audio component ({cleanName}) is permanently protected.",
                    "IntelSstAudioGuard");
            }

            // 5. Nahimic / A-Volute / Dolby / DTS / Waves Audio protection
            if (IsNahimicAudio(cleanName, svc, normPath, pub, desc, cmd))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioVendorNahimic,
                    $"Nahimic / APO / VAD / audio processing component ({cleanName}) is permanently protected.",
                    "NahimicAudioGuard");
            }

            // 6. Razer Audio & USB/Headset/Mic Audio dependencies
            if (IsRazerOrUsbAudio(cleanName, svc, normPath, pub, desc, cmd))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioVendorRazerOrUsbAudio,
                    $"Razer / USB / headset audio processing component ({cleanName}) is permanently protected.",
                    "RazerUsbAudioGuard");
            }

            // 7. Live PnP Audio Endpoint / DriverStore / MMDevices APO registration match
            if ((!string.IsNullOrEmpty(svc) && _dynamicAudioServices.Contains(svc)) ||
                (!string.IsNullOrEmpty(normPath) && (_dynamicAudioBinaries.Contains(normPath) || _dynamicAudioApoPaths.Contains(normPath))))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioInfrastructure,
                    $"Active Windows MEDIA / AudioEndpoint driver or APO COM dependency ({cleanName}).",
                    "LiveWindowsAudioRegistry");
            }

            // 8. Fail-closed ambiguous audio match (any audio/sound/mic/headset/apo/vad/sst metadata not covered above)
            if (HasAmbiguousAudioSignal(cleanName, svc, normPath, pub, desc, cmd))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.AudioAmbiguousFailClosed,
                    $"Ambiguous or unclassified audio-related component ({cleanName}) failed closed as PROTECTED.",
                    "FailClosedAudioRule");
            }

            // 9. Kernel / FileSystem Driver hosts
            const uint DriverTypeMask = 0x00000001 | 0x00000002 | 0x00000008;
            if ((serviceType & DriverTypeMask) != 0)
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.HardwareDriverOrKernel,
                    $"Hosts kernel/file-system driver service (ServiceType=0x{serviceType:X}).",
                    "Win32ServiceType");
            }

            if (CleanSecurityOrAntiCheatMatch(cleanName, svc, normPath, pub, desc, out string secReason))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.WindowsSecurity, secReason, "SecurityAndAntiCheatGuard");
            }

            if (CleanConnectivityCriticalMatch(cleanName, svc, normPath, pub, desc, out string connReason))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.NetworkStorageDriver, connReason, "ConnectivityGuard");
            }

            // 10. Windows Core & Windows Security
            if (cleanName.Equals("MsMpEng", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("NisSrv", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("SecurityHealthService", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("SecurityHealthSystray", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("MpDefenderCoreService", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("LsaIso", StringComparison.OrdinalIgnoreCase))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.WindowsSecurity,
                    $"Windows Security / Defender infrastructure ({cleanName}) is permanently protected.",
                    "WindowsSecurityGuard");
            }

            if (WindowsCoreExecutables.Contains(cleanName) ||
                IsUnderProtectedSystemPath(normPath))
            {
                // Allow explicitly verified third-party updaters ONLY if outside Windows core paths
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.WindowsCore,
                    $"Windows OS core subsystem or protected OS binary ({cleanName}).",
                    "WindowsCorePathGuard");
            }

            // 11. GPU / Display, Chipset, Network, Storage, Input/HID/USB, Hardware Monitoring (NVIDIA/Intel/AMD/Lenovo)
            if (IsGpuOrDriverInfrastructure(cleanName, normPath, pub, desc))
            {
                return new HardwareAudioProtectionVerdict(
                    true,
                    ProtectionCategory.GpuDisplayInfrastructure,
                    $"Hardware / GPU / Chipset / Input / OEM driver component ({cleanName}) is protected.",
                    "HardwareDriverGuard");
            }

            // 12. Existing V4 SafetyKernel HardProtect integration
            var env = BiosOptimizer.Core.V4.Environments.EnvironmentDetector.Instance.CurrentInfo;
            if (HardProtectRegistry.Instance.IsProcessHardProtected(
                    cleanName,
                    normPath,
                    Array.Empty<string>(),
                    env.IsLaptop,
                    !env.IsOnAcPower,
                    env.SystemManufacturer,
                    env.HasBitLocker,
                    out string hpCat,
                    out string hpReason) &&
                !hpCat.Equals("ProtectedApplication", StringComparison.OrdinalIgnoreCase) &&
                !hpCat.Equals("APP", StringComparison.OrdinalIgnoreCase))
            {
                ProtectionCategory mapped = hpCat switch
                {
                    "Security" => ProtectionCategory.WindowsSecurity,
                    "Audio" => ProtectionCategory.AudioInfrastructure,
                    "DisplayGpu" => ProtectionCategory.GpuDisplayInfrastructure,
                    "Input" => ProtectionCategory.InputHidUsbHardware,
                    "Storage" or "Connectivity" => ProtectionCategory.NetworkStorageDriver,
                    "PowerThermal" => ProtectionCategory.OemHardwareMonitorOrController,
                    _ => ProtectionCategory.WindowsCore
                };
                return new HardwareAudioProtectionVerdict(true, mapped, hpReason, $"HardProtectRegistry:{hpCat}");
            }

            return new HardwareAudioProtectionVerdict(false, ProtectionCategory.None, "Not matched by hardware/audio/OS protection rules.", "Clear");
        }

        /// <summary>
        /// Non-bypassable evaluation of a Windows Service and its dependency / hardware context.
        /// </summary>
        public HardwareAudioProtectionVerdict EvaluateService(
            string serviceName,
            string? displayName,
            string? binaryPath,
            string? description = null,
            string? publisher = null,
            uint serviceType = 0,
            string? serviceGroup = null,
            IReadOnlyList<string>? dependsOnServices = null,
            IReadOnlyList<string>? dependentServices = null)
        {
            EnsureLiveAudioHardwareInventory();

            string svc = serviceName?.Trim() ?? string.Empty;
            string disp = displayName ?? string.Empty;
            string desc = description ?? string.Empty;
            string path = NormalizePath(binaryPath);
            string pub = publisher ?? string.Empty;
            string grp = serviceGroup ?? string.Empty;

            if (string.IsNullOrEmpty(svc))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.WindowsCore, "Empty service identity failed closed.", "FailClosed");
            }

            // 1. Self optimizer service
            if (svc.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase) ||
                svc.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.SelfOptimizer, "Error Optimizer background service is protected.", "SelfProtection");
            }

            // 2. Core Windows Audio & Audio-critical RPC/COM/PnP services
            if (CoreAudioServices.Contains(svc) ||
                svc.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) ||
                grp.Equals("AudioGroup", StringComparison.OrdinalIgnoreCase))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioInfrastructure, $"Windows core audio/RPC service '{svc}' is unconditionally protected.", "CoreAudioServiceGuard");
            }

            // 3. Realtek / Intel SST / Nahimic / Razer & USB audio service checks
            if (RealtekAudioServices.Contains(svc) || IsRealtekAudio(svc, svc, path, pub, disp + " " + desc, string.Empty))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioVendorRealtek, $"Realtek audio service '{svc}' is unconditionally protected.", "RealtekServiceGuard");
            }

            if (IntelSstAudioServices.Contains(svc) || IsIntelSstAudio(svc, svc, path, pub, disp + " " + desc, string.Empty))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioVendorIntelSst, $"Intel SST / Intel Audio service '{svc}' is unconditionally protected.", "IntelSstServiceGuard");
            }

            if (NahimicAudioServices.Contains(svc) || IsNahimicAudio(svc, svc, path, pub, disp + " " + desc, string.Empty))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioVendorNahimic, $"Nahimic / APO / VAD audio service '{svc}' is unconditionally protected.", "NahimicServiceGuard");
            }

            if (RazerAndUsbAudioServices.Contains(svc) || IsRazerOrUsbAudio(svc, svc, path, pub, disp + " " + desc, string.Empty))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioVendorRazerOrUsbAudio, $"Razer / USB audio / headset service '{svc}' is unconditionally protected.", "RazerUsbAudioServiceGuard");
            }

            // 4. Reverse or forward service dependency on ANY audio service or live PnP MEDIA class driver
            if (_dynamicAudioServices.Contains(svc))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioInfrastructure, $"Service '{svc}' is registered in Windows PnP MEDIA/AudioEndpoint driver class.", "LiveWindowsAudioRegistry");
            }

            if (dependentServices != null)
            {
                foreach (string dep in dependentServices)
                {
                    if (CoreAudioServices.Contains(dep) || RealtekAudioServices.Contains(dep) ||
                        IntelSstAudioServices.Contains(dep) || NahimicAudioServices.Contains(dep) ||
                        RazerAndUsbAudioServices.Contains(dep) || _dynamicAudioServices.Contains(dep) ||
                        HasAmbiguousAudioSignal(dep, dep, string.Empty, string.Empty, string.Empty, string.Empty))
                    {
                        return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioInfrastructure, $"Audio service '{dep}' depends on service '{svc}'.", "AudioDependencyGraph");
                    }
                }
            }

            if (dependsOnServices != null)
            {
                foreach (string parent in dependsOnServices)
                {
                    if (CoreAudioServices.Contains(parent) && HasAmbiguousAudioSignal(svc, svc, path, pub, disp + " " + desc, string.Empty))
                    {
                        return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioAmbiguousFailClosed, $"Service '{svc}' depends on '{parent}' and carries audio signals.", "AudioDependencyFailClosed");
                    }
                }
            }

            if (HasAmbiguousAudioSignal(svc, svc, path, pub, disp + " " + desc, string.Empty))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.AudioAmbiguousFailClosed, $"Ambiguous audio-related service '{svc}' failed closed as PROTECTED.", "FailClosedAudioRule");
            }

            // 5. Kernel / FileSystem Driver Services
            const uint DriverTypeMask = 0x00000001 | 0x00000002 | 0x00000008;
            if ((serviceType & DriverTypeMask) != 0)
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.HardwareDriverOrKernel, $"Kernel or filesystem driver service '{svc}' (0x{serviceType:X}).", "DriverServiceGuard");
            }

            if (CleanSecurityOrAntiCheatMatch(svc, svc, path, pub, disp + " " + desc, out string secSvcReason))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.WindowsSecurity, secSvcReason, "SecurityAndAntiCheatServiceGuard");
            }

            if (CleanConnectivityCriticalMatch(svc, svc, path, pub, disp + " " + desc, out string connSvcReason))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.NetworkStorageDriver, connSvcReason, "ConnectivityServiceGuard");
            }

            // 6. Core OS, Security, DriverStore, and Hardware Vendor services
            if (IsUnderProtectedSystemPath(path) || IsGpuOrDriverInfrastructure(svc, path, pub, disp + " " + desc))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.HardwareDriverOrKernel, $"Windows system, security, or hardware driver service '{svc}'.", "SystemAndDriverGuard");
            }

            var env = BiosOptimizer.Core.V4.Environments.EnvironmentDetector.Instance.CurrentInfo;
            if (HardProtectRegistry.Instance.IsServiceHardProtected(svc, env.IsLaptop, env.SystemManufacturer, out string cat) &&
                !cat.Equals("ProtectedApplication", StringComparison.OrdinalIgnoreCase) &&
                !cat.Equals("APP", StringComparison.OrdinalIgnoreCase))
            {
                return new HardwareAudioProtectionVerdict(true, ProtectionCategory.HardwareDriverOrKernel, $"Hard-protected system/driver service '{svc}' [{cat}].", $"HardProtect:{cat}");
            }

            return new HardwareAudioProtectionVerdict(false, ProtectionCategory.None, "Service not blocked by hardware/audio/Windows protection.", "Clear");
        }

        private static bool IsRealtekAudio(string name, string svc, string path, string pub, string desc, string cmd)
        {
            if (RealtekAudioServices.Contains(svc) || RealtekAudioProcesses.Contains(name))
                return true;

            string combined = $"{name} {svc} {path} {pub} {desc} {cmd}";
            bool hasRealtek = combined.Contains("Realtek", StringComparison.OrdinalIgnoreCase) ||
                              combined.Contains("RtkAud", StringComparison.OrdinalIgnoreCase) ||
                              combined.Contains("RtkAudio", StringComparison.OrdinalIgnoreCase);

            return hasRealtek;
        }

        private static bool IsIntelSstAudio(string name, string svc, string path, string pub, string desc, string cmd)
        {
            if (IntelSstAudioServices.Contains(svc) || IntelSstAudioProcesses.Contains(name))
                return true;

            string combined = $"{name} {svc} {path} {pub} {desc} {cmd}";
            bool isIntel = pub.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                           path.Contains(@"\Intel\", StringComparison.OrdinalIgnoreCase) ||
                           name.StartsWith("Intc", StringComparison.OrdinalIgnoreCase) ||
                           svc.StartsWith("Intc", StringComparison.OrdinalIgnoreCase) ||
                           combined.Contains("Smart Sound", StringComparison.OrdinalIgnoreCase);

            if (!isIntel) return false;

            return combined.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("Smart Sound", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("SST", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("cAVS", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("OED", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("DMic", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("SDW", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("Intc", StringComparison.OrdinalIgnoreCase) ||
                   svc.StartsWith("Intc", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNahimicAudio(string name, string svc, string path, string pub, string desc, string cmd)
        {
            if (NahimicAudioServices.Contains(svc) || NahimicAudioProcesses.Contains(name))
                return true;

            string combined = $"{name} {svc} {path} {pub} {desc} {cmd}";
            return combined.Contains("Nahimic", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("A-Volute", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("AVolute", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("WavesAudio", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("WavesSysSvc", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("DolbyDAX", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("DtsApo", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRazerOrUsbAudio(string name, string svc, string path, string pub, string desc, string cmd)
        {
            if (RazerAndUsbAudioServices.Contains(svc) || RazerAndUsbAudioProcesses.Contains(name))
                return true;

            string combined = $"{name} {svc} {path} {pub} {desc} {cmd}";
            if (combined.Contains("THXSpatial", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("THXService", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("RazerAudio", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("RzSynapseAudio", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("RzAudio", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Razer / Logitech / Corsair / SteelSeries / HyperX components ONLY if audio/headset/mic/driver related
            bool isPeripheralAudioVendor =
                pub.Contains("Razer", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\Razer\", StringComparison.OrdinalIgnoreCase) ||
                pub.Contains("THX", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("SteelSeries", StringComparison.OrdinalIgnoreCase);

            if (isPeripheralAudioVendor &&
                (combined.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("Sound", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("Mic", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("THX", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("Sonar", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("Spatial", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static bool HasAmbiguousAudioSignal(string name, string svc, string path, string pub, string desc, string cmd)
        {
            // Explicitly allow known pure-software browser/app names even if a generic word appears in command line flags,
            // EXCEPT when any hardware/APO/audio driver token matches.
            string targetMeta = $"{name} {svc} {desc} {pub}";
            foreach (string kw in AmbiguousAudioKeywords)
            {
                if (targetMeta.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // Check executable filename/folder directly for audio driver/APO tokens
            string pathMeta = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(pathMeta))
            {
                foreach (string kw in AmbiguousAudioKeywords)
                {
                    if (pathMeta.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        private static bool IsUnderProtectedSystemPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            foreach (var marker in ProtectedSystemPathMarkers)
            {
                if (path.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsGpuOrDriverInfrastructure(string name, string path, string pub, string desc)
        {
            string combined = $"{name} {path} {pub} {desc}";

            // DriverStore / Drivers folder paths
            if (path.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\System32\drivers\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // NVIDIA Display / Container / Telemetry / GPU infrastructure (always protected)
            if (pub.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nvcontainer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nvdisplay.container", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nvtelemetrycontainer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("nvcplui", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("NvOAWrapper", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("NVDisplay", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("nv", StringComparison.OrdinalIgnoreCase) && desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Intel GPU, Chipset, DTT/IPF, MEI, Connectivity drivers & vendor services
            if (pub.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\Intel\", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("igfx", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("ipf_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("dptf", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("esif_", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("RstMwService", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("jhi_service", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("LMS", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // AMD GPU, Chipset, Adrenalin, Audio & OEM hardware controllers
            if (pub.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) ||
                pub.Equals("AMD", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\AMD\", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("ImController", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("LenovoVantage", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("FnHotkey", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("LnvS", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("AMDRSServ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("atieclxx", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("atiesrxx", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("amd", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Kernel / Hardware Driver signed descriptions
            if ((pub.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) || HardwareDriverVendors.Any(v => pub.Contains(v, StringComparison.OrdinalIgnoreCase))) &&
                (desc.Contains("Driver", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Firmware", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Display Container", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Dynamic Tuning", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("HID", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Chipset", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
                 desc.Contains("Ethernet", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static readonly string[] SecurityAndAntiCheatTokens =
        {
            "easyanticheat", "battleye", "beservice", "bedaisy", "vgc", "vgk", "vgtray", "vanguard",
            "eaanticheat", "faceit", "esea", "ricochet", "gameguard", "mhyprot", "xigncode",
            "defender", "msmpeng", "mpdefendercore", "nissrv", "securityhealth", "wscsvc",
            "crowdstrike", "csfalcon", "sentinelone", "sentinelagent", "carbonblack",
            "malwarebytes", "kaspersky", "bitdefender", "eset", "ekrn", "norton", "mcafee",
            "sophos", "avast", "avgnt", "trendmicro", "webroot"
        };

        private static readonly string[] ConnectivityCriticalTokens =
        {
            "openvpn", "wireguard", "tailscale", "zerotier", "wintun", "tap-windows",
            "cloudflare warp", "cloudflarewarp", "warp-svc", "nordvpn", "protonvpn",
            "mullvad", "expressvpn", "anyconnect", "globalprotect", "pangpa", "pangps",
            "forticlient", "pulsesecure", "hamachi", "killswitch", "netadapter", "ndis"
        };

        private static bool CleanSecurityOrAntiCheatMatch(string name, string svc, string path, string pub, string desc, out string reason)
        {
            reason = string.Empty;
            string combined = $"{name} {svc} {path} {pub} {desc}";
            foreach (string token in SecurityAndAntiCheatTokens)
            {
                if (name.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    svc.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Security, antivirus, or anti-cheat component ('{token}') is permanently protected.";
                    return true;
                }
            }
            return false;
        }

        private static bool CleanConnectivityCriticalMatch(string name, string svc, string path, string pub, string desc, out string reason)
        {
            reason = string.Empty;
            string combined = $"{name} {svc} {path} {pub} {desc}";
            foreach (string token in ConnectivityCriticalTokens)
            {
                if (name.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    svc.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Connectivity-critical VPN or network tunnel component ('{token}') is permanently protected.";
                    return true;
                }
            }
            return false;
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
            string cleaned = path.Trim();
            if (cleaned.StartsWith("\"", StringComparison.Ordinal))
            {
                int closing = cleaned.IndexOf('"', 1);
                if (closing > 1) cleaned = cleaned.Substring(1, closing - 1);
            }
            else
            {
                int exeIdx = cleaned.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0) cleaned = cleaned.Substring(0, exeIdx + 4);
                int dllIdx = cleaned.IndexOf(".dll ", StringComparison.OrdinalIgnoreCase);
                if (dllIdx > 0) cleaned = cleaned.Substring(0, dllIdx + 4);
            }
            return cleaned.Replace('/', '\\').Trim();
        }
    }
}
