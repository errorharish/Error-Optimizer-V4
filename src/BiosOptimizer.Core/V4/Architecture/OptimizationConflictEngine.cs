#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Detects and resolves conflicts between workload profiles, environmental states (AC/Battery),
    /// and mutually exclusive optimization settings.
    /// </summary>
    public sealed class OptimizationConflictEngine
    {
        private static readonly Lazy<OptimizationConflictEngine> _instance = new(() => new OptimizationConflictEngine());
        public static OptimizationConflictEngine Instance => _instance.Value;

        /// <summary>
        /// Single source of truth for optimization IDs whose Windows mutation is source-confirmed
        /// regressive, synthetic, or security-weakening. Consumed by UniversalEligibilityEngine (planning),
        /// MaximumPerformancePlanner (classification), SystemPerformanceOptimizer (execution), and
        /// profile/recommendation routes so no alternate path can re-apply them.
        /// </summary>
        private static readonly HashSet<string> EliminatedRegressiveCandidateIds = new(StringComparer.OrdinalIgnoreCase)
        {
            // GPU / DWM / timer / memory baseline (P0-P5 remediation)
            "TUNE_REG_DISABLE_PAGING_EXEC", "rec.reg.disable_paging_exec",
            "rec.reg.large_system_cache", "TUNE_REG_LARGE_SYSTEM_CACHE",
            "TUNE_GPU_NVIDIA_POWERMIZER", "TUNE_GPU_DWM_PRESENTATION",
            "TUNE_SYSTEM_HIGH_PRECISION_TIMER", "TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT",
            "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT",
            // Complete-elimination pass: Core (MaximumPerformancePlanner / SystemPerformanceOptimizer)
            "TUNE_MEMORY_COMPRESSION_TUNING",              // DisablePagingCombining=1 (non-existent MM value)
            "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING",     // kernel\DistributeTimers=1
            "TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD", // Executive\AdditionalCriticalWorkerThreads=2
            "TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST", // Executive\AdditionalWorkerThreads=16
            "TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN",    // HKCU BackgroundAccessApplications\GlobalUserDisabled=1
            "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF", "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY", // PowerThrottlingOff=1
            "TUNE_STORAGE_SSD_PREFETCH_DISABLE",           // EnablePrefetcher=0
            "TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST",    // undocumented D3D12HardwareScheduling
            "TUNE_CORE_MEMORY_DIRTY_PAGE_WRITEBACK_PACING", "TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING",
            "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK", "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION",
            // Profiles / recommendations / catalog routes to the same targets
            "rec.profile.normal.bg_apps", "normal.power.background_app_throttling",
            "pro.memory.compression_tuning", "pro.kernel.system_worker_threads_increase",
            "pro.system.kernel_dpc_watchdog", "CPU.KERNEL_DPC_WATCHDOG_LATENCY",
            "biossafe.cpu.virtualization_guidance", "biossafe.pcie.rebar_readiness", "emu.tcp.nodelay",
            // Profile entries whose targets HardProtectRegistry blocks (GPU driver/NVTweak, WDDM scheduler,
            // kernel memory, storage/PnP timeouts, global TCP, CPU speculative-execution mitigations)
            "maxperf.input.usb_polling_rate_jitter_shield", "maxperf.memory.zero_page_thread_priority_adjust",
            "maxperf.gpu.wddm_scheduler_priority_boost", "maxperf.gpu.nv_low_latency_mode", "maxperf.gpu.nv_max_frame_rate",
            "maxperf.gpu.nv_threaded_optimization", "maxperf.gpu.nv_power_management_mode", "maxperf.gpu.hags_latency_yield",
            "maxperf.storage.storport_idle_timeout", "normal.system.pnp_wait_time", "normal.storage.disk_timeout_flush",
            "pro.network.tcp_ack_frequency_interactive", "pro.network.tcp_del_ack_ticks_calibrate",
            "pro.gpu.dxgi_swapchain_latency_cap", "pro.security.mitigation_options_process_level_check",
            "ultimate.security.spectre_meltdown_performance_audit", "ultimate.storage.bypassio_stack_optimization",
            // stornvme driver parameters (protected kernel storage infrastructure)
            "maxperf.storage.storport_queue_depth_max", "pro.storage.nvme_command_completion_coalescing",
            "pro.storage.nvme_io_polling_timeout", "ultimate.storage.nvme_command_timeout",
            "ultimate.storage.storport_idle_power_state_disable", "ultimate.storage.nvme_flush_bypass",
            // U3 (moderate-evidence review): BLOCKED on every route
            "TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION", "GPU.TDR_DELAY_EXTENSION", "apex.gpu.tdr_extension",
            "pro.gpu.tdr_delay_extension", "ultimate.gpu.tdr", "topaz.gpu.tdr",               // TdrDelay
            "TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE", "pro.storage.nvme_io_queue_optimization", // NtfsMemoryUsage=2
            "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE",                                   // MaximumTunnelEntries=0
            "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION",                                          // Psched NonBestEffortLimit
            // U4: Xbox Game Bar package removal (non-reversible functional regression); Game DVR stays reversible elsewhere
            "debloat.appx.xbox_gamebar", "rec.debloat.xbox_gamebar", "debloat.xbox_gamebar.safe_overlay_removal",
            // Global regression elimination pass: synthetic, throughput-capping, FSE/D3Cold-breaking, and preemption-harmful targets
            "apex.network.tcp_autotuning",
            "maxperf.memory.memorycompression", "maxperf.cpu.core_affinity_ccd0_vcache",
            "maxperf.creative.disk_io_priority_high", "maxperf.workload.creative_render_io_stream",
            "maxperf.display.fullscreen_optimizations_global_lock", "maxperf.storage.write_cache_buffer_flush_optimize",
            "maxperf.gpu.amd_powerplay_profile_prefer_3d", "maxperf.power.processor_idle_demote_threshold_zero",
            "maxperf.network.tcp_nodelay_gaming", "maxperf.network.tcp_nodelay_gaming_stack",
            "ultimate.memory.hardware_dirty_page_flush_pacing", "ultimate.system.device_idle_d3cold_disable_ac",
            "ultimate.scheduler.kernel_quantum_foreground_lock", "ultimate.memory.standby_cache_auto_purge_gaming",
            "ultimate.cpu.cpu_sets_system_daemon_isolation", "ultimate.memory.third_level_data_cache_alignment",
            "ultimate.kernel.memory_low_commit_boost", "ultimate.kernel.thread_quantum_fixed",
            "ultimate.network.direct_cache_access", "ultimate.network.net_dma",
            "ultimate.gpu.res_bar_directx_acceleration", "ultimate.storage.rebar_bar_size_reserve",
            "ultimate.kernel.additional_delayed_worker_threads", "ultimate.memory.dynamic_working_set_compression_demote",
            "ultimate.cpu.processor_cpu_sets_isolation",
            "pro.emulator.session_memory_trim", "pro.network.autotuning", "aaa.gamebar.fse", "emu.ifeo.priority",
            "tweak.gpu.preemption", "tweak.storage.nvme_storport_idle", "tweak.io.priority_boost"
        };

        public static IReadOnlyCollection<string> EliminatedCandidateIds => EliminatedRegressiveCandidateIds;

        public static bool IsEliminatedRegressiveCandidate(string? candidateId, out string reason)
        {
            if (!string.IsNullOrWhiteSpace(candidateId) && EliminatedRegressiveCandidateIds.Contains(candidateId.Trim()))
            {
                reason = $"'{candidateId}' conflicts with stable Windows GPU/Memory/Timer/Scheduler/Security baseline and is blocked fail-closed.";
                return true;
            }
            reason = string.Empty;
            return false;
        }

        public bool HasConflict(
            string candidateId,
            string workloadProfile,
            bool isAcPower,
            out string conflictReason)
        {
            conflictReason = string.Empty;

            // 1. Creative Rendering vs Gaming Quantum Conflict
            if (candidateId == "TUNE_WIN32_PRIORITY" ||
                candidateId == "CPU.WIN32_PRIORITY_SEPARATION" ||
                candidateId == "val.cpu.priority_separation")
            {
                if (workloadProfile.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                    workloadProfile.Equals("CreativeWorkflow", StringComparison.OrdinalIgnoreCase))
                {
                    if (candidateId == "val.cpu.priority_separation")
                    {
                        conflictReason = "Creative workflows use balanced 0x18 (24) foreground quantum rather than aggressive gaming 0x26/0x28 boost.";
                        return true;
                    }
                }
            }

            // 2. Mobile Battery vs High Performance / Core Unparking Power Scheme
            if (!isAcPower && (candidateId == "TUNE_POWER_PLAN_HIGH_PERFORMANCE" ||
                              candidateId == "TUNE_POWER_CORE_PARKING_UNPARK" ||
                              candidateId == "TUNE_CPU_CORE_PARKING_DISABLE" ||
                              candidateId == "TUNE_CPU_ENERGY_PERF_PREFERENCE" ||
                              candidateId == "TUNE_POWER_DISABLE_SLEEP_AC" ||
                              candidateId == "opt.ultimate.core_unparking"))
            {
                conflictReason = "Conflicts with battery power conservation state.";
                return true;
            }

            // 3. Creative Render Disk I/O vs Gaming / System Realtime Buffers
            if (candidateId == "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY" &&
                workloadProfile.Equals("Gaming", StringComparison.OrdinalIgnoreCase))
            {
                conflictReason = "Creative render I/O prioritization is inactive during gaming workloads.";
                return true;
            }

            // 3b. Hybrid P-Core Exclusive Bias (HETEROPOLICY=2) vs Creative / Multi-Core / Unified Cooperative Scheduling
            if (candidateId.Equals("TUNE_CORE_CPU_HYBRID_PCORE_ROUTING", StringComparison.OrdinalIgnoreCase) &&
                !workloadProfile.Equals("Gaming", StringComparison.OrdinalIgnoreCase) &&
                !workloadProfile.Equals("CompetitiveEsports", StringComparison.OrdinalIgnoreCase) &&
                !workloadProfile.Equals("StandardGaming", StringComparison.OrdinalIgnoreCase) &&
                !workloadProfile.Equals("Emulator", StringComparison.OrdinalIgnoreCase))
            {
                conflictReason = "Hybrid P-Core preference conflicts with multi-core cooperative Thread Director scheduling for creative, streaming, and general workloads.";
                return true;
            }

            // 4. Regressive / conflicting kernel, GPU, memory, input & timer policies fail closed across catalogs
            if (IsEliminatedRegressiveCandidate(candidateId, out conflictReason))
            {
                return true;
            }

            // 5. Input buffer shrinking (<100) conflicts with USB/HID packet preservation
            if (candidateId.Contains("QUEUE_SIZE_20", StringComparison.OrdinalIgnoreCase) ||
                candidateId.Contains("mouhid_length", StringComparison.OrdinalIgnoreCase) ||
                candidateId.Contains("kbdhid_length", StringComparison.OrdinalIgnoreCase))
            {
                conflictReason = "Sub-100 input queue buffers cause cursor/keystroke loss and conflict with USB/HID queue stability.";
                return true;
            }

            return false;
        }
    }
}
