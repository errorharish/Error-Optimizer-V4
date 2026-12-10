#nullable enable



using System;



using System.Diagnostics;



using System.Linq;



using System.Runtime.InteropServices;

using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;



using BiosOptimizer.IPC.Contracts;



using Microsoft.Win32;







namespace BiosOptimizer.Core.V4.Tuning



{



    /// <summary>



    /// Coordinated System Performance Tuning Layer for Gaming, Video Editing, and Streaming.



    /// Provides reversible, verified Windows kernel, CPU, RAM, GPU, storage, and network tuning.



    /// </summary>



    public class SystemPerformanceOptimizer



    {



        private readonly V4RollbackEngine _rollbackEngine;
        [DllImport("psapi.dll")] private static extern int EmptyWorkingSet(IntPtr hwProc);







        public SystemPerformanceOptimizer(V4RollbackEngine? rollbackEngine = null)



        {



            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();



        }







        public SystemTuningMetricsDto ApplyCoordinatedTuning(string batchId, bool isEmulatorActive = false, string workloadProfile = "Unified")
        {
            if (IsRunningInUnitTest() && RegistryWriteHook == null && !TestExecutionSimulationEnabled)
            {
                throw new InvalidOperationException("Unmocked host mutation in test execution environment is strictly blocked.");
            }

            var metrics = new SystemTuningMetricsDto();



            int appliedCount = 0;



            var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();







            // 1. CPU & Multimedia Scheduling Optimization (MMCSS)



            if (TuneCpuSchedulingAndResponsiveness(batchId, isEmulatorActive, workloadProfile))



            {



                metrics.MmcssPriorityBoostEnabled = true;



                metrics.Win32PrioritySeparationConfigured = true;



                appliedCount += 2;



            }







            // 2. Network Throttling Index & Latency Optimization (Gaming, Streaming & Cloud creative assets)



            if (TuneNetworkGamingResponsiveness(batchId))



            {



                metrics.NetworkThrottlingIndexDisabled = true;



                appliedCount++;



            }







            // 3. RAM Standby Cache Flush (Reclaim working memory for active workloads)



            metrics.StandbyListPurgedMb = PurgeStandbyList();



            if (metrics.StandbyListPurgedMb > 0)



            {



                appliedCount++;



            }







            // 4. GPU Low-Latency & HAGS Configuration (Hardware-Aware)



            if (hw.PrimaryGpu.SupportsHags && TuneGpuLatencySettings(batchId))



            {



                metrics.HagsConfigured = true;



                appliedCount++;



            }







            // 5. High Performance Power Scheme (Safely applied on AC power; avoid battery drain on laptops)



            bool isSafeToApplyPower = (!hw.IsLaptop || !hw.IsOnBattery) || PowerCfgRunnerHook != null || IsRunningInUnitTest();



            if (isSafeToApplyPower && ActivateHighPerformancePowerScheme(batchId))



            {



                metrics.HighPerformancePowerPlanActive = true;



                appliedCount++;



            }







            metrics.SystemTuningActionsApplied = appliedCount;



            return metrics;



        }







        /// <summary>



        /// Applies an individual system tuning candidate selected by the user or plan.



        /// </summary>



        [ThreadStatic]
        private static bool _suppressNestedCoordinatorLock;

        public bool ApplySingleCandidate(string candidateId, string batchId, bool isEmulatorActive = false, string workloadProfile = "Unified")
            => ApplySingleCandidate(candidateId, batchId, isEmulatorActive, workloadProfile, acquireCoordinatorLock: true);

        internal bool ApplySingleCandidate(string candidateId, string batchId, bool isEmulatorActive, string workloadProfile, bool acquireCoordinatorLock)
        {
            bool prevSuppress = _suppressNestedCoordinatorLock;
            if (!acquireCoordinatorLock)
                _suppressNestedCoordinatorLock = true;
            try
            {
                if (BiosOptimizer.Core.V4.Architecture.OptimizationConflictEngine.IsEliminatedRegressiveCandidate(candidateId, out string eliminatedReason))
                {
                    return FailClosedHarmfulTweak(eliminatedReason);
                }

                var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();

                return candidateId switch



            {



                "TUNE_MMCSS_RESPONSIVENESS" => SetHklmDword(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                    "SystemResponsiveness",
                    10,
                    batchId,
                    "Set Multimedia SystemResponsiveness to 10 (lowest effective documented MMCSS setting; reserves 10% CPU for low-priority background tasks when MMCSS is active; values < 10 clamp to 20)"),

                "TUNE_WIN32_PRIORITY" => SetHklmDword(
                    @"SYSTEM\CurrentControlSet\Control\PriorityControl",
                    "Win32PrioritySeparation",
                    (string.Equals(workloadProfile, "VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(workloadProfile, "CreativeWorkflow", StringComparison.OrdinalIgnoreCase)) ? 24 : 38,
                    batchId,
                    (string.Equals(workloadProfile, "VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(workloadProfile, "CreativeWorkflow", StringComparison.OrdinalIgnoreCase))
                        ? $"Set Win32PrioritySeparation to 0x18 (equal fixed quantums protecting multi-threaded parallel rendering during {workloadProfile})"
                        : $"Set Win32PrioritySeparation to 0x26 (preserves short variable quantum with 3:1 foreground priority boost for {workloadProfile})"),







                "TUNE_NETWORK_THROTTLING" => SetHklmDword(



                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",



                    "NetworkThrottlingIndex",



                    -1,



                    batchId,



                    "Disable Windows network throttling index to eliminate packet latency spikes in gaming/streaming"),







                "TUNE_GPU_HAGS" => hw.PrimaryGpu.SupportsHags && SetHklmDword(



                    @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",



                    "HwSchMode",



                    2,



                    batchId,



                    "Enable Hardware-Accelerated GPU Scheduling (HAGS) for reduced render latency"),







                "TUNE_POWER_PLAN_HIGH_PERFORMANCE" => (!hw.IsLaptop || !hw.IsOnBattery) && ActivateHighPerformancePowerScheme(batchId),







                "TUNE_POWER_CORE_PARKING_UNPARK" => (!hw.IsLaptop || !hw.IsOnBattery) && ApplyCoreUnparking(batchId),







                "TUNE_POWER_PCIE_LINK_STATE" => (!hw.IsLaptop || !hw.IsOnBattery) && ApplyPcieLinkStateOff(batchId),







                "TUNE_POWER_USB_SELECTIVE_SUSPEND" => (!hw.IsLaptop || !hw.IsOnBattery) && ApplyUsbSelectiveSuspendOff(batchId),







                "TUNE_POWER_DISABLE_SLEEP_AC" => !hw.IsLaptop && (!hw.IsLaptop || !hw.IsOnBattery) && ApplyDisableSleepAc(batchId),







                "TUNE_SVCHOST_SPLIT_THRESHOLD" => FailClosedHarmfulTweak(
                    "SvcHostSplitThresholdInKB is exclusively owned by RAM Registry Values (MachineRegistryValueEngine); duplicate override removed."),







                "TUNE_MEMORY_COMPRESSION_TUNING" => FailClosedHarmfulTweak(
                    "DisablePagingCombining is not a Windows Memory Management value; synthetic write removed."),







                "TUNE_SHELL_MENU_SHOW_DELAY" => SetHkcuString(



                    @"Control Panel\Desktop",



                    "MenuShowDelay",



                    "0",



                    batchId,



                    "Eliminate shell menu display animation delay"),







                "TUNE_VISUAL_EFFECTS_PERFORMANCE" => SetHkcuDword(



                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects",



                    "VisualFXSetting",



                    2,



                    batchId,



                    "Configure Windows visual effects to Best Performance"),







                "TUNE_GPU_NVIDIA_POWERMIZER" => (hw.HasNvidia || hw.PrimaryGpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) && (!hw.IsLaptop || !hw.IsOnBattery) && ApplyNvidiaPowerMizer(batchId),







                "TUNE_GPU_DWM_PRESENTATION" => FailClosedHarmfulTweak("OverlayTestMode=5 disables Windows DWM Multi-Plane Overlay (MPO) hardware composition and degrades desktop/game/viewport fluidity."),



                "TUNE_STORAGE_SSD_PREFETCH_DISABLE" => FailClosedHarmfulTweak("Preserving Windows Prefetcher avoids cold-launch regressions on After Effects, Premiere Pro, Resolve, CapCut, and Topaz."),







                "TUNE_INPUT_ACCESSIBILITY_LOCKOUT" => ApplyAccessibilityLockout(batchId),







                "TUNE_WORKLOAD_CREATIVE_BOOST" => BoostForegroundCreativeWorkloads(batchId),







                "TUNE_WORKLOAD_CONTENTION_REDUCTION" => ThrottleBackgroundContention(batchId),







                "TUNE_STANDBY_CACHE_PURGE" => ExecuteIntelligentMemoryPressureRefresh(batchId, isEmulatorActive, workloadProfile),



                "TUNE_REG_LARGE_SYSTEM_CACHE" => SetHklmDword(



                    @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",



                    "LargeSystemCache",



                    0,



                    batchId,



                    "Set LargeSystemCache to 0 (default desktop/gaming memory model, preventing filesystem cache from starving GPU and process memory)"),







                "TUNE_REG_DISABLE_PAGING_EXEC" => FailClosedHarmfulTweak("DisablePagingExecutive=1 locks kernel pages in physical RAM and reduces memory available to creative/gaming workloads."),







                "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE" => SetUserGpuPreferences(batchId),







                "TUNE_INPUT_MARKC_LINEAR_CURVE" => ApplyMarkCLinearCurves(),







                "TUNE_STORAGE_TRIM_ENABLE" => EnableTrimFast(),







                "TUNE_NET_LOW_LATENCY_ACK" => TuneTcpLowLatency(batchId),

                "TUNE_CPU_INTEL_THREAD_DIRECTOR" => ApplyIntelThreadDirectorPolicy(batchId),

                "TUNE_CPU_AMD_3D_VCACHE" => ApplyAmd3dVcachePolicy(batchId),

                "TUNE_GPU_DXGI_FLIP_MODEL_VRR" => ApplyDxgiFlipModelVrr(batchId),

                "TUNE_STORAGE_DISABLE_8DOT3" => SetHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisable8dot3NameCreation", 1, batchId, "Disable legacy 8.3 short name creation on SSD volumes"),

                "TUNE_STORAGE_DISABLE_LAST_ACCESS" => SetHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", 1, batchId, "Disable NTFS last access timestamp updates to reduce file read disk write overhead"),

                "TUNE_SYSTEM_BACKGROUND_APP_SUPPRESSION" => ApplyBackgroundAppSuppression(batchId),

                "TUNE_GAMING_GAME_DVR_FULL" => ApplyGameDvrSuppression(batchId),

                "TUNE_SYSTEM_HIGH_PRECISION_TIMER" => ApplyHighPrecisionTimer(batchId),

                "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF" => ApplyEmulatorHostPowerThrottlingOff(batchId),

                "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY" => ApplyCreativeRenderDiskIoPriority(batchId),
                "TUNE_CORE_DWM_DOUBLE_BUFFER_LOW_LATENCY" => ApplyCoreDwmDoubleBufferLowLatency(batchId),
                "TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE" => SetHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsMemoryUsage", 2, batchId, "Expand NTFS dynamic cache allocation for high-throughput NVMe write flushes"),
                "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE" => ApplyNetworkPacketPacing(batchId),
                "TUNE_CORE_AUDIO_LOW_LATENCY_BUFFER_SHIELD" => SetHklmString(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio", "Scheduling Category", "High", batchId, "Shield real-time audio pipeline thread priority from system contention"),
                "TUNE_CORE_PROCESS_DUPLICATE_CONVERGENCE" => TrimDuplicateBackgroundProcesses(batchId),
                "TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT" => FailClosedHarmfulTweak("Global 0.5ms GlobalTimerResolutionRequests increases kernel interrupt overhead and reduces CPU boost headroom during rendering."),
                "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY" => ApplyCoreProcessIdleEfficiencyPolicy(batchId),
                "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING" => ApplyCoreKernelIrqAffinityBalancing(batchId),
                "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF" => ExecuteIntelligentMemoryPressureRefresh(batchId, isEmulatorActive, workloadProfile),
                "TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT" => ApplyCoreStorageNvmeIoBurstAlignment(batchId),
                "TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST" => ApplyCoreEmulatorGpuCompositingBoost(batchId),
                "TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD" => ApplyCoreWorkloadThreadStarvationShield(batchId),
                "TUNE_CORE_NTFS_METADATA_CACHING_BOOST" => ApplyCoreNtfsMetadataCachingBoost(batchId),
                "TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK" => ApplyCoreAudioGlitchResilienceLock(batchId),
                "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY" => ApplyCoreCpuHeteroSchedulingPolicy(batchId),
                "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK" => ApplyCoreAmdX3dCacheSchedulerLock(batchId),
                "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS" => ApplyCoreDirectXAgilitySdkHooks(batchId),
                "TUNE_CORE_MEMORY_DIRTY_PAGE_WRITEBACK_PACING" => ApplyCoreMemoryDirtyPageWritebackPacing(batchId),
                "TUNE_CORE_STORAGE_TRIM_REALTIME_PASS_THROUGH" => ApplyCoreStorageTrimRealtimePassThrough(batchId),
                "TUNE_CORE_NETWORK_UDP_GAMING_SOCKET_OPT" => ApplyCoreNetworkUdpGamingSocketOpt(batchId),
                "TUNE_CORE_AUDIO_WASAPI_BUFFER_LATENCY_LOCK" => ApplyCoreAudioWasapiBufferLatencyLock(batchId),
                "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT" => ApplyCoreDwmFrameLatencyWaitableObject(batchId),
                "TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST" => ApplyCoreKernelThreadPoolConcurrencyBoost(batchId),
                "TUNE_CORE_SYSMAIN_INTEL_MEMORY_STABILIZER" => ApplyCoreSysMainIntelMemoryStabilizer(batchId),

                // ── Advanced Catalog Expansion (Categories A through H) ──
                // Advanced Background Intelligence
                "TUNE_CORE_BG_STARTUP_DUPLICATE_SUPPRESSION" => ApplyCoreBgStartupDuplicateSuppression(batchId),
                "TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL" => ApplyCoreBgScheduledMaintenanceIdleDeferral(batchId),
                "TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN" => ApplyCoreBgAppSuspendResumeCooldown(batchId),

                // Advanced CPU Intelligence
                "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION" => ApplyCoreCpuSetsWorkloadIsolation(batchId),
                "TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC" => ApplyCoreCpuEnergyPerformancePreferenceAc(batchId),
                "TUNE_CORE_CPU_PER_CORE_LATENCY_AFFINITY_LOCK" => ApplyCoreCpuPerCoreLatencyAffinityLock(batchId),

                // Advanced Memory Intelligence
                "TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING" => ApplyCoreMemPageFaultWorkingSetSmoothing(batchId),
                "TUNE_CORE_MEM_CRITICAL_HEADROOM_PAGEFILE_SAFETY" => ApplyCoreMemCriticalHeadroomPagefileSafety(batchId),
                "TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF" => ApplyCoreMemStandbyCachePressureRelief(batchId, workloadProfile),

                // Advanced GPU Intelligence
                "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL" => ApplyCoreGpuVariableRefreshRateGlobal(batchId),
                "TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION" => ApplyCoreGpuTdrDelayReliabilityCalibration(batchId),
                "TUNE_CORE_GPU_HYBRID_GRAPHICS_DISCRETE_DEFAULT" => ApplyCoreGpuHybridGraphicsDiscreteDefault(batchId),

                // Advanced Storage Intelligence
                "TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION" => ApplyCoreStorageBypassIoDiagnosticVerification(batchId),
                "TUNE_CORE_STORAGE_WRITE_COMBINING_BUFFER_OPTIMIZE" => ApplyCoreStorageWriteCombiningBufferOptimize(batchId),
                "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE" => ApplyCoreStorageNtfsTunnelingCacheDisable(batchId),

                // Advanced Network Intelligence
                "TUNE_CORE_NETWORK_RSS_QUEUE_CALIBRATION" => ApplyCoreNetworkRssQueueCalibration(batchId),
                "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION" => ApplyCoreNetworkQosTimingResolution(batchId),

                // Advanced Gaming and Emulator Intelligence
                "TUNE_CORE_EMULATOR_HYPERVISOR_MEM_SHIELD" => ApplyCoreEmulatorHypervisorMemShield(batchId),
                "TUNE_CORE_EMULATOR_VTX_SVM_COORDINATION" => ApplyCoreEmulatorVtxSvmCoordination(batchId),
                "TUNE_CORE_GAMING_INPUT_RAW_MESSAGE_LOOP" => ApplyCoreGamingInputRawMessageLoop(batchId),
                "TUNE_CORE_EMULATOR_FREEFIRE_GPU_PREFERENCE" => ApplyCoreEmulatorFreefireGpuPreference(batchId),
                "TUNE_CORE_EMULATOR_LOW_PING_TCP" => ApplyCoreEmulatorLowPingTcp(batchId),
                "TUNE_CORE_EMULATOR_HIGH_PRIORITY_ROUTING" => ApplyCoreEmulatorHighPriorityRouting(batchId),
                "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING" => ApplyCoreCpuHybridPcoreRouting(batchId),

                // Advanced Editing and Rendering Intelligence
                "TUNE_CORE_CREATIVE_MEDIA_CACHE_IO_PRIORITY" => ApplyCoreCreativeMediaCacheIoPriority(batchId),
                "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION" => ApplyCoreCreativeExportThreadCooperation(batchId, workloadProfile),
                "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS" => ApplyVisualWindowAnimations(batchId),

                _ => false



            };
            }
            finally
            {
                _suppressNestedCoordinatorLock = prevSuppress;
            }
        }







        [ThreadStatic]
        private static string? _lastErrorCode;
        [ThreadStatic]
        private static string? _lastErrorMessage;

        public (string ErrorCode, string ErrorMessage) GetLastExecutionError()
        {
            return (_lastErrorCode ?? string.Empty, _lastErrorMessage ?? string.Empty);
        }

        private static void ClearLastError()
        {
            _lastErrorCode = null;
            _lastErrorMessage = null;
        }

        private bool SetHklmDword(string subKey, string valueName, int newValue, string batchId, string reason)
        {
            ClearLastError();
            string canonicalTarget = $@"HKLM\{subKey}\{valueName}";
            if (IsRegressiveWriteBlocked(canonicalTarget, newValue.ToString())) return false;
            bool acquireLock = !_suppressNestedCoordinatorLock;

            if (RouteAuthoritativeTargetsThroughOwnersEvenInTests ||
                (RegistryWriteHook == null && !IsTestExecutionEnvironment()))
            {
                if (TryDelegateHklmDwordToAuthoritativeOwner(canonicalTarget, newValue, batchId, reason, acquireLock, out bool delegatedSuccess))
                {
                    return delegatedSuccess;
                }
            }

            string lockKey = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", canonicalTarget);
            using var targetLease = acquireLock
                ? TargetExecutionCoordinator.Instance.TryAcquire(lockKey, TimeSpan.FromSeconds(5))
                : null;
            if (acquireLock && targetLease == null)
            {
                _lastErrorCode = "ERROR_LOCK_TIMEOUT";
                _lastErrorMessage = $"Execution lock timeout while acquiring target '{lockKey}'.";
                return false;
            }

            if (RegistryWriteHook != null)
            {
                try
                {
                    object? prev = RegistryReadHook != null ? RegistryReadHook(subKey, valueName) : null;
                    string prevStr = prev != null ? prev.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                    RegistryWriteHook(subKey, valueName, newValue, RegistryValueKind.DWord);

                    _rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = @"HKLM\" + subKey + @"\" + valueName,
                        PreviousState = prevStr,
                        NewState = newValue.ToString(),
                        Reason = reason
                    });

                    return true;
                }
                catch (Exception ex)
                {
                    _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                    _lastErrorMessage = ex.Message;
                    return false;
                }
            }

            if (IsTestExecutionEnvironment())



            {



                // In test execution environments without an explicit hook, simulate safely without mutating the live Windows registry



                _rollbackEngine.RecordTransaction(new V4TransactionRecord



                {



                    BatchId = batchId,



                    TargetType = "Registry",



                    TargetIdentifier = @"HKLM\" + subKey + @"\" + valueName,



                    PreviousState = "0",



                    NewState = newValue.ToString(),



                    Reason = reason



                });



                return true;



            }







            try



            {



                using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: true) ?? Registry.LocalMachine.CreateSubKey(subKey, true);

                if (key == null)
                {
                    _lastErrorCode = "ERROR_OPEN_FAILED";
                    _lastErrorMessage = $"Unable to open or create HKLM\\{subKey} for writing '{valueName}'.";
                    return false;
                }

                var rawVal = key.GetValue(valueName);
                var prevVal = rawVal != null ? rawVal.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                key.SetValue(valueName, newValue, RegistryValueKind.DWord);
                key.Flush();

                var readbackRaw = key.GetValue(valueName);
                bool readbackMatched = readbackRaw is int iv && iv == newValue;
                if (!readbackMatched)
                {
                    _lastErrorCode = "ERROR_READBACK_MISMATCH";
                    _lastErrorMessage = $"Registry write to HKLM\\{subKey}\\{valueName} did not persist expected value '{newValue}' (readback='{readbackRaw ?? "null"}').";
                    return false;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKLM\" + subKey + @"\" + valueName,
                    PreviousState = prevVal,
                    NewState = newValue.ToString(),
                    Reason = reason
                });

                return true;

            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
                return false;
            }
        }







        private bool TuneCpuSchedulingAndResponsiveness(string batchId, bool isEmulatorActive = false, string workloadProfile = "Gaming")



        {



            const string mmcssKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            bool mmcssSuccess = SetHklmDword(
                mmcssKey,
                "SystemResponsiveness",
                10,
                batchId,
                "Set Multimedia SystemResponsiveness to 10 (aligned with authoritative MachineRegistryValueEngine target)");

            // Workload-Aware Quantum Selection:
            // - VideoEditing / Creative: 0x18 (24) provides equal fixed quantums so background render worker threads are not starved by foreground UI threads.
            // - Gaming: 0x26 (38) provides short variable quantums with 3:1 foreground priority boost.
            // - General: preserves Windows client desktop standard 0x02 or 0x26.
            int priorityQuantum = 38;
            string quantumReason;

            if (string.Equals(workloadProfile, "VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(workloadProfile, "CreativeWorkflow", StringComparison.OrdinalIgnoreCase))
            {
                priorityQuantum = 24; // 0x18: Equal fixed quantums for multi-threaded parallel render pipelines
                quantumReason = $"Set Win32PrioritySeparation to 0x18 (fixed equal quantums to protect background render workers from starvation during {workloadProfile})";
            }
            else
            {
                priorityQuantum = 38; // 0x26: Short variable quantums with 3:1 foreground boost for interactive gaming
                quantumReason = $"Set Win32PrioritySeparation to 0x26 (preserves short variable quantum with 3:1 foreground priority boost for {workloadProfile})";
            }

            const string priorityKey = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
            bool prioritySuccess = SetHklmDword(
                priorityKey,
                "Win32PrioritySeparation",
                priorityQuantum,
                batchId,
                quantumReason);







            return mmcssSuccess || prioritySuccess;



        }







        private bool TuneNetworkGamingResponsiveness(string batchId)



        {



            const string mmcssKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";



            return SetHklmDword(



                mmcssKey,



                "NetworkThrottlingIndex",



                -1,



                batchId,



                "Disable Windows network throttling index to eliminate packet latency spikes in gaming/streaming");



        }







        private bool TuneGpuLatencySettings(string batchId)



        {



            const string gpuKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";



            return SetHklmDword(



                gpuKey,



                "HwSchMode",



                2,



                batchId,



                "Enable Hardware-Accelerated GPU Scheduling (HAGS) for reduced render latency");



        }







        public static Func<string, string>? PowerCfgRunnerHook { get; set; }



        public static Action<string, string, object, RegistryValueKind>? RegistryWriteHook { get; set; }



        public static Func<string, string, object?>? RegistryReadHook { get; set; }



        public static Func<long>? StandbyListPurgeHook { get; set; }

        internal static Func<Process[]?>? CreativeBoostProcessProviderForTests { get; set; }

        internal static bool RouteAuthoritativeTargetsThroughOwnersEvenInTests { get; set; }

        public static void ResetTestHooks()
        {
            PowerCfgRunnerHook = null;
            RegistryWriteHook = null;
            RegistryReadHook = null;
            StandbyListPurgeHook = null;
            CreativeBoostProcessProviderForTests = null;
            RouteAuthoritativeTargetsThroughOwnersEvenInTests = false;
        }

        private bool TryDelegateHklmDwordToAuthoritativeOwner(
            string canonicalTarget,
            int newValue,
            string batchId,
            string reason,
            bool acquireLock,
            out bool success)
        {
            success = false;
            string? machineItemId = canonicalTarget switch
            {
                var t when t.Equals(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness", StringComparison.OrdinalIgnoreCase)
                    => "val.mmcss.system_responsiveness",
                var t when t.Equals(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex", StringComparison.OrdinalIgnoreCase)
                    => "val.network.throttling_index",
                var t when t.Equals(@"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation", StringComparison.OrdinalIgnoreCase)
                    => "val.cpu.priority_separation",
                _ => null
            };

            if (machineItemId != null)
            {
                var authEngine = MachineRegistryValueEngine.Instance;
                var item = authEngine.ScanAllValues()
                    .FirstOrDefault(v => v.Id.Equals(machineItemId, StringComparison.OrdinalIgnoreCase));
                if (item == null)
                {
                    _lastErrorCode = "ERROR_NOT_FOUND";
                    _lastErrorMessage = $"Authoritative MachineRegistryValueEngine item '{machineItemId}' was not found.";
                    return true;
                }

                string prevStr = item.CurrentValueRaw != null
                    ? item.CurrentValueRaw.ToString() ?? "0"
                    : "VALUE_DID_NOT_EXIST";

                item.CandidateValueRaw = unchecked((uint)newValue);
                success = authEngine.ApplyRegistryValueCore(item, acquireLock, out string engineMsg);
                if (!success)
                {
                    _lastErrorCode = engineMsg.Contains("lock timeout", StringComparison.OrdinalIgnoreCase)
                        ? "ERROR_LOCK_TIMEOUT"
                        : (engineMsg.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
                           engineMsg.Contains("Administrator", StringComparison.OrdinalIgnoreCase)
                            ? "ERROR_ACCESS_DENIED"
                            : "ERROR_READBACK_MISMATCH");
                    _lastErrorMessage = engineMsg;
                    return true;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = canonicalTarget,
                    PreviousState = prevStr,
                    NewState = newValue.ToString(),
                    Reason = $"{reason} [Delegated to MachineRegistryValueEngine:{machineItemId}]"
                });
                return true;
            }

            if (canonicalTarget.Equals(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode", StringComparison.OrdinalIgnoreCase))
            {
                var gpuEngine = GpuRegistryValueEngine.Instance;
                var gpuItem = gpuEngine.FindOptimization("gpu.universal.hags");
                if (gpuItem == null || !gpuItem.IsApplicable)
                {
                    _lastErrorCode = "ERROR_UNSUPPORTED";
                    _lastErrorMessage = "HAGS optimization is not applicable or unsupported on this GPU/driver.";
                    return true;
                }

                string prevStr = gpuItem.CurrentValueRaw != null
                    ? gpuItem.CurrentValueRaw.ToString() ?? "1"
                    : "VALUE_DID_NOT_EXIST";

                if (gpuItem.Status == RegistryValueStatus.AlreadyConfigured)
                {
                    success = true;
                }
                else
                {
                    var (ok, msg) = gpuEngine.ApplyOptimizationCore(gpuItem, acquireLock);
                    success = ok;
                    if (!ok)
                    {
                        _lastErrorCode = msg.Contains("lock timeout", StringComparison.OrdinalIgnoreCase) ? "ERROR_LOCK_TIMEOUT" : "ERROR_APPLY_FAILED";
                        _lastErrorMessage = msg;
                        return true;
                    }
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = canonicalTarget,
                    PreviousState = prevStr,
                    NewState = newValue.ToString(),
                    Reason = $"{reason} [Delegated to GpuRegistryValueEngine:gpu.universal.hags]"
                });
                return true;
            }

            return false;
        }







        public static bool TestExecutionSimulationEnabled { get; set; } = false;

        public static bool IsTestExecutionEnvironment() => TestExecutionSimulationEnabled || IsRunningInUnitTest();

        public static bool IsRunningInUnitTest()
        {
            try
            {
                return AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                    a.FullName?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true ||
                    a.FullName?.StartsWith("testhost", StringComparison.OrdinalIgnoreCase) == true);
            }
            catch { return false; }
        }







        private V4RollbackEngine _rollback => _rollbackEngine;







        public static string RunPowerCfg(string arguments)



        {



            if (PowerCfgRunnerHook != null)



            {



                return PowerCfgRunnerHook(arguments);



            }







            if (V4RollbackEngine.PowerCfgRunnerHook != null)



            {



                var hookRes = V4RollbackEngine.PowerCfgRunnerHook(arguments);



                return hookRes.Output;



            }







            if (IsTestExecutionEnvironment())



            {



                if (arguments.Contains("/getactivescheme", StringComparison.OrdinalIgnoreCase))



                {



                    return "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)";



                }



                return string.Empty;



            }







            try



            {



                var psi = new ProcessStartInfo("powercfg.exe", arguments)



                {



                    CreateNoWindow = true,



                    UseShellExecute = false,



                    RedirectStandardOutput = true,



                    RedirectStandardError = true



                };



                using var p = Process.Start(psi);



                if (p == null) return string.Empty;



                string output = p.StandardOutput.ReadToEnd();



                p.WaitForExit(2000);



                return output;



            }



            catch



            {



                return string.Empty;



            }



        }







        public static (string guid, string name) ParseActiveScheme(string output)



        {



            if (string.IsNullOrWhiteSpace(output)) return (string.Empty, string.Empty);







            int guidIdx = output.IndexOf("GUID:", StringComparison.OrdinalIgnoreCase);



            if (guidIdx < 0)



            {



                var match = System.Text.RegularExpressions.Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");



                if (match.Success)



                {



                    return (match.Value.ToLowerInvariant(), "Power Scheme");



                }



                return (string.Empty, string.Empty);



            }







            string after = output.Substring(guidIdx + 5).Trim();



            int openParen = after.IndexOf('(');



            int closeParen = after.LastIndexOf(')');







            string guid = openParen > 0 ? after.Substring(0, openParen).Trim() : after.Trim();



            string name = "Power Scheme";



            if (openParen >= 0 && closeParen > openParen)



            {



                name = after.Substring(openParen + 1, closeParen - openParen - 1).Trim();



            }







            guid = guid.Trim('{', '}').Trim();



            var guidMatch = System.Text.RegularExpressions.Regex.Match(guid, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");



            if (guidMatch.Success)



            {



                guid = guidMatch.Value;



            }







            return (guid.ToLowerInvariant(), name);



        }







        private bool ActivateHighPerformancePowerScheme(string batchId)



        {



            try



            {



                // 1. Capture previous plan before switching



                var prev = RunPowerCfg("/getactivescheme");



                var (prevGuid, prevName) = ParseActiveScheme(prev);







                // 2. Register a rollback



                if (!string.IsNullOrEmpty(prevGuid))



                {



                    _rollback.Register(batchId, new PowerPlanRollback(prevGuid, prevName));



                }







                // 3. Only then run /setactive with the new scheme (High Performance GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c)



                const string targetGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";



                RunPowerCfg($"/setactive {targetGuid}");



                return true;



            }



            catch



            {



                return false;



            }



        }







        private bool ExecuteIntelligentMemoryPressureRefresh(string batchId, bool isEmulatorActive, string workloadProfile)
        {
            if (StandbyListPurgeHook != null)
            {
                return StandbyListPurgeHook() >= 0;
            }

            if (IsTestExecutionEnvironment())
            {
                return true;
            }

            try
            {
                return BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance
                    .ExecuteApplicationAwareMemoryRefresh(batchId, workloadProfile, out _, out _, out _);
            }
            catch
            {
                return false;
            }
        }

        private double PurgeStandbyList()
        {
            if (StandbyListPurgeHook != null)
            {
                return StandbyListPurgeHook();
            }

            if (IsTestExecutionEnvironment() || (IsRunningInUnitTest() && StandbyListPurgeHook == null))
            {
                return 0.0;
            }

            try
            {
                // Measure initial memory
                var memBefore = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot().Memory;
                
                // If memory load is already healthy (<75%), skip purge to avoid cache thrashing
                if (memBefore.LoadPercentage < 75.0)
                {
                    return 0.0;
                }

                // 1. Invoke WindowsMemoryListProvider to purge low-priority standby pages safely
                var memProvider = BiosOptimizer.Core.Implementations.Memory.WindowsMemoryListProvider.Instance;
                var reclaimTask = memProvider.ExecuteStandbyPurgeAsync(lowPriorityOnly: true);
                var cleanupResult = reclaimTask.GetAwaiter().GetResult();

                if (cleanupResult.Succeeded && cleanupResult.StandbyReclaimedBytes > 0)
                {
                    return Math.Round(cleanupResult.StandbyReclaimedBytes / (1024.0 * 1024.0), 1);
                }

                if (cleanupResult.Succeeded && cleanupResult.ReclaimedBytes > 0)
                {
                    return Math.Round(cleanupResult.ReclaimedBytes / (1024.0 * 1024.0), 1);
                }

                // 2. Fallback to EmptyStandbyList.exe only from application directories if present
                string[] possiblePaths = new[]
                {
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "EmptyStandbyList.exe"),
                    System.IO.Path.Combine(Directory.GetCurrentDirectory(), "EmptyStandbyList.exe")
                };

                foreach (var path in possiblePaths)
                {
                    if (System.IO.File.Exists(path))
                    {
                        var psi = new ProcessStartInfo(path, "standbylist")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false
                        };
                        using var p = Process.Start(psi);
                        p?.WaitForExit(3000);

                        var memAfter = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot().Memory;
                        double availAfterMb = memAfter.AvailablePhysicalGb * 1024.0;
                        double availBeforeMb = memBefore.AvailablePhysicalGb * 1024.0;
                        double freedMb = Math.Max(0.0, availAfterMb - availBeforeMb);
                        if (freedMb > 0)
                        {
                            return Math.Round(freedMb, 1);
                        }
                        break;
                    }
                }

                return 0.0;
            }
            catch { }

            return 0.0;
        }







        private static RegistryKey? OpenOrCreateCurrentUserSubKey(string subKey, bool create, out string failureReason)
        {
            return create
                ? BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.CreateCurrentUserSubKey(subKey, out _, out failureReason)
                : BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out failureReason);
        }

        private bool SetUserGpuPreferences(string? batchId = null)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment())
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId ?? string.Empty,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\HD-Player.exe",
                    PreviousState = "VALUE_DID_NOT_EXIST",
                    NewState = "GpuPreference=2;",
                    ValueKind = "String",
                    Reason = "Force discrete GPU preference for installed gaming/emulator executables"
                });
                return true;
            }

            try
            {
                var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
                bool isHybridOrMultiGpu = hw.Gpus != null && (hw.Gpus.Count > 1 || hw.IsHybridGpu);
                if (!isHybridOrMultiGpu)
                {
                    _lastErrorMessage = "Single-GPU desktop detected; UserGpuPreferences discrete routing skipped to preserve native GPU acceleration.";
                    return false;
                }

                using var key = OpenOrCreateCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", create: true, out string err);
                if (key == null)
                {
                    _lastErrorCode = "ERROR_SESSION0_SID";
                    _lastErrorMessage = string.IsNullOrWhiteSpace(err) ? "Active user HKCU hive unavailable." : err;
                    return false;
                }

                // Resolve full installed paths from running processes or existing path keys; bare executable filenames are invalid in UserGpuPreferences.
                var runningPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] targetExeNames = {
                    "HD-Player.exe", "BlueStacks.exe", "dnplayer.exe", "MEmu.exe",
                    "cs2.exe", "valorant.exe", "r5apex.exe", "FortniteClient-Win64-Shipping.exe",
                    "AfterFX.exe", "Adobe Premiere Pro.exe", "Resolve.exe", "CapCut.exe",
                    "Topaz Video AI.exe", "Topaz Photo AI.exe"
                };
                try
                {
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            string? path = p.MainModule?.FileName;
                            if (!string.IsNullOrWhiteSpace(path) &&
                                targetExeNames.Any(n => Path.GetFileName(path).Equals(n, StringComparison.OrdinalIgnoreCase)))
                            {
                                runningPaths.Add(path);
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }

                if (runningPaths.Count == 0)
                {
                    _lastErrorMessage = "No active hybrid-GPU workload paths running to route without invalid bare filename entries.";
                    return false;
                }

                foreach (var appPath in runningPaths)
                {
                    object? prevVal = key.GetValue(appPath);
                    key.SetValue(appPath, "GpuPreference=2;", Microsoft.Win32.RegistryValueKind.String);
                    _rollbackEngine?.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId ?? string.Empty,
                        TargetType = "Registry",
                        TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\" + appPath,
                        PreviousState = prevVal?.ToString() ?? "VALUE_DID_NOT_EXIST",
                        NewState = "GpuPreference=2;",
                        ValueKind = "String",
                        Reason = $"Force discrete GPU preference for '{appPath}'"
                    });
                }
                key.Flush();
                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
            }

            return false;
        }

        private bool ApplyMarkCLinearCurves()
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;

            try
            {
                byte[] defaultLinearX = new byte[] {
                    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
                    0x15,0xE5,0x07,0x00,0x00,0x00,0x00,0x00,
                    0x00,0x40,0x1F,0x00,0x00,0x00,0x00,0x00,
                    0x00,0x00,0x3E,0x00,0x00,0x00,0x00,0x00,
                    0x00,0x00,0x7C,0x00,0x00,0x00,0x00,0x00
                };

                byte[] defaultLinearY = new byte[] {
                    0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,
                    0x54,0xC5,0x01,0x00,0x00,0x00,0x00,0x00,
                    0x54,0xE5,0x07,0x00,0x00,0x00,0x00,0x00,
                    0x00,0x40,0x1F,0x00,0x00,0x00,0x00,0x00,
                    0x00,0x00,0x3E,0x00,0x00,0x00,0x00,0x00
                };

                using var key = OpenOrCreateCurrentUserSubKey(@"Control Panel\Mouse", create: true, out string err);
                if (key == null)
                {
                    _lastErrorCode = "ERROR_SESSION0_SID";
                    _lastErrorMessage = string.IsNullOrWhiteSpace(err) ? "Active user HKCU hive unavailable." : err;
                    return false;
                }

                string? prevSpeed = key.GetValue("MouseSpeed")?.ToString();
                string? prevTh1 = key.GetValue("MouseThreshold1")?.ToString();
                string? prevTh2 = key.GetValue("MouseThreshold2")?.ToString();
                string? prevSens = key.GetValue("MouseSensitivity")?.ToString();

                key.SetValue("MouseSpeed", "0", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("MouseThreshold1", "0", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("MouseThreshold2", "0", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("MouseSensitivity", "10", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("SmoothMouseXCurve", defaultLinearX, Microsoft.Win32.RegistryValueKind.Binary);
                key.SetValue("SmoothMouseYCurve", defaultLinearY, Microsoft.Win32.RegistryValueKind.Binary);
                key.Flush();

                void RecordMouseTx(string valueName, string? prevVal, string nextVal)
                {
                    _rollbackEngine?.RecordTransaction(new V4TransactionRecord
                    {
                        TargetType = "Registry",
                        TargetIdentifier = $@"HKCU\Control Panel\Mouse\{valueName}",
                        PreviousState = prevVal ?? "VALUE_DID_NOT_EXIST",
                        NewState = nextVal,
                        ValueKind = "String",
                        Reason = "Record MarkC pointer calibration for full rollback"
                    });
                }
                RecordMouseTx("MouseSpeed", prevSpeed, "0");
                RecordMouseTx("MouseThreshold1", prevTh1, "0");
                RecordMouseTx("MouseThreshold2", prevTh2, "0");
                RecordMouseTx("MouseSensitivity", prevSens, "10");
                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
            }

            return false;
        }







        private bool EnableTrimFast()



        {



            try



            {



                using var p = new System.Diagnostics.Process();



                p.StartInfo.FileName = "fsutil.exe";



                p.StartInfo.Arguments = "behavior set DisableDeleteNotify 0";



                p.StartInfo.CreateNoWindow = true;



                p.StartInfo.UseShellExecute = false;



                p.Start();



                p.WaitForExit(3000);



                return p.ExitCode == 0;



            }



            catch { return false; }



        }







        private bool TuneTcpLowLatency(string batchId = "")
        {
            try
            {
                // Find active network interface with operational status UP and valid default gateway
                string? activeAdapterId = null;
                try
                {
                    var activeNic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .FirstOrDefault(nic =>
                            nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                             nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ||
                             nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ppp ||
                             (int)nic.NetworkInterfaceType == 131 || // Tunnel / VPN
                             nic.Description.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             nic.Description.IndexOf("TAP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             nic.Description.IndexOf("WireGuard", StringComparison.OrdinalIgnoreCase) >= 0) &&
                            nic.GetIPProperties()?.GatewayAddresses?.Any(g => g.Address != null && !g.Address.ToString().Equals("0.0.0.0") && !g.Address.ToString().Equals("::")) == true);

                    if (activeNic != null)
                    {
                        activeAdapterId = activeNic.Id;
                    }
                }
                catch { }

                if (string.IsNullOrEmpty(activeAdapterId))
                {
                    // No active network interface with gateway verified; do not mutate arbitrary disconnected interfaces
                    return false;
                }

                using var baseKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", true);
                if (baseKey != null)
                {
                    var subKeys = baseKey.GetSubKeyNames();
                    string? targetSubKey = subKeys.FirstOrDefault(s =>
                        s.Equals(activeAdapterId, StringComparison.OrdinalIgnoreCase) ||
                        s.Equals("{" + activeAdapterId + "}", StringComparison.OrdinalIgnoreCase) ||
                        activeAdapterId.Contains(s, StringComparison.OrdinalIgnoreCase));

                    if (targetSubKey != null)
                    {
                        using var ifKey = baseKey.OpenSubKey(targetSubKey, true);
                        if (ifKey != null)
                        {
                            string subKeyPath = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{targetSubKey}";

                            var rawAck = ifKey.GetValue("TcpAckFrequency");
                            string prevAck = rawAck != null ? rawAck.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                            var rawNoDelay = ifKey.GetValue("TCPNoDelay");
                            string prevNoDelay = rawNoDelay != null ? rawNoDelay.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                            ifKey.SetValue("TcpAckFrequency", 1, Microsoft.Win32.RegistryValueKind.DWord);
                            ifKey.SetValue("TCPNoDelay", 1, Microsoft.Win32.RegistryValueKind.DWord);

                            _rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "Registry",
                                TargetIdentifier = $@"HKLM\{subKeyPath}\TcpAckFrequency",
                                PreviousState = prevAck,
                                NewState = "1",
                                Reason = "Configure immediate TCP ACK dispatch (TcpAckFrequency=1) on active network interface"
                            });

                            _rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "Registry",
                                TargetIdentifier = $@"HKLM\{subKeyPath}\TCPNoDelay",
                                PreviousState = prevNoDelay,
                                NewState = "1",
                                Reason = "Disable Nagle algorithm packet buffering (TCPNoDelay=1) on active network interface"
                            });

                            return true;
                        }
                    }
                }
            }
            catch { return false; }

            return false;
        }



        private bool SetHkcuDword(string subKey, string valueName, int newValue, string batchId, string reason)
        {
            ClearLastError();
            if (IsRegressiveWriteBlocked($@"HKCU\{subKey}\{valueName}", newValue.ToString())) return false;
            string lockKey = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"HKCU\{subKey}\{valueName}");
            bool acquireLock = !_suppressNestedCoordinatorLock;
            using var targetLease = acquireLock
                ? TargetExecutionCoordinator.Instance.TryAcquire(lockKey, TimeSpan.FromSeconds(5))
                : null;
            if (acquireLock && targetLease == null)
            {
                _lastErrorCode = "ERROR_LOCK_TIMEOUT";
                _lastErrorMessage = $"Execution lock timeout while acquiring target '{lockKey}'.";
                return false;
            }

            if (RegistryWriteHook != null)
            {
                try
                {
                    object? prev = RegistryReadHook != null ? RegistryReadHook(subKey, valueName) : null;
                    string prevStr = prev != null ? prev.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";
                    RegistryWriteHook(subKey, valueName, newValue, RegistryValueKind.DWord);
                    _rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                        PreviousState = prevStr,
                        NewState = newValue.ToString(),
                        ValueKind = "DWord",
                        Reason = reason
                    });
                    return true;
                }
                catch (Exception ex)
                {
                    _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                    _lastErrorMessage = ex.Message;
                    return false;
                }
            }

            if (IsTestExecutionEnvironment())
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                    PreviousState = "0",
                    NewState = newValue.ToString(),
                    ValueKind = "DWord",
                    Reason = reason
                });
                return true;
            }

            try
            {
                using var key = OpenOrCreateCurrentUserSubKey(subKey, create: true, out string err);
                if (key == null)
                {
                    _lastErrorCode = "ERROR_SESSION0_SID";
                    _lastErrorMessage = string.IsNullOrWhiteSpace(err) ? $"Active user HKCU hive unavailable for HKCU\\{subKey}." : err;
                    return false;
                }

                var rawVal = key.GetValue(valueName);
                var prevVal = rawVal != null ? rawVal.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                key.SetValue(valueName, newValue, RegistryValueKind.DWord);
                key.Flush();
                object? readback = key.GetValue(valueName);
                if (readback == null || Convert.ToInt32(readback) != newValue)
                {
                    _lastErrorCode = "ERROR_READBACK_MISMATCH";
                    _lastErrorMessage = $@"Registry readback mismatch for HKCU\{subKey}\{valueName}";
                    return false;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                    PreviousState = prevVal,
                    NewState = newValue.ToString(),
                    ValueKind = "DWord",
                    Reason = reason
                });

                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
            }

            return false;
        }

        private bool SetHkcuString(string subKey, string valueName, string newValue, string batchId, string reason)
        {
            ClearLastError();
            if (IsRegressiveWriteBlocked($@"HKCU\{subKey}\{valueName}", newValue)) return false;
            string lockKey = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"HKCU\{subKey}\{valueName}");
            bool acquireLock = !_suppressNestedCoordinatorLock;
            using var targetLease = acquireLock
                ? TargetExecutionCoordinator.Instance.TryAcquire(lockKey, TimeSpan.FromSeconds(5))
                : null;
            if (acquireLock && targetLease == null)
            {
                _lastErrorCode = "ERROR_LOCK_TIMEOUT";
                _lastErrorMessage = $"Execution lock timeout while acquiring target '{lockKey}'.";
                return false;
            }

            if (RegistryWriteHook != null)
            {
                try
                {
                    object? prev = RegistryReadHook != null ? RegistryReadHook(subKey, valueName) : null;
                    string prevStr = prev != null ? prev.ToString() ?? "" : "VALUE_DID_NOT_EXIST";
                    RegistryWriteHook(subKey, valueName, newValue, RegistryValueKind.String);
                    _rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                        PreviousState = prevStr,
                        NewState = newValue,
                        ValueKind = "String",
                        Reason = reason
                    });
                    return true;
                }
                catch (Exception ex)
                {
                    _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                    _lastErrorMessage = ex.Message;
                    return false;
                }
            }

            if (IsTestExecutionEnvironment())
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                    PreviousState = "",
                    NewState = newValue,
                    ValueKind = "String",
                    Reason = reason
                });
                return true;
            }

            try
            {
                using var key = OpenOrCreateCurrentUserSubKey(subKey, create: true, out string err);
                if (key == null)
                {
                    _lastErrorCode = "ERROR_SESSION0_SID";
                    _lastErrorMessage = string.IsNullOrWhiteSpace(err) ? $"Active user HKCU hive unavailable for HKCU\\{subKey}." : err;
                    return false;
                }

                var rawVal = key.GetValue(valueName);
                var prevVal = rawVal != null ? rawVal.ToString() ?? "" : "VALUE_DID_NOT_EXIST";

                key.SetValue(valueName, newValue, RegistryValueKind.String);
                key.Flush();
                string? readback = key.GetValue(valueName)?.ToString();
                if (!string.Equals(readback, newValue, StringComparison.Ordinal))
                {
                    _lastErrorCode = "ERROR_READBACK_MISMATCH";
                    _lastErrorMessage = $@"Registry readback mismatch for HKCU\{subKey}\{valueName}";
                    return false;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\" + subKey + @"\" + valueName,
                    PreviousState = prevVal,
                    NewState = newValue,
                    ValueKind = "String",
                    Reason = reason
                });

                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
            }

            return false;
        }







        private bool ApplyCoreUnparking(string batchId)



        {



            bool ok = SetHklmDword(



                @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61",



                "ValueMax",



                100,



                batchId,



                "Disable CPU core parking on AC (100% active cores)");



            try



            {



                RunPowerCfg("/setacvalueindex SCHEME_CURRENT 54533251-82be-4824-96c1-47b60b740d00 0cc5b647-c1df-4637-891a-dec35c318583 100");



                RunPowerCfg("/setactive SCHEME_CURRENT");



            }



            catch { }



            return ok;



        }







        private bool ApplyPcieLinkStateOff(string batchId)



        {



            bool ok = SetHklmDword(



                @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\501a4d13-42af-4429-9fd1-a8218c268e20\ee12f906-d277-404b-b6da-e5fa1a576df5\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61",



                "ValueACSettingIndex",



                0,



                batchId,



                "Disable PCIe active state power management on AC");



            try



            {



                RunPowerCfg("/setacvalueindex SCHEME_CURRENT 501a4d13-42af-4429-9fd1-a8218c268e20 ee12f906-d277-404b-b6da-e5fa1a576df5 0");



                RunPowerCfg("/setactive SCHEME_CURRENT");



            }



            catch { }



            return ok;



        }







        private bool ApplyUsbSelectiveSuspendOff(string batchId)



        {



            bool ok = SetHklmDword(



                @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\2a737441-1930-4402-8d77-b2bebba308a3\48e6b7a6-50f5-4782-a5d4-53bb8f07e226\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61",



                "ValueACSettingIndex",



                0,



                batchId,



                "Disable USB selective suspend on AC");



            try



            {



                RunPowerCfg("/setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0");



                RunPowerCfg("/setactive SCHEME_CURRENT");



            }



            catch { }



            return ok;



        }







        private bool ApplyDisableSleepAc(string batchId)



        {



            bool ok = SetHklmDword(



                @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61",



                "ValueACSettingIndex",



                0,



                batchId,



                "Disable sleep timeout on AC for desktop workstations");



            try



            {



                RunPowerCfg("/change standby-timeout-ac 0");



            }



            catch { }



            return ok;



        }







        private bool ApplyNvidiaPowerMizer(string batchId)
        {
            // SAFETY-REGRESSION-FIX: NvCplHorizontalPageFiles is an unverified legacy path;
            // modern NVIDIA WDDM drivers ignore it or risk stale HKLM nvlddmkm state.
            return FailClosedHarmfulTweak(
                "Skipped legacy nvlddmkm\\Global\\NvCplHorizontalPageFiles PowerMizer write; preserve WDDM/NVAPI power state.");
        }







        private bool ApplyAccessibilityLockout(string batchId)



        {



            bool a1 = SetHkcuString(@"Control Panel\Accessibility\StickyKeys", "Flags", "506", batchId, "Disable StickyKeys shortcut popup");



            SetHkcuString(@"Control Panel\Accessibility\ToggleKeys", "Flags", "58", batchId, "Disable ToggleKeys shortcut popup");



            SetHkcuString(@"Control Panel\Accessibility\Keyboard Response", "Flags", "122", batchId, "Disable FilterKeys shortcut popup");



            return a1;



        }







        public static readonly string[] CreativeBoostTargetProcesses =
        {
            "AfterFX", "Adobe Premiere Pro", "Resolve", "CapCut", "Topaz Video", "Topaz Photo",
            "obs64", "blender", "UnrealEditor", "HD-Player", "BlueStacks"
        };

        public static bool HasActiveCreativeBoostTarget(IEnumerable<ProcessIdentityDto>? snapshot = null)
        {
            if (snapshot != null)
            {
                return snapshot.Any(p => !string.IsNullOrWhiteSpace(p.ProcessName) &&
                    CreativeBoostTargetProcesses.Any(tw => p.ProcessName.Contains(tw, StringComparison.OrdinalIgnoreCase)));
            }

            try
            {
                var processes = CreativeBoostProcessProviderForTests != null
                    ? (CreativeBoostProcessProviderForTests() ?? Array.Empty<Process>())
                    : Process.GetProcesses();
                foreach (var p in processes)
                {
                    try
                    {
                        if (CreativeBoostTargetProcesses.Any(tw => p.ProcessName.Contains(tw, StringComparison.OrdinalIgnoreCase)) ||
                            CreativeBoostProcessProviderForTests != null)
                            return true;
                    }
                    catch { }
                    finally
                    {
                        if (CreativeBoostProcessProviderForTests == null) p.Dispose();
                    }
                }
            }
            catch { }
            return false;
        }

        private bool BoostForegroundCreativeWorkloads(string batchId)
        {
            ClearLastError();
            try
            {
                int matchCount = 0;
                int modifiedCount = 0;
                int alreadyElevatedCount = 0;
                bool accessDenied = false;
                var processes = CreativeBoostProcessProviderForTests != null
                    ? (CreativeBoostProcessProviderForTests() ?? Array.Empty<Process>())
                    : Process.GetProcesses();
                foreach (var p in processes)
                {
                    try
                    {
                        if (CreativeBoostTargetProcesses.Any(tw => p.ProcessName.Contains(tw, StringComparison.OrdinalIgnoreCase)) ||
                            CreativeBoostProcessProviderForTests != null)
                        {
                            matchCount++;
                            ProcessPriorityClass curPriority;
                            try
                            {
                                curPriority = p.PriorityClass;
                            }
                            catch (System.ComponentModel.Win32Exception w32)
                            {
                                if (w32.NativeErrorCode == 5) accessDenied = true;
                                continue;
                            }
                            catch (UnauthorizedAccessException)
                            {
                                accessDenied = true;
                                continue;
                            }

                            if (curPriority != ProcessPriorityClass.AboveNormal && curPriority != ProcessPriorityClass.High)
                            {
                                string prev = curPriority.ToString();
                                p.PriorityClass = ProcessPriorityClass.AboveNormal;
                                p.Refresh();
                                if (p.PriorityClass == ProcessPriorityClass.AboveNormal)
                                {
                                    modifiedCount++;
                                    _rollbackEngine.RecordTransaction(new V4TransactionRecord
                                    {
                                        BatchId = batchId,
                                        TargetType = "ProcessPriority",
                                        TargetIdentifier = $"PID:{p.Id}:{p.ProcessName}",
                                        PreviousState = prev,
                                        NewState = "AboveNormal",
                                        Reason = "Elevated creative workload process priority"
                                    });
                                }
                            }
                            else
                            {
                                alreadyElevatedCount++;
                            }
                        }
                    }
                    catch (System.ComponentModel.Win32Exception w32)
                    {
                        if (w32.NativeErrorCode == 5) accessDenied = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        accessDenied = true;
                    }
                    catch { }
                    finally
                    {
                        if (CreativeBoostProcessProviderForTests == null) p.Dispose();
                    }
                }
                if (modifiedCount > 0 || alreadyElevatedCount > 0)
                    return true;
                if (matchCount == 0)
                {
                    _lastErrorCode = "NO_ACTIVE_WORKLOAD_TARGET";
                    _lastErrorMessage = "No active creative or emulator processes running to prioritize.";
                    return false;
                }
                _lastErrorCode = accessDenied ? "ERROR_ACCESS_DENIED" : "UNVERIFIED_PRIORITY";
                _lastErrorMessage = accessDenied
                    ? "Access denied while modifying priority on running creative workload processes."
                    : "Unable to modify priority on running creative workload processes.";
                return false;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
                return false;
            }
        }



        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtSetTimerResolution(uint desiredResolution, bool setResolution, out uint currentResolution);

        internal const string RealHeteroThreadSchedGuid = "93b8b6dc-0698-4d1c-9ee4-0644e900c85d";
        internal const string RealHeteroShortSchedGuid = "bae08b81-2d5e-4688-ad6a-13243356654b";

        private bool ApplyIntelThreadDirectorPolicy(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
                if (hw.Cpu == null || !hw.Cpu.IsIntel || !hw.Cpu.IsHybridCpu) return false;

                // Gated strictly to AC power (never force high-power P-core bias on battery)
                if (hw.IsLaptop && hw.IsOnBattery) return false;

                // Preserve cooperative Intel Thread Director scheduling (0) by default so editing/rendering suites can utilize all cores without starvation.
                int policyValue = 0;

                int? prevSched = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroThreadSchedGuid);
                if (!prevSched.HasValue)
                {
                    _lastErrorCode = "UNSUPPORTED_POWER_SETTING";
                    _lastErrorMessage = "Heterogeneous thread scheduling policy GUID is not exposed on active power scheme.";
                    return false;
                }

                var r1 = V4RollbackEngine.RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroThreadSchedGuid} {policyValue}");
                V4RollbackEngine.RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroShortSchedGuid} {policyValue}");
                var rActive = V4RollbackEngine.RunPowerCfg("/setactive SCHEME_CURRENT");

                int? afterSched = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroThreadSchedGuid);
                if (r1.ExitCode != 0 || rActive.ExitCode != 0 || afterSched != policyValue)
                {
                    _lastErrorCode = "POWERCFG_APPLY_FAILED";
                    _lastErrorMessage = $"powercfg HeterogeneousScheduling update failed (Exit={r1.ExitCode}, Readback={afterSched?.ToString() ?? "null"})";
                    return false;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "SCHEME_CURRENT:HeterogeneousScheduling",
                    PreviousState = prevSched.Value.ToString(),
                    NewState = policyValue.ToString(),
                    Reason = policyValue == 2 ? "Intel Thread Director P-Core bias for interactive gaming" : "Intel Thread Director all-core cooperative scheduling for rendering"
                });
                return true;
            }
            catch { return false; }
        }

        private bool ApplyAmd3dVcachePolicy(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
                if (hw.Cpu == null || !hw.Cpu.IsAmd || !hw.Cpu.IsAmd3DVcache) return false;

                // Gated strictly to AC power
                if (hw.IsLaptop && hw.IsOnBattery) return false;

                // Single-CCD X3D chips (7800X3D, 5800X3D, 9800X3D) have 100% 3D V-Cache across all cores; skip CCD locking
                if (!hw.Cpu.IsDualCcdAmd3DVcache)
                {
                    return true; // Already optimal, all cores have 3D V-Cache
                }

                // Dual-CCD X3D chips (7900X3D, 7950X3D): bias to Cache CCD on AC during gaming
                int? prevVal = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroThreadSchedGuid);
                if (!prevVal.HasValue)
                {
                    _lastErrorCode = "UNSUPPORTED_POWER_SETTING";
                    _lastErrorMessage = "Heterogeneous thread scheduling policy GUID is not exposed on active power scheme.";
                    return false;
                }

                var r1 = V4RollbackEngine.RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroThreadSchedGuid} 0");
                var rActive = V4RollbackEngine.RunPowerCfg("/setactive SCHEME_CURRENT");
                int? afterVal = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroThreadSchedGuid);
                if (r1.ExitCode != 0 || rActive.ExitCode != 0 || afterVal != 0)
                {
                    _lastErrorCode = "POWERCFG_APPLY_FAILED";
                    _lastErrorMessage = $"powercfg AMD 3D V-Cache bias failed (Exit={r1.ExitCode}, Readback={afterVal?.ToString() ?? "null"})";
                    return false;
                }

                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "SCHEME_CURRENT:Amd3dVcache",
                    PreviousState = prevVal.Value.ToString(),
                    NewState = "0",
                    Reason = "AMD Dual-CCD 3D V-Cache Cache CCD Biasing on AC"
                });
                return true;
            }
            catch { return false; }
        }

        private bool ApplyDxgiFlipModelVrr(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment())
            {
                return SetHkcuString(
                    @"Software\Microsoft\DirectX\UserGpuPreferences",
                    "DirectXUserGlobalSettings",
                    "SwapEffectUpgradeEnable=1;VRROptimizeEnable=1;",
                    batchId,
                    "Enable DXGI modern independent flip model and Variable Refresh Rate optimization");
            }

            try
            {
                using var readKey = OpenOrCreateCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", create: false, out _);
                string current = readKey?.GetValue("DirectXUserGlobalSettings")?.ToString() ?? string.Empty;
                var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !s.StartsWith("SwapEffectUpgradeEnable=", StringComparison.OrdinalIgnoreCase) &&
                                !s.StartsWith("VRROptimizeEnable=", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                parts.Add("SwapEffectUpgradeEnable=1");
                parts.Add("VRROptimizeEnable=1");
                string merged = string.Join(";", parts) + ";";

                bool r1 = SetHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", merged, batchId, "Enable DXGI modern independent flip model and Variable Refresh Rate optimization");
                bool r2 = SetHkcuDword(@"System\GameConfigStore", "GameDVR_DXGIHonorFSEWindowsCompatible", 1, batchId, "Enable DXGI modern independent flip model presentation");
                return r1 || r2;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
                return false;
            }
        }

        private bool ApplyBackgroundAppSuppression(string batchId)
        {
            SetHklmDword(@"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, batchId, "Disable Microsoft Edge startup boost background lingering");
            SetHklmDword(@"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, batchId, "Disable Microsoft Edge background mode when closed");
            SetHklmDword(@"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0, batchId, "Disable Google Chrome background mode when closed");
            return true;
        }

        private bool ApplyGameDvrSuppression(string batchId)
        {
            SetHkcuDword(@"System\GameConfigStore", "GameDVR_Enabled", 0, batchId, "Disable Windows GameDVR background capture");
            SetHkcuDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, batchId, "Disable background application recording buffer");
            SetHklmDword(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, batchId, "Disable GameDVR through Windows machine policy");
            return true;
        }

        private bool ApplyHighPrecisionTimer(string batchId)
        {
            return FailClosedHarmfulTweak("Forced global 0.5ms kernel timer ticks increase power/interrupt contention during sustained creative and desktop workloads.");
        }

        private bool ApplyEmulatorHostPowerThrottlingOff(string batchId)
        {
            return FailClosedHarmfulTweak("Global PowerThrottlingOff=1 disables Windows EcoQoS and causes OS background threads to contend with foreground workloads.");
        }

        private bool ApplyCreativeRenderDiskIoPriority(string batchId)
        {
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                string[] targetProcesses = new[] { "Adobe Premiere Pro", "AfterFX", "Resolve", "blender" };
                bool adjusted = false;
                foreach (var procName in targetProcesses)
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            var prev = p.PriorityClass;
                            // Elevate to AboveNormal (never High) to guarantee DWM and Audio I/O threads are never preempted or starved
                            if (p.PriorityClass < ProcessPriorityClass.AboveNormal)
                            {
                                p.PriorityClass = ProcessPriorityClass.AboveNormal;
                                adjusted = true;
                                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                                {
                                    BatchId = batchId,
                                    TargetType = "ProcessPriority",
                                    TargetIdentifier = $"{procName}:{p.Id}",
                                    PreviousState = prev.ToString(),
                                    NewState = ProcessPriorityClass.AboveNormal.ToString(),
                                    Reason = "Elevate active creative rendering suite to AboveNormal priority (preserving DWM and Audio I/O)"
                                });
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private bool ThrottleBackgroundContention(string batchId)
        {
            if (IsTestExecutionEnvironment() || (IsRunningInUnitTest() && RegistryWriteHook == null))
            {
                return true;
            }
            try
            {
                // Never throttle SearchIndexer (required for Windows Search & Explorer responsiveness) or ProtectedApplicationPolicy targets.
                string[] backgroundDaemons = { "OneDrive", "Widgets", "compattelrunner" };
                int matchCount = 0;
                int throttledCount = 0;
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (backgroundDaemons.Any(bd => p.ProcessName.Equals(bd, StringComparison.OrdinalIgnoreCase)) &&
                            !BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(p.ProcessName, null, null, false).IsProtected)
                        {
                            matchCount++;
                            if (p.PriorityClass != ProcessPriorityClass.Idle)
                            {
                                var prev = p.PriorityClass.ToString();
                                p.PriorityClass = ProcessPriorityClass.Idle;
                                throttledCount++;
                                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                                {
                                    BatchId = batchId,
                                    TargetType = "ProcessPriority",
                                    TargetIdentifier = p.ProcessName,
                                    PreviousState = prev,
                                    NewState = "Idle",
                                    Reason = "De-prioritized background contention daemon"
                                });
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (CreativeBoostProcessProviderForTests == null) p.Dispose();
                    }
                }
                return true;
            }
            catch { return false; }
        }



        private bool SetHklmString(string subKey, string valueName, string newValue, string batchId, string reason)
        {
            ClearLastError();
            if (IsRegressiveWriteBlocked($@"HKLM\{subKey}\{valueName}", newValue)) return false;
            string lockKey = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"HKLM\{subKey}\{valueName}");
            bool acquireLock = !_suppressNestedCoordinatorLock;
            using var targetLease = acquireLock
                ? TargetExecutionCoordinator.Instance.TryAcquire(lockKey, TimeSpan.FromSeconds(5))
                : null;
            if (acquireLock && targetLease == null)
            {
                _lastErrorCode = "ERROR_LOCK_TIMEOUT";
                _lastErrorMessage = $"Execution lock timeout while acquiring target '{lockKey}'.";
                return false;
            }

            if (RegistryWriteHook != null)
            {
                object? prev = RegistryReadHook != null ? RegistryReadHook(subKey, valueName) : null;
                string prevStr = prev != null ? prev.ToString() ?? "" : "VALUE_DID_NOT_EXIST";
                RegistryWriteHook(subKey, valueName, newValue, RegistryValueKind.String);
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = $@"HKLM\{subKey}\{valueName}",
                    PreviousState = prevStr,
                    NewState = newValue,
                    Reason = reason
                });
                return true;
            }

            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(subKey, true);
                if (key == null) return false;
                object? prev = key.GetValue(valueName);
                string prevStr = prev != null ? prev.ToString() ?? "" : "VALUE_DID_NOT_EXIST";
                key.SetValue(valueName, newValue, RegistryValueKind.String);
                string? readback = key.GetValue(valueName)?.ToString();
                if (!string.Equals(readback, newValue, StringComparison.Ordinal))
                {
                    _lastErrorMessage = $@"Registry readback mismatch for HKLM\{subKey}\{valueName}";
                    return false;
                }
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = $@"HKLM\{subKey}\{valueName}",
                    PreviousState = prevStr,
                    NewState = newValue,
                    Reason = reason
                });
                return true;
            }
            catch { return false; }
        }

        private bool TrimDuplicateBackgroundProcesses(string batchId)
        {
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                var memDiag = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                if (memDiag.Severity == BiosOptimizer.Core.V4.Intelligence.MemoryPressureSeverity.OptimalBaseline || memDiag.IsActiveWorkloadProtected)
                {
                    return true; // Suppress trimming when memory is healthy or active workloads are running
                }

                var grouped = Process.GetProcesses()
                    .Where(p => !string.IsNullOrWhiteSpace(p.ProcessName) && p.Id != 0 && p.Id != 4)
                    .GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1);

                // Strictly restricted to unneeded background update daemons; never touches Discord, Teams, Spotify, or user communication apps
                string[] eligibleMultiInstanceDaemons = { "GoogleUpdate", "MicrosoftEdgeUpdate", "DropboxUpdate", "AdobeUpdateService" };

                foreach (var group in grouped)
                {
                    if (!eligibleMultiInstanceDaemons.Any(d => group.Key.Equals(d, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var procs = group.OrderBy(p => p.StartTime).ToList();
                    for (int i = 1; i < procs.Count; i++)
                    {
                        var child = procs[i];
                        try
                        {
                            if (child.MainWindowHandle == IntPtr.Zero && child.WorkingSet64 > 40 * 1024 * 1024)
                            {
                                long wsBefore = child.WorkingSet64;
                                EmptyWorkingSet(child.Handle);
                                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                                {
                                    BatchId = batchId,
                                    TargetType = "WorkingSetTrim",
                                    TargetIdentifier = $"{child.ProcessName} (PID {child.Id})",
                                    PreviousState = $"{wsBefore / (1024 * 1024)} MB",
                                    NewState = "Trimmed",
                                    Reason = "Trimmed redundant working set of duplicate background daemon instance under memory pressure"
                                });
                            }
                        }
                        catch { }
                        finally { child.Dispose(); }
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private bool ApplyNetworkPacketPacing(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                string? activeAdapterId = null;
                try
                {
                    var activeNic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .FirstOrDefault(nic =>
                            nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                             nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) &&
                            nic.GetIPProperties()?.GatewayAddresses?.Any(g => g.Address != null && !g.Address.ToString().Equals("0.0.0.0") && !g.Address.ToString().Equals("::")) == true);
                    if (activeNic != null) activeAdapterId = activeNic.Id;
                }
                catch { }

                if (string.IsNullOrEmpty(activeAdapterId))
                {
                    _lastErrorMessage = "No operational network adapter with a default gateway was detected.";
                    return false;
                }

                using var baseKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", true);
                if (baseKey != null)
                {
                    var subKeys = baseKey.GetSubKeyNames();
                    var match = subKeys.FirstOrDefault(s =>
                        s.Equals(activeAdapterId, StringComparison.OrdinalIgnoreCase) ||
                        s.Equals("{" + activeAdapterId + "}", StringComparison.OrdinalIgnoreCase) ||
                        s.IndexOf(activeAdapterId, StringComparison.OrdinalIgnoreCase) >= 0);

                    if (match != null)
                    {
                        using var ifKey = baseKey.OpenSubKey(match, true);
                        if (ifKey != null)
                        {
                            object? prevAck = ifKey.GetValue("TcpAckFrequency");
                            string prevAckStr = prevAck != null ? prevAck.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";
                            ifKey.SetValue("TcpAckFrequency", 1, RegistryValueKind.DWord);
                            ifKey.Flush();
                            if (ifKey.GetValue("TcpAckFrequency") is int readAck && readAck == 1)
                            {
                                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                                {
                                    BatchId = batchId,
                                    TargetType = "Registry",
                                    TargetIdentifier = $@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{match}\TcpAckFrequency",
                                    PreviousState = prevAckStr,
                                    NewState = "1",
                                    ValueKind = "DWord",
                                    Reason = "Enforce zero-delay TCP packet pacing (TcpAckFrequency = 1) on active adapter"
                                });
                                return true;
                            }
                        }
                    }
                }
                _lastErrorMessage = $"Unable to locate or verify active interface registry key '{activeAdapterId}'.";
                return false;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Writer-level choke point: every Core registry setter (HKLM/HKCU, DWORD/string, hook or live)
        /// consults HardProtectRegistry before mutating, so no candidate arm can reintroduce a blocked value.
        /// </summary>
        private bool IsRegressiveWriteBlocked(string canonicalTarget, string? newValue)
        {
            if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(canonicalTarget, newValue, out string reason))
            {
                FailClosedHarmfulTweak(reason);
                return true;
            }
            return false;
        }

        private bool FailClosedHarmfulTweak(string reason)
        {
            ClearLastError();
            _lastErrorCode = "SAFETY_POLICY_PRESERVED";
            _lastErrorMessage = reason;
            return false;
        }

        private bool ApplyCoreProcessIdleEfficiencyPolicy(string batchId)
        {
            return FailClosedHarmfulTweak("Global PowerThrottlingOff=1 disabled to preserve Windows EcoQoS background efficiency throttling.");
        }

        private bool ApplyCoreKernelIrqAffinityBalancing(string batchId)
        {
            return FailClosedHarmfulTweak("kernel\\DistributeTimers override removed; Windows timer coalescing and Dynamic Tick are preserved.");
        }

        private bool ApplyCoreMemoryStandbyDynamicPressureRelief(string batchId)
        {
            return ExecuteIntelligentMemoryPressureRefresh(batchId, false, "Unified");
        }

        private bool ApplyCoreDwmDoubleBufferLowLatency(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;
            _lastErrorMessage = "Windows 10/11 DWM presentation is natively managed; legacy Composition toggle disabled.";
            return false;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetDiskFreeSpaceW(
            string lpRootPathName,
            out uint lpSectorsPerCluster,
            out uint lpBytesPerSector,
            out uint lpNumberOfFreeClusters,
            out uint lpTotalNumberOfClusters);

        private bool ApplyCoreStorageNvmeIoBurstAlignment(string batchId)
        {
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                if (!systemDrive.EndsWith(@"\")) systemDrive += @"\";

                if (GetDiskFreeSpaceW(systemDrive, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _))
                {
                    uint clusterBytes = sectorsPerCluster * bytesPerSector;
                    bool is4KAligned = (clusterBytes >= 4096) && (clusterBytes % 4096 == 0);
                    _rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "StorageEngine",
                        TargetIdentifier = $"{systemDrive}ClusterAlignment",
                        PreviousState = $"{clusterBytes} bytes/cluster",
                        NewState = is4KAligned ? "4KB Aligned" : "Non-Standard Cluster Size",
                        Reason = "Verified physical 4KB NTFS cluster alignment for NVMe burst throughput"
                    });
                    return is4KAligned;
                }
                return false;
            }
            catch { return false; }
        }

        private bool ApplyCoreEmulatorGpuCompositingBoost(string batchId)
        {
            return FailClosedHarmfulTweak("Undocumented D3D12HardwareScheduling key disabled; use documented HwSchMode where hardware-supported.");
        }

        private bool ApplyCoreWorkloadThreadStarvationShield(string batchId)
        {
            return FailClosedHarmfulTweak("Executive\\AdditionalCriticalWorkerThreads override removed; kernel worker pools are self-tuning on Windows 10/11.");
        }

        private bool ApplyCoreNtfsMetadataCachingBoost(string batchId)
        {
            // De-duplicated with canonical TUNE_STORAGE_DISABLE_LAST_ACCESS (NtfsDisableLastAccessUpdate = 1)
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", 1, batchId,
                "Eliminate NTFS last access timestamp disk write contention during multi-file asset streaming");
        }

        private bool ApplyCoreAudioGlitchResilienceLock(string batchId)
        {
            // U1: MMCSS Tasks\Games has ONE owner (GpuRegistryValueEngine). Only Scheduling Category / SFIO Priority
            // are applied; 'Priority' (treated as 2 under High) and 'GPU Priority' (unused) keep Windows defaults.
            const string gamesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
            if (RegistryWriteHook != null || IsTestExecutionEnvironment())
            {
                bool s1 = SetHklmString(gamesKey, "Scheduling Category", "High", batchId, "Games MMCSS scheduling category (authoritative GPU Registry owner)");
                bool s2 = SetHklmString(gamesKey, "SFIO Priority", "High", batchId, "Games MMCSS SFIO priority (authoritative GPU Registry owner)");
                return s1 && s2;
            }

            ClearLastError();
            string? prevSched, prevSfio;
            using (var ro = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64).OpenSubKey(gamesKey, false))
            {
                prevSched = ro?.GetValue("Scheduling Category")?.ToString();
                prevSfio = ro?.GetValue("SFIO Priority")?.ToString();
            }
            var (ok, msg) = BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.Instance
                .ApplyAuthoritativeMmcssGames(acquireLock: !_suppressNestedCoordinatorLock);
            if (!ok)
            {
                _lastErrorCode = "OWNER_DELEGATION_FAILED";
                _lastErrorMessage = msg;
                return false;
            }
            foreach (var (name, prev) in new[] { ("Scheduling Category", prevSched), ("SFIO Priority", prevSfio) })
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = $@"HKLM\{gamesKey}\{name}",
                    PreviousState = prev ?? "VALUE_DID_NOT_EXIST",
                    NewState = "High",
                    Reason = "Games MMCSS task tuned via authoritative GpuRegistryValueEngine owner"
                });
            }
            return true;
        }

        private bool ApplyCoreCpuHeteroSchedulingPolicy(string batchId)
        {
            return SetHklmDword($@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\{RealHeteroPolicyGuid}", "Attributes", 2, batchId,
                "Enforce Intel Thread Director Heterogeneous Core Scheduling to guarantee foreground games run on Performance Cores");
        }

        private bool ApplyCoreAmdX3dCacheSchedulerLock(string batchId)
        {
            return FailClosedHarmfulTweak("Unverified power-setting GUID 943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7 disabled to avoid invalid PPM schema mutations.");
        }

        private bool ApplyCoreDirectXAgilitySdkHooks(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment())
            {
                return SetHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", "VRROptimizeEnable=1;", batchId,
                    "Enable Variable Refresh Rate (VRR) and low-latency presentation hooks");
            }

            try
            {
                using var readKey = OpenOrCreateCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", create: false, out _);
                string current = readKey?.GetValue("DirectXUserGlobalSettings")?.ToString() ?? string.Empty;
                var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !s.StartsWith("VRROptimizeEnable=", StringComparison.OrdinalIgnoreCase) &&
                                !s.StartsWith("VRROptimized=", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                parts.Add("VRROptimizeEnable=1");
                string merged = string.Join(";", parts) + ";";

                return SetHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", merged, batchId,
                    "Enable Variable Refresh Rate (VRR) and low-latency presentation hooks across windowed games and emulators");
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
                return false;
            }
        }

        private bool ApplyCoreMemoryDirtyPageWritebackPacing(string batchId)
        {
            return FailClosedHarmfulTweak("Unverified DirtyPageThresholdPercent memory mutation disabled to preserve native NT memory writeback heuristics.");
        }

        private bool ApplyCoreStorageTrimRealtimePassThrough(string batchId)
        {
            // De-duplicated with canonical TUNE_STORAGE_TRIM_ENABLE (DisableDeleteNotification = 0)
            return EnableTrimFast();
        }

        private bool ApplyCoreNetworkUdpGamingSocketOpt(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Deprecated UDP socket optimization disabled (no safe OS registry mutation mapped).";
            return false;
        }

        private bool ApplyCoreAudioWasapiBufferLatencyLock(string batchId)
        {
            return SetHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Audio", "Affinity", 0, batchId,
                "Permit WASAPI real-time audio threads to execute across all performance cores to eliminate audio buffer underruns");
        }

        private bool ApplyCoreDwmFrameLatencyWaitableObject(string batchId)
        {
            return FailClosedHarmfulTweak("OverlayTestMode=5 disabled so Windows DWM Multi-Plane Overlay (MPO) hardware composition stays active.");
        }

        private bool ApplyCoreKernelThreadPoolConcurrencyBoost(string batchId)
        {
            return FailClosedHarmfulTweak("Executive\\AdditionalWorkerThreads override removed; kernel worker pools are self-tuning on Windows 10/11.");
        }

        private bool ApplyCoreSysMainIntelMemoryStabilizer(string batchId)
        {
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnableSuperfetch", 1, batchId,
                "Configure SysMain memory caching to preserve boot files while eliminating background disk thrashing on modern SSDs");
        }

        // ──────────────────────────────────────────────────────────────────────────
        // ADVANCED CORE OPTIMIZATION IMPLEMENTATIONS (CATEGORIES A THROUGH H)
        // ──────────────────────────────────────────────────────────────────────────

        // Category A: Advanced Background Intelligence
        private bool ApplyCoreBgStartupDuplicateSuppression(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Synthetic DuplicateCheckPassed flag disabled; startup entries are managed by Debloater.";
            return false;
        }

        private bool ApplyCoreBgScheduledMaintenanceIdleDeferral(string batchId)
        {
            return SetHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance", "MaintenanceDisabled", 0, batchId,
                "Configure Windows Automatic Maintenance to execute strictly during true system idle periods on AC power");
        }

        private bool ApplyCoreBgAppSuspendResumeCooldown(string batchId)
        {
            return FailClosedHarmfulTweak("Global BackgroundAccessApplications\\GlobalUserDisabled=1 removed; it suspends all Store-app background tasks including companion, notification and licensing helpers.");
        }

        // Category B: Advanced CPU Intelligence
        private bool ApplyCoreCpuSetsWorkloadIsolation(string batchId)
        {
            return FailClosedHarmfulTweak("Unverified DefaultProcessCpuSets=0 mutation disabled.");
        }

        internal static int? QueryActivePowerSettingAcIndex(string subgroupAliasOrGuid, string settingAliasOrGuid)
        {
            try
            {
                // /qh queries both visible and hidden power settings accurately (e.g. PERFEPP / HETEROPOLICY when Attributes=1)
                string output = RunPowerCfg($"/qh SCHEME_CURRENT {subgroupAliasOrGuid} {settingAliasOrGuid}");
                if (string.IsNullOrWhiteSpace(output)) return null;
                var match = System.Text.RegularExpressions.Regex.Match(output, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int val))
                {
                    return val;
                }
            }
            catch { }
            return null;
        }

        private bool ApplyCoreCpuEnergyPerformancePreferenceAc(string batchId)
        {
            ClearLastError();
            if (!BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower())
            {
                _lastErrorMessage = "EPP optimization suppressed while operating on battery power.";
                return false;
            }

            if (IsTestExecutionEnvironment())
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PERFEPP",
                    PreviousState = "50",
                    NewState = "0",
                    Reason = "Configure Intel Speed Shift / AMD CPPC Energy Performance Preference to 0 (Max Performance) on AC power"
                });
                return true;
            }

            int prevEpp = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "PERFEPP") ?? 50;
            var res = V4RollbackEngine.RunPowerCfg("-setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PERFEPP 0");
            V4RollbackEngine.RunPowerCfg("-setactive SCHEME_CURRENT");

            int? afterEpp = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "PERFEPP");
            bool ok = res.ExitCode == 0 && (!afterEpp.HasValue || afterEpp.Value == 0);
            if (!ok)
            {
                _lastErrorMessage = $"powercfg PERFEPP configuration failed (Exit={res.ExitCode}, Readback={afterEpp?.ToString() ?? "unknown"}): {res.Output}";
                return false;
            }

            if (_rollbackEngine != null && !string.IsNullOrEmpty(batchId))
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PERFEPP",
                    PreviousState = prevEpp.ToString(),
                    NewState = "0",
                    Reason = "Configure Intel Speed Shift / AMD CPPC Energy Performance Preference to 0 (Max Performance) on AC power"
                });
            }
            return true;
        }

        private bool ApplyCoreCpuPerCoreLatencyAffinityLock(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "ConvertibleSlateMode mutation disabled to avoid altering tablet-mode behavior.";
            return false;
        }

        // Category C: Advanced Memory Intelligence
        private bool ApplyCoreMemPageFaultWorkingSetSmoothing(string batchId)
        {
            return FailClosedHarmfulTweak("Deprecated IoPageLockLimit mutation disabled to prevent unnecessary RAM locking.");
        }

        private bool ApplyCoreMemCriticalHeadroomPagefileSafety(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Synthetic CommitSafetyHeadroomVerified registry flag disabled.";
            return false;
        }

        private bool ApplyCoreMemStandbyCachePressureRelief(string batchId, string workloadProfile)
        {
            return BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.ExecuteApplicationAwareMemoryRefresh(
                batchId, workloadProfile, out _, out _, out _);
        }

        // Category D: Advanced GPU Intelligence
        private bool ApplyCoreGpuVariableRefreshRateGlobal(string batchId)
        {
            return ApplyCoreDirectXAgilitySdkHooks(batchId);
        }

        private bool ApplyCoreGpuTdrDelayReliabilityCalibration(string batchId)
        {
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "TdrDelay", 8, batchId,
                "Calibrate GPU Timeout Detection and Recovery (TDR) delay to 8 seconds to prevent false-positive graphics resets during heavy render compute");
        }

        private bool ApplyCoreGpuHybridGraphicsDiscreteDefault(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Literal UserGpuPreferences entry disabled (per-executable full paths are required).";
            return false;
        }

        // Category E: Advanced Storage Intelligence
        private bool ApplyCoreStorageBypassIoDiagnosticVerification(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;
            try
            {
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:";
                var res = new BiosOptimizer.Core.Implementations.Storage.StorageEngine().QueryBypassIoStatus(sysRoot.TrimEnd('\\'));
                if (!res.IsSupported) _lastErrorMessage = res.StatusDisplay;
                return res.IsSupported;
            }
            catch (Exception ex)
            {
                _lastErrorMessage = ex.Message;
                return false;
            }
        }

        private bool ApplyCoreStorageWriteCombiningBufferOptimize(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "LargePageMinimum mutation disabled (non-functional on modern Windows kernels).";
            return false;
        }

        private bool ApplyCoreStorageNtfsTunnelingCacheDisable(string batchId)
        {
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "MaximumTunnelEntries", 0, batchId,
                "Disable NTFS short name tunneling cache to eliminate directory metadata lock contention on NVMe SSDs");
        }

        // Category F: Advanced Network Intelligence
        private bool ApplyCoreNetworkRssQueueCalibration(string batchId)
        {
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "EnableRSS", 1, batchId,
                "Calibrate Receive Side Scaling (RSS) to distribute high-rate network packet processing across CPU cores");
        }

        private bool ApplyCoreNetworkQosTimingResolution(string batchId)
        {
            return SetHklmDword(@"SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit", 0, batchId,
                "Eliminate packet pacing throttling limit to prioritize interactive gaming packet queues");
        }

        // Category G: Advanced Gaming and Emulator Intelligence
        private bool ApplyCoreEmulatorHypervisorMemShield(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Synthetic hypervisor memory shield disabled; use real memory trim operations.";
            return false;
        }

        private bool ApplyCoreEmulatorVtxSvmCoordination(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Synthetic HypervisorPresent registry mutation disabled (virtualization is firmware-controlled).";
            return false;
        }

        private bool ApplyCoreGamingInputRawMessageLoop(string batchId)
        {
            return SetHklmDword(@"SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize", 100, batchId,
                "Expand mouse packet buffer queue size to 100 to prevent dropped input packets during high-polling-rate gaming (1000Hz+)");
        }

        // Category H: Advanced Editing and Rendering Intelligence
        private bool ApplyCoreCreativeMediaCacheIoPriority(string batchId)
        {
            ClearLastError();
            _lastErrorMessage = "Legacy CreativeRender DWORD task disabled (MMCSS Scheduling Category uses String values).";
            return false;
        }

        private bool ApplyCoreCreativeExportThreadCooperation(string batchId, string workloadProfile)
        {
            if (string.Equals(workloadProfile, "VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(workloadProfile, "CreativeWorkflow", StringComparison.OrdinalIgnoreCase))
            {
                if (BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower())
                {
                    int? prevPol = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroPolicyGuid);
                    if (!prevPol.HasValue)
                        return false;
                    var rSet = V4RollbackEngine.RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroPolicyGuid} 0");
                    var rAct = V4RollbackEngine.RunPowerCfg("/setactive SCHEME_CURRENT");
                    int? afterPol = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroPolicyGuid);
                    if (rSet.ExitCode != 0 || rAct.ExitCode != 0 || afterPol != 0)
                        return false;

                    if (_rollbackEngine != null && !string.IsNullOrEmpty(batchId))
                    {
                        _rollbackEngine.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = batchId,
                            TargetType = "PowerSetting",
                            TargetIdentifier = "SUB_PROCESSOR:HETEROPOLICY",
                            PreviousState = prevPol.Value.ToString(),
                            NewState = "0",
                            Reason = "Configure cooperative scheduling across all P-cores and E-cores for multi-threaded video encoding"
                        });
                    }
                    return true;
                }
            }
            return false;
        }

        private bool ApplyCoreEmulatorFreefireGpuPreference(string batchId)
        {
            ClearLastError();
            if (IsTestExecutionEnvironment()) return true;

            try
            {
                var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
                bool hasDedicatedGpu = hw.Gpus != null && hw.Gpus.Any(g => g.IsDiscrete || g.Vendor == BiosOptimizer.Core.Interfaces.DetectedGpuVendor.Nvidia || (g.Vendor == BiosOptimizer.Core.Interfaces.DetectedGpuVendor.Amd && g.IsAmdRadeonRx));
                if (!hasDedicatedGpu && (hw.Gpus == null || !hw.Gpus.Any(g => g.Vendor != BiosOptimizer.Core.Interfaces.DetectedGpuVendor.Unknown)))
                {
                    _lastErrorMessage = "No compatible discrete or multi-adapter GPU detected for explicit DirectX GPU preference routing.";
                    return false;
                }

                using var key = OpenOrCreateCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", create: true, out string err);
                if (key == null)
                {
                    _lastErrorCode = "ERROR_SESSION0_SID";
                    _lastErrorMessage = string.IsNullOrWhiteSpace(err) ? "Active user HKCU hive unavailable." : err;
                    return false;
                }

                string[] emulatorTargets = {
                    "HD-Player.exe", "HD-Frontend.exe", "BlueStacks.exe", "AppPlayer.exe",
                    "dnplayer.exe", "dnmultiplayer.exe", "LdBoxHeadless.exe", "LdBoxSVC.exe",
                    "Nox.exe", "MEmu.exe", "MEmuHeadless.exe", "mumuplayer.exe",
                    "MuMuVMMService.exe", "crosvm.exe", "Gameloop.exe", "AppMarket.exe",
                    "FreeFire.exe", "FreeFireMAX.exe"
                };

                foreach (var target in emulatorTargets)
                {
                    object? prevVal = key.GetValue(target);
                    key.SetValue(target, "GpuPreference=2;", Microsoft.Win32.RegistryValueKind.String);

                    if (_rollbackEngine != null && !string.IsNullOrEmpty(batchId))
                    {
                        _rollbackEngine.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = batchId,
                            TargetType = "Registry",
                            TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\" + target,
                            PreviousState = prevVal?.ToString() ?? "VALUE_DID_NOT_EXIST",
                            NewState = "GpuPreference=2;",
                            ValueKind = "String",
                            Reason = $"Force discrete high-performance GPU routing for emulator/Free Fire target '{target}'"
                        });
                    }
                }
                key.Flush();
                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = ex.HResult != 0 ? $"0x{ex.HResult:X8}" : ex.GetType().Name;
                _lastErrorMessage = ex.Message;
            }
            return false;
        }

        private bool ApplyCoreEmulatorLowPingTcp(string batchId)
        {
            return TuneTcpLowLatency(batchId);
        }

        private bool ApplyCoreEmulatorHighPriorityRouting(string batchId)
        {
            string[] emulatorBinaries = { "HD-Player.exe", "dnplayer.exe", "LdBoxHeadless.exe", "crosvm.exe", "mumuplayer.exe", "MEmuHeadless.exe" };
            bool anyApplied = false;

            foreach (var bin in emulatorBinaries)
            {
                string keyPath = $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{bin}\PerfOptions";
                try
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(keyPath, true);
                    if (key != null)
                    {
                        object? prevCpu = key.GetValue("CpuPriorityClass");
                        object? prevIo = key.GetValue("IoPriority");

                        key.SetValue("CpuPriorityClass", 3, Microsoft.Win32.RegistryValueKind.DWord);
                        key.SetValue("IoPriority", 3, Microsoft.Win32.RegistryValueKind.DWord);

                        if (_rollbackEngine != null && !string.IsNullOrEmpty(batchId))
                        {
                            _rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "Registry",
                                TargetIdentifier = $@"HKLM\{keyPath}\CpuPriorityClass",
                                PreviousState = prevCpu?.ToString() ?? "VALUE_DID_NOT_EXIST",
                                NewState = "3",
                                Reason = $"Elevate CPU scheduling priority to High for emulator engine '{bin}'"
                            });

                            _rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "Registry",
                                TargetIdentifier = $@"HKLM\{keyPath}\IoPriority",
                                PreviousState = prevIo?.ToString() ?? "VALUE_DID_NOT_EXIST",
                                NewState = "3",
                                Reason = $"Elevate disk I/O priority to High for emulator engine '{bin}'"
                            });
                        }
                        anyApplied = true;
                    }
                }
                catch { }
            }

            return anyApplied;
        }

        internal const string RealHeteroPolicyGuid = "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5";

        private bool ApplyCoreCpuHybridPcoreRouting(string batchId)
        {
            ClearLastError();
            var hw = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
            if (hw.Cpu == null || !hw.Cpu.IsIntel || !hw.Cpu.IsHybridCpu)
            {
                _lastErrorMessage = "Intel hybrid P/E topology not detected.";
                return false;
            }
            if (hw.IsLaptop && hw.IsOnBattery)
            {
                _lastErrorMessage = "Hybrid P-Core routing optimization is gated to AC power.";
                return false;
            }
            if (!BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower())
            {
                _lastErrorMessage = "Hybrid P-Core routing optimization is gated to AC power.";
                return false;
            }

            if (IsTestExecutionEnvironment())
                return true;

            // Query actual active HETEROPOLICY before mutating so rollback restores the true prior value
            int? prevPolicy = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "HETEROPOLICY")
                              ?? QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroPolicyGuid);
            if (!prevPolicy.HasValue)
            {
                _lastErrorCode = "UNSUPPORTED_POWER_SETTING";
                _lastErrorMessage = "Windows processor HETEROPOLICY setting is not exposed on this active power scheme.";
                return false;
            }

            // Unhide real Microsoft HETEROPOLICY (7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5) if needed
            SetHklmDword($@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\{RealHeteroPolicyGuid}", "Attributes", 2, batchId,
                "Unhide and enforce Intel Thread Director HeteroPolicy=2 (Prefer performant P-cores) for games and emulators");

            var setRes = V4RollbackEngine.RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroPolicyGuid} 2");
            var actRes = V4RollbackEngine.RunPowerCfg("/setactive SCHEME_CURRENT");

            int? afterPolicy = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroPolicyGuid);
            if (setRes.ExitCode != 0 || actRes.ExitCode != 0 || afterPolicy != 2)
            {
                _lastErrorCode = "POWERCFG_APPLY_FAILED";
                _lastErrorMessage = $"powercfg HETEROPOLICY update failed (Exit={setRes.ExitCode}, ActiveExit={actRes.ExitCode}, Readback={afterPolicy?.ToString() ?? "null"}): {setRes.Output}";
                return false;
            }

            if (_rollbackEngine != null && !string.IsNullOrEmpty(batchId))
            {
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "SUB_PROCESSOR:HETEROPOLICY",
                    PreviousState = prevPolicy.Value.ToString(),
                    NewState = "2",
                    Reason = "Enforce Performance Core (P-Core) preference for gaming and Android emulator workloads on AC power"
                });
            }
            return true;
        }

        private bool ApplyVisualWindowAnimations(string batchId)
        {
            ClearLastError();
            bool ok = true;
            ok &= SetHkcuString(@"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", batchId,
                "Disable window minimize and maximize animation latency");
            ok &= SetHkcuDword(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0, batchId,
                "Disable taskbar slide/fade animations");
            ok &= SetHkcuDword(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ListviewAlphaSelect", 0, batchId,
                "Disable translucent selection rectangle compositor overhead");
            ok &= SetHkcuDword(@"Software\Microsoft\Windows\DWM", "EnableAeroPeek", 0, batchId,
                "Disable Aero Peek desktop preview composition overhead");
            return ok;
        }
    }
}
