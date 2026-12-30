using BiosOptimizer.Core.V4.Recommendations;
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BiosOptimizer.Core.V4.Safety
{
    /// <summary>
    /// Master registry of non-terminable, non-stoppable system components.
    /// Loaded at startup from data/hard_protect_services.json and data/hard_protect_processes.json
    /// with embedded structural fallbacks.
    /// Guarantees connectivity, audio, display, storage, input, security, and power thermal safety.
    /// </summary>
    public class HardProtectRegistry
    {
        private static readonly Lazy<HardProtectRegistry> _instance = new(() => new HardProtectRegistry());
        public static HardProtectRegistry Instance => _instance.Value;

        // Service sets (case-insensitive)
        private readonly HashSet<string> _connectivityServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _audioServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _storageServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _securityServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _laptopPowerThermalServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _gpuServices = new(StringComparer.OrdinalIgnoreCase);

        // Process sets & patterns (case-insensitive)
        private readonly HashSet<string> _protectedProcessNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _connectivityModules = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _connectivityPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _connectivityNamePrefixes = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _audioModules = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _audioProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _audioKeywords = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _displayGpuModules = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _displayGpuProcesses = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _storageProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inputProcesses = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _securityProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _securityModules = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _securityVendors = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, List<string>> _laptopPowerThermalProcesses = new(StringComparer.OrdinalIgnoreCase);

        public int ConnectivityServicesCount => _connectivityServices.Count;
        public int AudioServicesCount => _audioServices.Count;
        public int StorageServicesCount => _storageServices.Count;
        public int SecurityProcessesCount => _securityProcesses.Count + _securityVendors.Count;
        public int GpuProcessesCount => _displayGpuProcesses.Count;
        public int StorageProcessesCount => _storageProcesses.Count;
        public int InputProcessesCount => _inputProcesses.Count;
        public int PowerThermalServicesCount => _laptopPowerThermalServices.Count;

        public static bool IsServiceProtected(string serviceName, bool isLaptop = false, string? oem = null)
            => Instance.IsServiceHardProtected(serviceName, isLaptop, oem);

        /// <summary>
        /// Checks only core Windows security, kernel storage, and protected application rules
        /// (excluding forward regressive-tweak guards so LegacyRecovery can safely restore them).
        /// </summary>
        public static bool IsCoreSecurityOrDriverProtected(string target, out string reason)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                reason = string.Empty;
                return false;
            }
            if (IsServiceProtected(target))
            {
                reason = $"Target '{target}' is a protected Windows service.";
                return true;
            }
            if (IsProcessProtected(target))
            {
                reason = $"Target '{target}' is a protected Windows process.";
                return true;
            }
            if (target.Contains(@"\Services\stornvme", StringComparison.OrdinalIgnoreCase))
            {
                reason = "NVMe Storport driver parameters under 'stornvme' are protected Windows kernel storage infrastructure.";
                return true;
            }
            if (target.Contains("FeatureSettingsOverride", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Hardware speculative execution mitigations (Spectre Variant 2) are protected by Windows security policy.";
                return true;
            }
            reason = string.Empty;
            return false;
        }

        public static bool IsProtected(string target, out string reason)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                reason = string.Empty;
                return false;
            }
            if (IsServiceProtected(target))
            {
                reason = $"Target '{target}' is a protected Windows service.";
                return true;
            }
            if (IsProcessProtected(target))
            {
                reason = $"Target '{target}' is a protected Windows process.";
                return true;
            }
            if (target.Contains(@"\Services\stornvme", StringComparison.OrdinalIgnoreCase))
            {
                reason = "NVMe Storport driver parameters under 'stornvme' are protected Windows kernel storage infrastructure.";
                return true;
            }
            if (target.Contains("FeatureSettingsOverride", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Hardware speculative execution mitigations (Spectre Variant 2) are protected by Windows security policy.";
                return true;
            }
            if (TryMatchRegressiveRegistryTarget(target, out string regressiveReason))
            {
                reason = regressiveReason;
                return true;
            }
            var (isBlocked, blockReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(target);
            if (isBlocked)
            {
                reason = blockReason;
                return true;
            }
            reason = string.Empty;
            return false;
        }

        private static readonly (string Fragment, string Reason)[] BlockedRegressiveRegistryFragments =
        {
            (@"\Windows\DWM\OverlayTestMode", "Disabling Windows Multi-Plane Overlay (OverlayTestMode) breaks DWM hardware composition, causing video playback lag and game stutters."),
            (@"\Windows\DWM\MaxQueuedBuffers", "Overriding DWM MaxQueuedBuffers causes compositor frame pacing stalls and input stutter."),
            (@"\Windows DWM\MaxQueuedBuffers", "Synthetic/invalid DWM MaxQueuedBuffers path is blocked."),
            (@"\Windows\DWM\ForceVsyncOff", "ForceVsyncOff is an unsupported/harmful DWM override."),
            (@"\GraphicsDrivers\Scheduler\EnablePreemption", "Disabling WDDM GPU preemption causes frame freezes, DWM stalls, and creative render slowdowns."),
            (@"\GraphicsDrivers\PreemptionLevel", "Overriding WDDM GPU preemption level destabilizes GPU scheduling and hardware acceleration."),
            (@"\GraphicsDrivers\HwSchLatency", "HwSchLatency is an unverified HAGS key and is blocked fail-closed."),
            (@"\MaxPreRenderedFrames", "Global MaxPreRenderedFrames override causes DX11/DX12/DWM frame pacing stutters and CPU/GPU stalls."),
            (@"\Direct3D\MaxFrameLatency", "Global Direct3D MaxFrameLatency override starves rendering pipelines and degrades FPS consistency."),
            (@"\PrerenderedFrames", "Global PrerenderedFrames override starves driver frame queues."),
            (@"\DirectX\MaxFrameLatency", "Global DirectX MaxFrameLatency override degrades DirectX frame pacing."),
            (@"\Session Manager\kernel\GlobalTimerResolutionRequests", "GlobalTimerResolutionRequests forces continuous high-rate timer interrupts across cores, hurting boost/thermals."),
            (@"\Session Manager\kernel\DistributeTimers", "DistributeTimers overrides kernel timer coalescing without validated workload benefit."),
            ("PowerMizerEnable", "Overriding NVIDIA PowerMizer clocks disrupts thermal/boost headroom and desktop/creative GPU power scaling."),
            ("PowerMizerLevel", "Overriding NVIDIA PowerMizer performance levels disrupts driver clock management."),
            ("PerfLevelSrc", "Overriding NVIDIA PerfLevelSrc breaks dynamic driver frequency scaling."),
            ("ForceP2P", "Forcing NVIDIA PCIe ForceP2P mode destabilizes driver DMA/PCIe power management."),
            (@"\PreventIndexingLowPriorityIO", "PreventIndexingLowPriorityIO breaks Windows Search indexing responsiveness."),
            (@"\FileSystem\BypassIoFlags", "BypassIoFlags (non-existent typo key) is blocked fail-closed."),
            (@"\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity\Enabled", "Disabling Hypervisor-Protected Code Integrity (HVCI / Core Isolation) weakens Windows kernel security without verified performance gain."),
            (@"\Memory Management\FeatureSettings", "Modifying speculative execution FeatureSettings weakens Windows CPU security mitigations."),
            (@"\Memory Management\DisablePageCombining", "DisablePageCombining is a synthetic Memory Management value; Windows memory compression is preserved."),
            (@"\Memory Management\DisablePagingCombining", "DisablePagingCombining is a non-existent/synthetic Memory Management registry value and is blocked fail-closed."),
            (@"\Memory Management\ZeroPageThreadPriority", "Overriding kernel ZeroPageThreadPriority destabilizes background page zeroing and memory allocation latency."),
            (@"\Session Manager\Kernel\DpcWatchdogPeriod", "Extending DpcWatchdogPeriod masks offending driver DPC latency stalls and risks system instability."),
            (@"\Session Manager\Executive\AdditionalWorkerThreads", "Overriding kernel executive worker thread pool counts risks scheduler contention without verified benefit."),
            (@"\Session Manager\Executive\AdditionalDelayedWorkerThreads", "Overriding kernel executive delayed worker thread pool counts risks scheduler contention without verified benefit."),
            (@"\Session Manager\Executive\AdditionalCriticalWorkerThreads", "Overriding kernel executive critical worker thread counts risks scheduler contention."),
            (@"\NVIDIA Corporation\Global\NVTweak", "Global NVTweak driver overrides (LowLatencyMode/PowerManagementMode/MaxFrameRate) degrade DX12/creative frame pacing and GPU clock headroom."),
            (@"\GraphicsDrivers\Scheduler\Priority", "Overriding WDDM Scheduler Priority can cause viewport/DWM compositor contention."),
            (@"\GraphicsDrivers\Scheduler\VsyncTimeoutOverride", "VsyncTimeoutOverride is an unverified WDDM scheduler key and is blocked fail-closed."),
            (@"\GraphicsDrivers\D3D12HardwareScheduling", "Undocumented D3D12HardwareScheduling key is disabled; use documented HwSchMode."),
            (@"\Direct3D\AllowVramOvercommit", "Overriding Direct3D AllowVramOvercommit causes GPU memory thrashing and VRAM stalls."),
            (@"\DirectDraw\ForceDXGIAcquireQueueSize", "Forcing DXGI acquire queue size overrides degrades DXGI swapchain frame pacing."),
            (@"\usbflags\DisableDeviceLowPower", "Unverified global usbflags DisableDeviceLowPower override is blocked fail-closed."),
            (@"\Services\disk\TimeOutValue", "Modifying core Windows disk driver TimeOutValue risks I/O timeout failures."),
            (@"\Services\PlugPlay\Parameters\HoldWaitTimeout", "Modifying core Windows PlugPlay timeout risks device enumeration instability."),
            (@"\Services\StorPort\Parameters\IdleTimeoutValue", "StorPort IdleTimeoutValue is an unverified kernel storage parameter."),
            (@"\Services\Tcpip\Parameters\TcpAckFrequency", "Global Tcpip\\Parameters\\TcpAckFrequency is ineffective/harmful compared to per-interface tuning."),
            (@"\Services\Tcpip\Parameters\TcpDelAckTicks", "Global Tcpip\\Parameters\\TcpDelAckTicks is ineffective/harmful compared to per-interface tuning."),
            (@"\Services\Tcpip\Parameters\TCPNoDelay", "Global Tcpip\\Parameters\\TCPNoDelay is not a Windows TCP/IP parameter (Nagle is per-socket); unsupported write blocked fail-closed."),
            (@"\Services\Tcpip\Parameters\GlobalMaxTcpWindowSize", "GlobalMaxTcpWindowSize=65535 caps legacy TCP receive windows and degrades modern Win10/11 TCP auto-tuning throughput."),
            (@"\Memory Management\EnablePageCombining", "Disabling Windows Memory Management page combining/compression increases physical RAM pressure on creative and gaming workloads."),
            (@"\Memory Management\DirtyPageThresholdPercent", "DirtyPageThresholdPercent is a synthetic/unverified Memory Management key and is blocked fail-closed."),
            (@"\Memory Management\SecondLevelDataCache", "SecondLevelDataCache is an obsolete NT4 CPU cache hint with no benefit on modern Windows kernels."),
            (@"\Memory Management\ThirdLevelDataCache", "ThirdLevelDataCache is a synthetic/unverified Memory Management key and is blocked fail-closed."),
            (@"\Memory Management\LowMemoryCommitThreshold", "LowMemoryCommitThreshold is a synthetic/unverified Memory Management key and is blocked fail-closed."),
            (@"\Control\Session Manager\IOPriority", "Global Session Manager\\IOPriority is a synthetic non-existent Windows kernel key."),
            (@"\Session Manager\Executive\WorkerThreads", "Overriding Session Manager\\Executive\\WorkerThreads breaks kernel thread pool self-tuning."),
            (@"\Session Manager\kernel\ForegroundQuantumThreshold", "ForegroundQuantumThreshold is a synthetic/unverified kernel scheduler key."),
            (@"\Session Manager\kernel\CpuSetsDaemonIsolation", "CpuSetsDaemonIsolation is a synthetic/unverified kernel scheduler key."),
            (@"\Session Manager\kernel\CpuSets", "Direct Session Manager\\kernel\\CpuSets=1 write is synthetic; CPU Sets allocation is kernel-managed."),
            (@"\Control\Power\D3ColdSupported", "Disabling D3ColdSupported breaks PCIe/USB D3Cold power saving and Modern Standby thermals."),
            (@"\Services\amdppm\Parameters\AffinityMaskPreference", "Synthetic amdppm AffinityMaskPreference overrides Windows hybrid/chiplet scheduler placement."),
            (@"\Services\disk\Parameters\CacheIsVolatile", "Overriding disk\\Parameters\\CacheIsVolatile risks unsafe storage write-cache state."),
            (@"\I\O System\PriorityBoostThreshold", "PriorityBoostThreshold is a synthetic/unverified I/O System key and is blocked fail-closed."),
            (@"\Services\Tcpip\Parameters\EnableTCPA", "NetDMA (EnableTCPA) was deprecated and removed in Windows 8+."),
            (@"\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\LargeMemoryRange", "LargeMemoryRange is not a documented display-driver value; writes into the GPU driver class key are blocked fail-closed (Resizable BAR is firmware/driver controlled)."),
            (@"\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\KMD_EnableFeatureTesting", "KMD_EnableFeatureTesting is an internal display-driver test flag and must never be enabled in production."),
            (@"\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\PP_ThermalAutoThrottlingEnable", "Writing GPU vendor class subkey 0000 blindly breaks multi-GPU/hybrid laptops."),
            (@"\BackgroundAccessApplications\GlobalUserDisabled", "Disabling background apps globally via BackgroundAccessApplications disrupts companion, licensing, and system tray helpers.")
        };

        internal static bool TryMatchRegressiveRegistryTarget(string target, out string reason)
        {
            string normalized = (target ?? string.Empty).Replace('/', '\\').Trim();
            foreach (var (fragment, msg) in BlockedRegressiveRegistryFragments)
            {
                if (normalized.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"[PROTECTED REGRESSIVE TARGET] {msg}";
                    return true;
                }
            }
            reason = string.Empty;
            return false;
        }

        /// <summary>
        /// Value-aware guardrail for targets that are safe only at validated desktop/input ranges
        /// (e.g., DoubleClickSpeed >= 400ms, Mouse/Keyboard buffer >= 100, EnablePrefetcher >= 3).
        /// </summary>
        public static bool IsRegressiveRegistryWrite(string target, string? targetValue, out string reason)
        {
            if (IsProtected(target, out reason))
                return true;

            string norm = (target ?? string.Empty).Replace('/', '\\').Trim();
            string raw = (targetValue ?? string.Empty).Trim();

            if (norm.EndsWith(@"\IoPageLockLimit", StringComparison.OrdinalIgnoreCase))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] IoPageLockLimit is deprecated on modern Windows versions and excluded fail-closed.";
                return true;
            }

            if (norm.EndsWith(@"\LargeSystemCache", StringComparison.OrdinalIgnoreCase) &&
                (!int.TryParse(raw, out int lscVal) || lscVal != 0))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] LargeSystemCache=1 biases physical RAM toward file cache, starving games and creative apps (only 0 Desktop Model is valid).";
                return true;
            }

            if (norm.EndsWith(@"\DisablePagingExecutive", StringComparison.OrdinalIgnoreCase) &&
                (!int.TryParse(raw, out int dpeVal) || dpeVal != 0))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] DisablePagingExecutive=1 locks kernel/driver pages in physical RAM, increasing memory pressure (only 0 default is valid).";
                return true;
            }

            if (norm.Contains(@"\Control\Power\PowerThrottling\PowerThrottlingOff", StringComparison.OrdinalIgnoreCase) &&
                (!int.TryParse(raw, out int ptVal) || ptVal != 0))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] Global PowerThrottlingOff=1 disables Windows EcoQoS efficiency core throttling across background daemons (only 0 default is valid).";
                return true;
            }

            // U3 decisions (forward writes only; restoring Windows defaults stays allowed, rollback never consults this guard)
            if (norm.EndsWith(@"\GraphicsDrivers\TdrDelay", StringComparison.OrdinalIgnoreCase) &&
                (!int.TryParse(raw, out int tdrVal) || tdrVal != 2))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] TdrDelay is documented by Microsoft as a testing/debugging key; raising it only lengthens GPU hang freezes before recovery (default 2 s preserved).";
                return true;
            }

            if (norm.EndsWith(@"\FileSystem\NtfsMemoryUsage", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int ntfsMemVal) && ntfsMemVal >= 2)
            {
                reason = "[PROTECTED REGRESSIVE TARGET] NtfsMemoryUsage=2 enlarges NTFS paged-pool usage (memory pressure) without a demonstrated desktop/NVMe benefit; Windows default preserved.";
                return true;
            }

            if (norm.EndsWith(@"\FileSystem\MaximumTunnelEntries", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int tunnelVal) && tunnelVal == 0)
            {
                reason = "[PROTECTED REGRESSIVE TARGET] MaximumTunnelEntries=0 disables NTFS file-name tunneling, changing timestamps/short names for apps that save via delete+rename; no performance basis.";
                return true;
            }

            if (norm.EndsWith(@"\Psched\NonBestEffortLimit", StringComparison.OrdinalIgnoreCase))
            {
                reason = "[PROTECTED REGRESSIVE TARGET] Psched NonBestEffortLimit only affects bandwidth reserved by QoS-requesting apps and writes a Group Policy key; unsupported benefit, blocked fail-closed.";
                return true;
            }

            if (norm.EndsWith(@"\EnablePrefetcher", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int prefetchVal) && prefetchVal < 3)
            {
                reason = "[PROTECTED REGRESSIVE TARGET] Disabling Windows Prefetcher (EnablePrefetcher < 3) slows cold launch for creative apps and desktop programs.";
                return true;
            }

            if (norm.EndsWith(@"\DoubleClickSpeed", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int dblSpeed) && dblSpeed > 0 && dblSpeed < 400)
            {
                reason = $"[PROTECTED REGRESSIVE TARGET] DoubleClickSpeed={dblSpeed}ms is below 400ms and causes missed double-clicks in Windows Explorer and desktop apps.";
                return true;
            }

            if ((norm.EndsWith(@"\MouseDataQueueSize", StringComparison.OrdinalIgnoreCase) ||
                 norm.EndsWith(@"\KeyboardDataQueueSize", StringComparison.OrdinalIgnoreCase)) &&
                int.TryParse(raw, out int qSize) && qSize < 100)
            {
                reason = $"[PROTECTED REGRESSIVE TARGET] Queue size {qSize} below 100 causes input buffer overflow and cursor/keystroke drops.";
                return true;
            }

            if (norm.EndsWith(@"\GameDVR_FSEBehaviorMode", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int fseVal) && fseVal == 2)
            {
                reason = "[PROTECTED REGRESSIVE TARGET] GameDVR_FSEBehaviorMode=2 disables DXGI Fullscreen Optimizations globally, hurting borderless/windowed VRR and MPO frame pacing.";
                return true;
            }

            if (norm.Contains(@"\Image File Execution Options\", StringComparison.OrdinalIgnoreCase) &&
                norm.EndsWith(@"\PerfOptions\CpuPriorityClass", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(raw, out int ifeoPrio) && (ifeoPrio == 3 || ifeoPrio == 4))
            {
                reason = $"[PROTECTED REGRESSIVE TARGET] Persistent IFEO CpuPriorityClass={ifeoPrio} (High/RealTime) preempts DWM, audio, and HID input threads.";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        public static bool IsProcessProtected(string processName, bool isLaptop = false, string? oem = null)
            => Instance.IsProcessHardProtected(processName, null, null, isLaptop, false, oem, false, out _, out _);

        public static HashSet<string> LoadProtectedServiceNames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inst = Instance;
            foreach (var s in inst._connectivityServices) set.Add(s);
            foreach (var s in inst._audioServices) set.Add(s);
            foreach (var s in inst._storageServices) set.Add(s);
            foreach (var s in inst._securityServices) set.Add(s);
            foreach (var s in inst._laptopPowerThermalServices) set.Add(s);
            foreach (var s in inst._gpuServices) set.Add(s);

            string[] coreSec = {
                "WinDefend", "MsMpEng", "SecurityHealthService", "SecurityHealthSystray", "Sense", "SenseCncProxy",
                "wscsvc", "CryptSvc", "RpcSs", "RpcEptMapper", "DcomLaunch", "BrokerInfrastructure",
                "SystemEventsBroker", "TimeBrokerSvc", "StateRepository", "CoreMessagingRegistrar",
                "EventLog", "EventSystem", "Schedule", "ProfSvc", "gpsvc", "LanmanWorkstation",
                "LanmanServer", "Dhcp", "Dnscache", "netprofm", "nlasvc", "Power", "PlugPlay",
                "W32Time", "VaultSvc", "KeyIso", "SamSs", "LsaIso", "mpssvc", "BFE", "InstallService",
                "WlanSvc", "bthserv", "AudioSrv", "AudioEndpointBuilder", "DeviceAssociationService",
                "Wcmsvc", "NcbService", "NetSetupSvc", "Netman", "Nsi", "WinHttpAutoProxySvc", "RasMan",
                "SstpSvc", "IKEEXT", "PolicyAgent", "BthAvctpSvc", "BthHFSrv", "BTAGService",
                "BluetoothUserService", "BthA2dp", "BthAvrcpTg", "Disk", "volume", "partmgr", "mountmgr",
                "fltmgr", "fileinfo", "filecrypt", "storahci", "stornvme", "storufs", "storport",
                "EhStorClass", "EhStorTcgDrv", "msahci", "BDESVC", "dot3svc", "eaphost", "WwanSvc", "RmSvc", "WSearch", "SysMain"
            };
            foreach (var s in coreSec) set.Add(s);

            return set;
        }

        public HardProtectRegistry(string? dataDir = null)
        {
            LoadData(dataDir);
        }

        private void LoadData(string? dataDir)
        {
            // Seed defaults first
            SeedBuiltInDefaults();

            try
            {
                string dir = dataDir ?? FindDataDirectory();
                string svcFile = Path.Combine(dir, "hard_protect_services.json");
                string procFile = Path.Combine(dir, "hard_protect_processes.json");

                if (File.Exists(svcFile))
                {
                    string json = File.ReadAllText(svcFile);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("connectivity", out var conn))
                        foreach (var item in conn.EnumerateArray()) _connectivityServices.Add(item.GetString()!);
                    if (root.TryGetProperty("audio", out var aud))
                        foreach (var item in aud.EnumerateArray()) _audioServices.Add(item.GetString()!);
                    if (root.TryGetProperty("storage", out var sto))
                        foreach (var item in sto.EnumerateArray()) _storageServices.Add(item.GetString()!);
                    if (root.TryGetProperty("security", out var sec))
                        foreach (var item in sec.EnumerateArray()) _securityServices.Add(item.GetString()!);
                    if (root.TryGetProperty("laptopPowerThermal", out var pwr))
                        foreach (var item in pwr.EnumerateArray()) _laptopPowerThermalServices.Add(item.GetString()!);
                }

                if (File.Exists(procFile))
                {
                    string json = File.ReadAllText(procFile);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("connectivity", out var conn))
                    {
                        if (conn.TryGetProperty("modules", out var mods))
                            foreach (var item in mods.EnumerateArray()) _connectivityModules.Add(item.GetString()!);
                        if (conn.TryGetProperty("paths", out var pths))
                            foreach (var item in pths.EnumerateArray()) _connectivityPaths.Add(item.GetString()!);
                        if (conn.TryGetProperty("namePrefixes", out var prfx))
                            foreach (var item in prfx.EnumerateArray()) _connectivityNamePrefixes.Add(item.GetString()!);
                    }

                    if (root.TryGetProperty("audio", out var aud))
                    {
                        if (aud.TryGetProperty("modules", out var mods))
                            foreach (var item in mods.EnumerateArray()) _audioModules.Add(item.GetString()!);
                        if (aud.TryGetProperty("processes", out var procs))
                            foreach (var item in procs.EnumerateArray())
                            {
                                string name = item.GetString()!;
                                _audioProcesses.Add(name);
                                _protectedProcessNames.Add(name);
                            }
                        if (aud.TryGetProperty("nameKeywords", out var keys))
                            foreach (var item in keys.EnumerateArray()) _audioKeywords.Add(item.GetString()!);
                    }

                    if (root.TryGetProperty("displayGpu", out var gpu))
                    {
                        if (gpu.TryGetProperty("modules", out var mods))
                            foreach (var item in mods.EnumerateArray()) _displayGpuModules.Add(item.GetString()!);
                        if (gpu.TryGetProperty("processes", out var procs))
                            foreach (var item in procs.EnumerateArray())
                            {
                                string name = item.GetString()!;
                                _displayGpuProcesses.Add(name);
                                _protectedProcessNames.Add(name);
                            }
                    }

                    if (root.TryGetProperty("storage", out var sto))
                    {
                        if (sto.TryGetProperty("processes", out var procs))
                            foreach (var item in procs.EnumerateArray())
                            {
                                string name = item.GetString()!;
                                _storageProcesses.Add(name);
                                _protectedProcessNames.Add(name);
                            }
                    }

                    if (root.TryGetProperty("input", out var inp))
                    {
                        if (inp.TryGetProperty("processes", out var procs))
                            foreach (var item in procs.EnumerateArray())
                            {
                                string name = item.GetString()!;
                                _inputProcesses.Add(name);
                                _protectedProcessNames.Add(name);
                            }
                    }

                    if (root.TryGetProperty("security", out var sec))
                    {
                        if (sec.TryGetProperty("modules", out var mods))
                            foreach (var item in mods.EnumerateArray()) _securityModules.Add(item.GetString()!);
                        if (sec.TryGetProperty("processes", out var procs))
                            foreach (var item in procs.EnumerateArray())
                            {
                                string name = item.GetString()!;
                                _securityProcesses.Add(name);
                                _protectedProcessNames.Add(name);
                            }
                        if (sec.TryGetProperty("vendors", out var vends))
                            foreach (var item in vends.EnumerateArray()) _securityVendors.Add(item.GetString()!);
                    }

                    if (root.TryGetProperty("laptopPowerThermal", out var lpt))
                    {
                        foreach (var prop in lpt.EnumerateObject())
                        {
                            var list = new List<string>();
                            foreach (var item in prop.Value.EnumerateArray())
                            {
                                list.Add(item.GetString()!);
                                _protectedProcessNames.Add(item.GetString()!);
                            }
                            _laptopPowerThermalProcesses[prop.Name] = list;
                        }
                    }
                }
            }
            catch
            {
                // Fallbacks already seeded
            }
        }

        private static string FindDataDirectory()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string p1 = Path.Combine(baseDir, "data");
            if (Directory.Exists(p1)) return p1;

            string cwd = Directory.GetCurrentDirectory();
            string p2 = Path.Combine(cwd, "data");
            if (Directory.Exists(p2)) return p2;

            string p3 = Path.Combine(cwd, "src", "BiosOptimizer.Core", "data");
            if (Directory.Exists(p3)) return p3;

            return baseDir;
        }

        private void SeedBuiltInDefaults()
        {
            // Connectivity services
            string[] connServices = {
                "WlanSvc", "dot3svc", "eaphost", "WwanSvc", "RmSvc", "Wcmsvc", "NcbService",
                "NetSetupSvc", "Netman", "netprofm", "NlaSvc", "Dhcp", "Dnscache", "Nsi",
                "LanmanWorkstation", "LanmanServer", "WinHttpAutoProxySvc", "RasMan", "SstpSvc",
                "IKEEXT", "PolicyAgent", "bthserv", "BthAvctpSvc", "BthHFSrv", "BTAGService",
                "BluetoothUserService", "BthA2dp", "BthAvrcpTg"
            };
            foreach (var s in connServices) _connectivityServices.Add(s);

            // Audio services
            string[] audServices = { "AudioSrv", "AudioEndpointBuilder", "DeviceAssociationService" };
            foreach (var s in audServices) _audioServices.Add(s);

            // Storage & Search infrastructure services
            string[] stoServices = { "Disk", "volume", "partmgr", "mountmgr", "fltmgr", "fileinfo", "filecrypt", "storahci", "stornvme", "storufs", "storport", "EhStorClass", "EhStorTcgDrv", "msahci", "StorSvc", "BrokerInfrastructure", "DcomLaunch", "WSearch", "SysMain" };
            foreach (var s in stoServices) _storageServices.Add(s);

            // GPU services
            string[] gpuSvcs = { "NvContainerLocalSystem", "nvsvc", "NVDisplay.ContainerLocalSystem", "AmdCrashDefenderService", "amdfendrs", "amdfendrsr" };
            foreach (var s in gpuSvcs) _gpuServices.Add(s);

            // Security services
            string[] secServices = { "WinDefend", "WdNisSvc", "Sense", "wscsvc", "mpssvc", "BFE", "BDESVC" };
            foreach (var s in secServices) _securityServices.Add(s);

            // Laptop power thermal
            string[] pwrServices = { "DellPowerManagerService", "DellDataVault", "DellTechHub", "AWCCService", "HPPowerManager", "HPSupportAssistant", "OmenHSA", "OmenCap", "LenovoVantageService", "Lenovo.Modern.ImController", "LenovoPowerManagement", "ASUSOptimization", "ASUSSystemAnalysis", "ArmouryCrateControlInterface", "AsusROGLSLService", "MSICenter", "MSICenterService", "AcerPowerManager", "AcerQuickAccess", "RazerSynapseService", "Razer Synapse Service", "SamsungSettings", "SamsungPowerManagement", "DptfService", "dptf_helper", "ipf_uf", "ipf_helper", "AmdPpm", "AmdPower" };
            foreach (var s in pwrServices) _laptopPowerThermalServices.Add(s);

            // Display GPU processes
            string[] gpuProcs = { "dwm.exe", "NVDisplay.Container.exe", "nvcontainer.exe", "nvsphelper64.exe", "AMD External Events Utility", "atieclxx.exe", "RadeonSoftware.exe", "RadeonSettings.exe", "amdfendrsr.exe", "igfxEM.exe", "igfxHK.exe", "igfxTray.exe", "IntelCpHDCPSvc.exe", "IntelGraphics.exe", "IntelDisplay.exe" };
            foreach (var p in gpuProcs) { _displayGpuProcesses.Add(p); _protectedProcessNames.Add(p); }

            // Storage processes
            string[] stoProcs = { "IAStorDataMgrSvc.exe", "IAStorIcon.exe", "RstMwService.exe", "SamsungMagician.exe", "MagicianSvc.exe", "CrucialStorageExecutive.exe", "SearchIndexer.exe" };
            foreach (var p in stoProcs) { _storageProcesses.Add(p); _protectedProcessNames.Add(p); }

            // Input processes
            string[] inpProcs = { "TextInputHost.exe", "ctfmon.exe", "TabletInputService.exe", "SynTPEnh.exe", "SynTPHelper.exe", "ETDService.exe", "ETDCtrl.exe", "iCUE.exe", "Corsair.Service.exe", "lghub.exe", "lghub_agent.exe", "Razer Synapse Service.exe", "RazerSynapse.exe", "SteelSeriesGG.exe", "DragonCenter.exe", "Wacom_Tablet.exe" };
            foreach (var p in inpProcs) { _inputProcesses.Add(p); _protectedProcessNames.Add(p); }

            // Security processes
            string[] secProcs = { "MsMpEng.exe", "DefenderSessionHelper.exe", "NisSrv.exe", "MpDefenderCoreService.exe", "SecurityHealthService.exe", "SecurityHealthSystray.exe", "SGrmBroker.exe", "LsaIso.exe" };
            foreach (var p in secProcs) { _securityProcesses.Add(p); _protectedProcessNames.Add(p); }

            // Security vendors (verified vendor names & specific product prefixes — no overbroad 2-3 char tokens)
            string[] secVendors = {
                "Kaspersky", "ESET", "Bitdefender", "McAfee", "Symantec", "Norton", "Avast",
                "avgui", "avgsvc", "avgtpx", "avgidsagent", "avgwdsvc",
                "Malwarebytes", "CrowdStrike", "SentinelOne", "Carbon Black", "Sophos", "Trend Micro",
                "Webroot", "Avira", "F-Secure",
                "K7TS", "K7CrvSvc", "K7RTScan", "K7SysMon", "K7AV", "K7FW",
                "Comodo",
                "360Tray", "360Safe", "360sd", "360rp", "ZhuDongFangYu", "QHSafeTray",
                "Dr.Web"
            };
            foreach (var v in secVendors) _securityVendors.Add(v);

            // Connectivity modules & prefixes (strictly kernel/driver & wireless stack — excludes user-mode wlanapi/wlanhlp/wlanmsm/wlansec DLLs)
            string[] connMods = { "bthport.sys", "bthaudiohs.sys", "bthhfenum.sys", "bthmodem.sys", "btwaudio.sys", "btwi2c.sys", "ibtusb.sys", "rtbth", "IntelBluetooth", "QualcommBth", "Netwtw", "rtwlan", "Qcamain" };
            foreach (var m in connMods) _connectivityModules.Add(m);

            string[] connPaths = { "\\Intel\\Wireless\\", "\\Realtek\\Wireless\\", "\\Qualcomm\\Wireless\\", "\\Broadcom\\Wireless\\" };
            foreach (var p in connPaths) _connectivityPaths.Add(p);

            string[] connPrfx = { "IntelWiFi", "IntelBluetooth", "IntelPROSet", "iwlwifi", "RtWlan", "RtkWlan", "RtkBtManServ", "RealtekWireless", "WlanExt", "WlanSvc", "Qcamain", "QCAWiFi", "qcwlan", "BcmWl", "Broadcom" };
            foreach (var p in connPrfx) _connectivityNamePrefixes.Add(p);

            // Audio processes, modules & keywords (specific APO/driver signatures — no bare DTS/Waves substrings)
            string[] audProcs = {
                "audiodg.exe", "AudioSrv", "AudioEndpointBuilder", "dasHost.exe",
                "RtkAudUService64.exe", "RtkAudioService64.exe", "RAVBg64.exe", "RAVCpl64.exe",
                "RTHDVCPL.exe", "RtHDVBg.exe", "RealtekService.exe", "WavesSysSvc64.exe", "DtsApo4Service.exe"
            };
            foreach (var p in audProcs) { _audioProcesses.Add(p); _protectedProcessNames.Add(p); }

            string[] audMods = { "RTKVHD64.sys", "RTKVHD.sys", "DolbyDAX", "DtsApo", "DtsAudio", "WavesSysSvc", "WavesAudio", "MaxxAudio", "IntcAudioBus.sys", "IntcOED.sys", "amdhd", "HDAudio.sys", "Nahimic" };
            foreach (var m in audMods) _audioModules.Add(m);

            string[] audKeys = { "Realtek", "Dolby", "DtsApo", "DtsAudio", "DTSAudioService", "WavesSysSvc", "WavesMaxxAudio", "Waves MaxxAudio", "Nahimic", "Sonic Studio", "Sonic Radar", "A-Volute", "Intel SST", "Intel Smart Sound", "AMD HD Audio", "NVIDIA HD Audio", "Cirrus Logic", "Conexant" };
            foreach (var k in audKeys) _audioKeywords.Add(k);
        }

        public bool IsServiceHardProtected(string serviceName, bool isLaptop, string? oem, out string category)
        {
            category = string.Empty;
            if (string.IsNullOrWhiteSpace(serviceName)) return true;

            string clean = serviceName.Trim();
            if (_connectivityServices.Contains(clean) || clean.StartsWith("bth", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("wlan", StringComparison.OrdinalIgnoreCase))
            {
                category = "CONN";
                return true;
            }
            if (_audioServices.Contains(clean) || clean.StartsWith("audio", StringComparison.OrdinalIgnoreCase))
            {
                category = "AUD";
                return true;
            }
            if (_gpuServices.Contains(clean) || clean.StartsWith("nv", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("amd", StringComparison.OrdinalIgnoreCase))
            {
                category = "GPU";
                return true;
            }
            if (_storageServices.Contains(clean))
            {
                category = "STO";
                return true;
            }
            if (_securityServices.Contains(clean) || clean.StartsWith("windefend", StringComparison.OrdinalIgnoreCase))
            {
                category = "SEC";
                return true;
            }
            if (_laptopPowerThermalServices.Contains(clean))
            {
                category = "PWR";
                return true;
            }
            if (ProtectedApplicationPolicy.Instance.IsServiceProtected(clean))
            {
                category = "APP";
                return true;
            }

            return false;
        }

        public bool IsServiceHardProtected(string serviceName, bool isLaptop = false, string? oem = null)
            => IsServiceHardProtected(serviceName, isLaptop, oem, out _);

        public bool IsProcessHardProtected(
            string processName,
            string? imagePath,
            IEnumerable<string>? loadedModules,
            bool isLaptop,
            bool onBattery,
            string? oem,
            bool hasBitLocker,
            out string category,
            out string reason)
        {
            category = string.Empty;
            reason = string.Empty;

            if (string.IsNullOrWhiteSpace(processName))
            {
                category = "Invalid";
                reason = "Empty process name";
                return true;
            }

            string cleanName = processName.Trim();
            string cleanNameWithExt = cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? cleanName : cleanName + ".exe";
            string cleanNameNoExt = cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? cleanName[..^4] : cleanName;

            // 1. Direct Connectivity Process Check
            if (_connectivityNamePrefixes.Any(p => cleanNameNoExt.StartsWith(p, StringComparison.OrdinalIgnoreCase) ||
                                                   (p.Length >= 6 && cleanNameNoExt.Contains(p, StringComparison.OrdinalIgnoreCase))))
            {
                category = "Connectivity";
                reason = $"Matches connectivity vendor prefix/keyword ({cleanName})";
                return true;
            }

            if (!string.IsNullOrEmpty(imagePath))
            {
                if (_connectivityPaths.Any(p => imagePath.Contains(p, StringComparison.OrdinalIgnoreCase)))
                {
                    category = "Connectivity";
                    reason = $"Located in connectivity driver path ({imagePath})";
                    return true;
                }
            }

            if (loadedModules != null)
            {
                foreach (var mod in loadedModules)
                {
                    string modFile = Path.GetFileName(mod);
                    if (string.IsNullOrEmpty(modFile)) continue;
                    if (_connectivityModules.Any(m => modFile.Equals(m, StringComparison.OrdinalIgnoreCase) ||
                                                      modFile.StartsWith(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        category = "Connectivity";
                        reason = $"Loads connectivity driver/module ({modFile})";
                        return true;
                    }
                }
            }

            // 2. Audio Infrastructure
            if (_audioProcesses.Contains(cleanName) || _audioProcesses.Contains(cleanNameWithExt) ||
                cleanName.Equals("audiodg", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("audiodg.exe", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("AudioSrv", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("AudioEndpointBuilder", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("dasHost", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Equals("dasHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                category = "Audio";
                reason = $"Core Windows/hardware audio process ({cleanName})";
                return true;
            }

            if (_audioKeywords.Any(k => cleanNameNoExt.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                category = "Audio";
                reason = $"Matches audio hardware vendor keyword ({cleanName})";
                return true;
            }

            if (loadedModules != null)
            {
                foreach (var mod in loadedModules)
                {
                    string modFile = Path.GetFileName(mod);
                    if (string.IsNullOrEmpty(modFile)) continue;
                    if (_audioModules.Any(m => modFile.Equals(m, StringComparison.OrdinalIgnoreCase) ||
                                               modFile.StartsWith(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        category = "Audio";
                        reason = $"Loads audio driver/APO module ({modFile})";
                        return true;
                    }
                }
            }

            // 3. Display / GPU
            if (_displayGpuProcesses.Contains(cleanName) || _displayGpuProcesses.Contains(cleanNameWithExt))
            {
                category = "DisplayGpu";
                reason = $"Display/GPU subsystem process ({cleanName})";
                return true;
            }

            if (loadedModules != null)
            {
                foreach (var mod in loadedModules)
                {
                    string modFile = Path.GetFileName(mod);
                    if (string.IsNullOrEmpty(modFile)) continue;
                    if (_displayGpuModules.Any(m => modFile.Equals(m, StringComparison.OrdinalIgnoreCase) ||
                                                    modFile.StartsWith(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        category = "DisplayGpu";
                        reason = $"Loads GPU kernel driver ({modFile})";
                        return true;
                    }
                }
            }

            // 4. Storage Infrastructure (including Windows SearchIndexer on both AC and battery)
            if (_storageProcesses.Contains(cleanName) || _storageProcesses.Contains(cleanNameWithExt))
            {
                category = "Storage";
                reason = $"Storage/Search indexing infrastructure process ({cleanName})";
                return true;
            }

            // 5. Input Devices & Peripherals
            if (_inputProcesses.Contains(cleanName) || _inputProcesses.Contains(cleanNameWithExt))
            {
                category = "Input";
                reason = $"Touchpad/Mouse/Input device host ({cleanName})";
                return true;
            }

            // 6. Security & Anti-Virus
            if (_securityProcesses.Contains(cleanName) || _securityProcesses.Contains(cleanNameWithExt))
            {
                category = "Security";
                reason = $"Windows Security / Defender process ({cleanName})";
                return true;
            }

            if (_securityVendors.Any(v => cleanNameNoExt.StartsWith(v, StringComparison.OrdinalIgnoreCase) ||
                                          (v.Length >= 6 && cleanNameNoExt.Contains(v, StringComparison.OrdinalIgnoreCase))))
            {
                category = "Security";
                reason = $"Third-party Anti-Virus / Security vendor ({cleanName})";
                return true;
            }

            if (hasBitLocker && loadedModules != null)
            {
                if (loadedModules.Any(m => m.Contains("fvevol.sys", StringComparison.OrdinalIgnoreCase) ||
                                           m.Contains("fveapi.dll", StringComparison.OrdinalIgnoreCase)))
                {
                    category = "Security";
                    reason = $"BitLocker encryption module host";
                    return true;
                }
            }

            // 7. Laptop Power & Thermal
            if (isLaptop)
            {
                if (_laptopPowerThermalServices.Contains(cleanName) || _laptopPowerThermalServices.Contains(cleanNameWithExt) ||
                    _laptopPowerThermalServices.Contains(cleanNameNoExt))
                {
                    category = "PowerThermal";
                    reason = $"OEM Laptop power and thermal control host ({cleanName})";
                    return true;
                }

                if (!string.IsNullOrEmpty(oem))
                {
                    foreach (var kvp in _laptopPowerThermalProcesses)
                    {
                        if (oem.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            if (kvp.Value.Any(p => p.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ||
                                                   p.Equals(cleanNameWithExt, StringComparison.OrdinalIgnoreCase)))
                            {
                                category = "PowerThermal";
                                reason = $"{kvp.Key} Laptop power and thermal control process ({cleanName})";
                                return true;
                            }
                        }
                    }
                }
            }

            // 8. V4 Protected Application / Service Exclusion Policy
            var appMatch = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(cleanNameNoExt, imagePath);
            if (appMatch.IsProtected)
            {
                category = "ProtectedApplication";
                reason = appMatch.Reason;
                return true;
            }

            return false;
        }
    }
}
