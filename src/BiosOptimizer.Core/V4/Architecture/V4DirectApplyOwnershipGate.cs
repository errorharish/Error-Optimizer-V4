#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Centralized authoritative-ownership gate for every V4 Core direct-apply candidate
    /// (SystemPerformanceOptimizer.ApplySingleCandidate), also consulted by V4 eligibility.
    ///
    /// Owners are never declared here: they come exclusively from GlobalOptimizationRegistry (backed by
    /// GlobalSystemSettingRegistry). This table only records each V4 candidate's own identity (target type, target and
    /// category as declared by MaximumPerformancePlanner) and every registry target its apply handler actually writes
    /// (Phase 5.3 audit). A candidate is permitted only when its declared target and every written target are either
    /// unregistered or owned by the candidate's category. Unknown candidate IDs, candidates without a declared identity
    /// and candidates with ambiguous ownership fail closed.
    /// </summary>
    public enum CandidateOwnershipClassification
    {
        Unclassified = 0,
        V4Owned,
        V4PseudoTarget,
        IntentionallyShared,
        AnotherCategoryOwned,
        Ambiguous,
        Unresolved
    }

    public static class V4DirectApplyOwnershipGate
    {
        public const string V4CoreCategory = "System Performance";

        public sealed class CandidateTarget
        {
            public string TargetType { get; init; } = string.Empty;
            public string TargetIdentifier { get; init; } = string.Empty;
            public string Category { get; init; } = V4CoreCategory;
            /// <summary>Registry or power targets the apply handler writes (audited from its source).</summary>
            public IReadOnlyList<string> WriteTargets { get; init; } = Array.Empty<string>();
            /// <summary>Explicit Phase 6.1 ownership classification for both registered and unregistered targets.</summary>
            public CandidateOwnershipClassification Classification { get; init; } = CandidateOwnershipClassification.Unclassified;
            /// <summary>Non-null when ownership cannot be resolved unambiguously; the candidate fails closed.</summary>
            public string? AmbiguousReason { get; init; }
            public bool IsResolved => AmbiguousReason == null && TargetIdentifier.Length > 0;
        }

        private static CandidateTarget Declared(
            string type,
            string target,
            string category,
            string[]? writes = null,
            string? ambiguous = null,
            CandidateOwnershipClassification classification = CandidateOwnershipClassification.V4Owned) =>
            new()
            {
                TargetType = type,
                TargetIdentifier = target,
                Category = category,
                WriteTargets = writes ?? Array.Empty<string>(),
                AmbiguousReason = ambiguous,
                Classification = ambiguous != null ? CandidateOwnershipClassification.Ambiguous : classification
            };

        private static CandidateTarget Unresolved(string reason) => new()
        {
            AmbiguousReason = reason,
            Classification = CandidateOwnershipClassification.Unresolved
        };

        private static readonly Dictionary<string, CandidateTarget> _gated = new(StringComparer.OrdinalIgnoreCase)
        {
            // Phase 5.1/5.2 identities (shared with the planner).
            ["TUNE_WIN32_PRIORITY"] = new CandidateTarget
            {
                TargetType = AdaptiveConfigurationSelector.Win32PriorityV4TargetType,
                TargetIdentifier = AdaptiveConfigurationSelector.Win32PriorityV4TargetIdentifier,
                Category = AdaptiveConfigurationSelector.Win32PriorityV4Category,
                Classification = CandidateOwnershipClassification.AnotherCategoryOwned
            },
            ["TUNE_MMCSS_RESPONSIVENESS"] = new CandidateTarget
            {
                TargetType = "KernelSetting",
                TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness",
                Classification = CandidateOwnershipClassification.AnotherCategoryOwned
            },
            ["TUNE_NETWORK_THROTTLING"] = new CandidateTarget
            {
                TargetType = "KernelSetting",
                TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex",
                Classification = CandidateOwnershipClassification.AnotherCategoryOwned
            },
            // Phase 5.3 + 6.1: every other V4 direct-apply candidate (planner identity + handler write audit + explicit ownership classification).
            ["TUNE_GPU_HAGS"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode", @"System Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_POWER_PLAN_HIGH_PERFORMANCE"] = Declared(@"PowerScheme", @"PowerScheme:HighPerformance", @"Power & Performance", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_POWER_CORE_PARKING_UNPARK"] = Declared(@"PowerScheme", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueMax", @"Power & Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueMax", @"POWER:SUB_PROCESSOR\CPMINCORES" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_POWER_PCIE_LINK_STATE"] = Declared(@"PowerScheme", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\501a4d13-42af-4429-9fd1-a8218c268e20\ee12f906-d277-404b-b6da-e5fa1a576df5\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex", @"Power & Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\501a4d13-42af-4429-9fd1-a8218c268e20\ee12f906-d277-404b-b6da-e5fa1a576df5\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_POWER_USB_SELECTIVE_SUSPEND"] = Declared(@"PowerScheme", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\2a737441-1930-4402-8d77-b2bebba308a3\48e6b7a6-50f5-4782-a5d4-53bb8f07e226\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex", @"Power & Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\2a737441-1930-4402-8d77-b2bebba308a3\48e6b7a6-50f5-4782-a5d4-53bb8f07e226\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_POWER_DISABLE_SLEEP_AC"] = Declared(@"PowerScheme", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex", @"Power & Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_SVCHOST_SPLIT_THRESHOLD"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_MEMORY_COMPRESSION_TUNING"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingCombining", @"System Performance", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_SHELL_MENU_SHOW_DELAY"] = Declared(@"UserPreference", @"HKCU\Control Panel\Desktop\MenuShowDelay", @"System Performance", writes: new[] { @"HKCU\Control Panel\Desktop\MenuShowDelay" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_VISUAL_EFFECTS_PERFORMANCE"] = Declared(@"UserPreference", @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects\VisualFXSetting", @"System Performance", writes: new[] { @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects\VisualFXSetting" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_GPU_NVIDIA_POWERMIZER"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NvCplHorizontalPageFiles\PowerMizerLevel", @"GPU Architecture", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_GPU_DWM_PRESENTATION"] = Declared(@"KernelSetting", @"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode", @"GPU Architecture", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_STORAGE_SSD_PREFETCH_DISABLE"] = Declared(@"FileSystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher", @"Storage & Filesystem", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_INPUT_ACCESSIBILITY_LOCKOUT"] = Declared(@"InputSetting", @"HKCU\Control Panel\Accessibility\StickyKeys\Flags", @"Input & Aim Precision", writes: new[] { @"HKCU\Control Panel\Accessibility\Keyboard Response\Flags", @"HKCU\Control Panel\Accessibility\StickyKeys\Flags", @"HKCU\Control Panel\Accessibility\ToggleKeys\Flags" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_WORKLOAD_CREATIVE_BOOST"] = Declared(@"WorkloadSetting", @"Workload:ProcessScheduling", @"Workload Coordination", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_WORKLOAD_CONTENTION_REDUCTION"] = Declared(@"WorkloadSetting", @"Workload:ContentionReduction", @"Workload Coordination", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_STANDBY_CACHE_PURGE"] = Declared(@"MemoryCache", @"SystemMemory:StandbyCache", @"Memory", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_REG_LARGE_SYSTEM_CACHE"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache", @"System Performance", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_REG_DISABLE_PAGING_EXEC"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive", @"System Performance", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_GPU_HYBRID_DISCRETE_PREFERENCE"] = Declared(@"UserPreference", @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", @"GPU Architecture", writes: new[] { @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\HD-Player.exe" }, classification: CandidateOwnershipClassification.IntentionallyShared),
            ["TUNE_INPUT_MARKC_LINEAR_CURVE"] = Declared(@"InputSetting", @"HKCU\Control Panel\Mouse\SmoothMouseXCurve", @"Input & Aim Precision", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_STORAGE_TRIM_ENABLE"] = Declared(@"FileSystemSetting", @"fsutil:DisableDeleteNotify", @"Storage & Filesystem", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_NET_LOW_LATENCY_ACK"] = Declared(@"NetworkStackSetting", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", @"Network & Connectivity", ambiguous: @"Writes per-interface Tcpip\Interfaces\{adapter}\TcpAckFrequency/TCPNoDelay: TcpAckFrequency is registered to Pro (global and interface default) and the same per-interface keys are also written by NetworkOptimizerEngine."),
            ["TUNE_CPU_INTEL_THREAD_DIRECTOR"] = Declared(@"CpuSetting", @"PowerCfg:IntelThreadDirector", @"CPU Architecture Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CPU_AMD_3D_VCACHE"] = Declared(@"CpuSetting", @"PowerCfg:Amd3dVcache", @"CPU Architecture Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_GPU_DXGI_FLIP_MODEL_VRR"] = Declared(@"GpuSetting", @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings", @"GPU & Display Scheduling", writes: new[] { @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings", @"HKCU\System\GameConfigStore\GameDVR_DXGIHonorFSEWindowsCompatible" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_STORAGE_DISABLE_8DOT3"] = Declared(@"FileSystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisable8dot3NameCreation", @"Storage & Filesystem", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisable8dot3NameCreation" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_STORAGE_DISABLE_LAST_ACCESS"] = Declared(@"FileSystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate", @"Storage & Filesystem", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_SYSTEM_BACKGROUND_APP_SUPPRESSION"] = Declared(@"SystemSetting", @"HKLM\SOFTWARE\Policies\Microsoft\Edge\StartupBoostEnabled", @"Background Resource Containment", writes: new[] { @"HKLM\SOFTWARE\Policies\Google\Chrome\BackgroundModeEnabled", @"HKLM\SOFTWARE\Policies\Microsoft\Edge\BackgroundModeEnabled", @"HKLM\SOFTWARE\Policies\Microsoft\Edge\StartupBoostEnabled" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_GAMING_GAME_DVR_FULL"] = Declared(@"GamingSetting", @"HKCU\System\GameConfigStore\GameDVR_Enabled", @"Gaming Performance", writes: new[] { @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR\AppCaptureEnabled", @"HKCU\System\GameConfigStore\GameDVR_Enabled", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR\AllowGameDVR" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_SYSTEM_HIGH_PRECISION_TIMER"] = Declared(@"KernelTimer", @"NtSetTimerResolution:0.5ms", @"System Responsiveness", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF"] = Declared(@"EmulatorSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff", @"Emulator Acceleration", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY"] = Declared(@"WorkloadSetting", @"CreativeSuites:HighIoPriority", @"Creative Workflow Acceleration", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_DWM_DOUBLE_BUFFER_LOW_LATENCY"] = Declared(@"DisplayCompositor", @"HKCU\Software\Microsoft\Windows\DWM\Composition", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE"] = Declared(@"StorageEngine", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE"] = Declared(@"NetworkStack", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{ActiveAdapter}\TcpAckFrequency", @"Core Optimization", ambiguous: @"Writes per-interface Tcpip\Interfaces\{adapter}\TcpAckFrequency: registered to Pro (global and interface default) and also written by NetworkOptimizerEngine."),
            ["TUNE_CORE_AUDIO_LOW_LATENCY_BUFFER_SHIELD"] = Declared(@"AudioSubsystem", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio\Scheduling Category", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio\Scheduling Category" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_PROCESS_DUPLICATE_CONVERGENCE"] = Declared(@"ProcessManagement", @"BackgroundProcesses:DuplicateInstances", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT"] = Declared(@"KernelTimer", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\GlobalTimerResolutionRequests", @"Core Optimization", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY"] = Declared(@"SystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff", @"Core Optimization", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF"] = Declared(@"MemoryCache", @"MemorySubsystem:StandbyCachePurge", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT"] = Declared(@"StorageEngine", @"StorageEngine:NvmeClusterAlignment", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST"] = Declared(@"EmulatorSetting", @"HKLM\SOFTWARE\Microsoft\DirectX\D3D12HardwareScheduling", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD"] = Declared(@"WorkloadSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalCriticalWorkerThreads", @"Core Optimization", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_NTFS_METADATA_CACHING_BOOST"] = Declared(@"FileSystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK"] = Declared(@"AudioSubsystem", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority" }, classification: CandidateOwnershipClassification.IntentionallyShared),
            ["TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY"] = Declared(@"CpuSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK"] = Declared(@"CpuSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7\Attributes", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS"] = Declared(@"DisplayCompositor", @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings", @"Core Optimization", writes: new[] { @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings" }, classification: CandidateOwnershipClassification.IntentionallyShared),
            ["TUNE_CORE_MEMORY_DIRTY_PAGE_WRITEBACK_PACING"] = Declared(@"SystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DirtyPageThresholdPercent", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_STORAGE_TRIM_REALTIME_PASS_THROUGH"] = Declared(@"StorageEngine", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\DisableDeleteNotification", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_NETWORK_UDP_GAMING_SOCKET_OPT"] = Declared(@"NetworkStack", @"HKLM\SYSTEM\CurrentControlSet\Services\Afd\Parameters\FastSendDatagramThreshold", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_AUDIO_WASAPI_BUFFER_LATENCY_LOCK"] = Declared(@"AudioSubsystem", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Audio\Affinity", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Audio\Affinity" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT"] = Declared(@"DisplayCompositor", @"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST"] = Declared(@"SystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalWorkerThreads", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_SYSMAIN_INTEL_MEMORY_STABILIZER"] = Declared(@"SystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnableSuperfetch", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnableSuperfetch" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_BG_STARTUP_DUPLICATE_SUPPRESSION"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL"] = Declared(@"SystemSetting", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance\MaintenanceDisabled", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance\MaintenanceDisabled" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN"] = Declared(@"UserPreference", @"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\GlobalUserDisabled", @"Core Optimization", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION"] = Declared(@"CpuSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DefaultProcessCpuSets", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC"] = Declared(@"PowerScheme", @"PowerScheme:PERFEPP", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_CPU_PER_CORE_LATENCY_AFFINITY_LOCK"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING"] = Declared(@"SystemSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\IoPageLockLimit", @"Core Optimization", classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_MEM_CRITICAL_HEADROOM_PAGEFILE_SAFETY"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF"] = Declared(@"MemoryCache", @"MemorySubsystem:DynamicStandbyPressureRelief", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL"] = Declared(@"DisplayCompositor", @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings", @"Core Optimization", writes: new[] { @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings" }, classification: CandidateOwnershipClassification.IntentionallyShared),
            ["TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_GPU_HYBRID_GRAPHICS_DISCRETE_DEFAULT"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION"] = Declared(@"StorageEngine", @"StorageEngine:BypassIO", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_STORAGE_WRITE_COMBINING_BUFFER_OPTIMIZE"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE"] = Declared(@"StorageEngine", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_NETWORK_RSS_QUEUE_CALIBRATION"] = Declared(@"NetworkStack", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\EnableRSS", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\EnableRSS" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION"] = Declared(@"NetworkStack", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_EMULATOR_HYPERVISOR_MEM_SHIELD"] = Declared(@"ProcessManagement", @"Emulator:HypervisorShield", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_EMULATOR_VTX_SVM_COORDINATION"] = Declared(@"EmulatorSetting", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\HypervisorPresent", @"Core Optimization", classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_GAMING_INPUT_RAW_MESSAGE_LOOP"] = Declared(@"InputSetting", @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_EMULATOR_FREEFIRE_GPU_PREFERENCE"] = Declared(@"GpuSetting", @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", @"Core Optimization", writes: new[] { @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\HD-Player.exe" }, classification: CandidateOwnershipClassification.IntentionallyShared),
            ["TUNE_CORE_EMULATOR_LOW_PING_TCP"] = Declared(@"NetworkSetting", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\TcpAckFrequency", @"Core Optimization", ambiguous: @"Delegates to the per-interface TcpAckFrequency/TCPNoDelay writer: registered to Pro (global and interface default) and also written by NetworkOptimizerEngine."),
            ["TUNE_CORE_EMULATOR_HIGH_PRIORITY_ROUTING"] = Declared(@"ProcessManagement", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions\CpuPriorityClass", @"Core Optimization", writes: new[] { @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions\CpuPriorityClass", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions\IoPriority" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_CPU_HYBRID_PCORE_ROUTING"] = Declared(@"CpuSetting", @"CpuSetting:IntelHybridPcoreRouting", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_CREATIVE_MEDIA_CACHE_IO_PRIORITY"] = Unresolved("No planner candidate declares this candidate's target identity; it is reachable only through direct apply."),
            ["TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION"] = Declared(@"CpuSetting", @"CpuSetting:CooperativeExportScheduling", @"Core Optimization", classification: CandidateOwnershipClassification.V4PseudoTarget),
            ["TUNE_CORE_VISUAL_WINDOW_ANIMATIONS"] = Declared(@"UserPreference", @"HKCU\Control Panel\Desktop\WindowMetrics\MinAnimate", @"System Performance", writes: new[] { @"HKCU\Control Panel\Desktop\WindowMetrics\MinAnimate", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\ListviewAlphaSelect", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarAnimations", @"HKCU\Software\Microsoft\Windows\DWM\EnableAeroPeek" }, classification: CandidateOwnershipClassification.AnotherCategoryOwned),
            ["TUNE_CORE_KERNEL_NONSERIAL_TIMERS"] = Declared(@"KernelSetting", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\SerializeTimerExpiration", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\SerializeTimerExpiration" }, classification: CandidateOwnershipClassification.V4Owned),
            ["TUNE_CORE_NET_POWER_SAVING_DISABLE"] = Declared(@"NetworkStack", @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}", @"Core Optimization", writes: new[] { @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0000\PnPCapabilities" }, classification: CandidateOwnershipClassification.V4Owned),
        };

        public static IReadOnlyDictionary<string, CandidateTarget> GatedCandidates => _gated;

        public static CandidateTarget Identity(string candidateId) => _gated[candidateId];

        /// <summary>True for candidates executed through SystemPerformanceOptimizer.ApplySingleCandidate.</summary>
        public static bool IsDirectApplyCandidate(string? candidateId) =>
            !string.IsNullOrWhiteSpace(candidateId) && _gated.ContainsKey(candidateId.Trim());

        /// <summary>True when the candidate's declared and written targets are all unregistered or owned by its category.</summary>
        public static bool IsPermitted(string candidateId, out string canonicalTarget, out string owner) =>
            IsPermitted(candidateId, out canonicalTarget, out owner, out _);

        /// <summary>Performs no target read or write: identity and ownership-registry lookups only.</summary>
        public static bool IsPermitted(string candidateId, out string canonicalTarget, out string owner, out string reason)
        {
            canonicalTarget = string.Empty;
            owner = string.Empty;
            if (string.IsNullOrWhiteSpace(candidateId) || !_gated.TryGetValue(candidateId.Trim(), out var t))
            {
                reason = $"Candidate '{candidateId}' has no declared ownership identity; failing closed.";
                return false;
            }

            if (t.TargetIdentifier.Length > 0)
            {
                canonicalTarget = GlobalOptimizationRegistry.NormalizeTarget(t.TargetType, t.TargetIdentifier);
                owner = GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canonicalTarget);
            }
            if (!t.IsResolved)
            {
                reason = $"Ownership is unresolved or ambiguous: {t.AmbiguousReason}";
                return false;
            }

            if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canonicalTarget, t.Category))
            {
                reason = $"Target is authoritatively owned by '{owner}'.";
                return false;
            }

            bool allTargetsUnregistered = string.IsNullOrEmpty(owner);
            foreach (var w in t.WriteTargets)
            {
                string can = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", w);
                string writeOwner = GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(can);
                if (!string.IsNullOrEmpty(writeOwner)) allTargetsUnregistered = false;
                if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(can, t.Category))
                {
                    canonicalTarget = can;
                    owner = writeOwner;
                    reason = $"Handler also writes '{can}', which is authoritatively owned by '{owner}'.";
                    return false;
                }
            }

            // Fail closed on unregistered targets that do not carry an explicit V4 ownership / pseudo-target classification.
            if (allTargetsUnregistered &&
                t.Classification is not (CandidateOwnershipClassification.V4Owned
                    or CandidateOwnershipClassification.V4PseudoTarget
                    or CandidateOwnershipClassification.IntentionallyShared))
            {
                reason = $"Target '{canonicalTarget}' is unregistered and has non-authoritative classification '{t.Classification}'; failing closed.";
                return false;
            }

            reason = string.Empty;
            return true;
        }
    }
}
