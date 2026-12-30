# Phase 5 — Adaptive Catalog Assessment

Scope: V4 Core Optimization candidates (`MaximumPerformancePlanner`), their apply handlers (`SystemPerformanceOptimizer.ApplySingleCandidate`), the authoritative configuration sources (`GlobalSystemSettingRegistry`, `MachineRegistryValueEngine`, `OptimizationCatalog`), and the Phase 2 strategy rules (`AdaptiveStrategyEngine`). Inspection only; no host was profiled or modified.

Evidence standard: a configuration alternative is accepted only if it already exists in an authoritative, documented project source (profile-dependent policy, catalog metadata with an evidence source, or documented Windows semantics) **and** the selection input is verifiable (selected workload or Detected hardware evidence). Nothing new is invented.

## 1. Optimizations requiring adaptive configuration

| Candidate | Current value & source | Adaptive input | Evidence for alternatives | Decision |
|---|---|---|---|---|
| `TUNE_WIN32_PRIORITY` (Win32PrioritySeparation) | Executor hard-codes `38` (0x26) for every workload except the strings `VideoEditing`/`CreativeWorkflow` (`24`, 0x18). The planner independently treats `2` or `38` as already optimal and never proposes `24`. | Selected workload (no hardware dependency; `MachineRegistryValueEngine` documents the value as unified across desktop/mobile). | `GlobalSystemSettingRegistry` policy for this target is **profile-dependent** with documented values: Gaming `38`, Creative `24`, Emulator `26`, Desktop `2` (Windows client default), rationale from NT quantum semantics. `OptimizationCatalog` `CPU.QUANTUM_CREATIVE_RENDERING` (evidence source: *Windows Internals*) states `24` applies to video editing **and 3D rendering**. | **Implement.** One selector maps General→Desktop (2), Gaming→Gaming (38), Editing/Rendering→Creative (24); every other profile (Unified, Emulator, Streaming, unknown) keeps today's approved value (38) and today's planner behaviour. Planner target/optimality and executor write use the same selector. Defects fixed: Rendering and General currently receive the gaming foreground boost; Editing is never proposed its documented value. |
| `TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION` | Hetero policy `0` via powercfg. Planner gate: Intel **and** hybrid P/E **and** not on battery **and** VideoEditing/CreativeWorkflow. Phase 2 rule only checked the workload (and also allowed Rendering). Apply handler recognises only the strings `VideoEditing`/`CreativeWorkflow`. | Detected CPU vendor + exact hybrid topology, verified AC, Editing workload. | Candidate metadata `WorkloadCompatibility = "VideoEditing, CreativeWorkflow"`; planner `isHeteroEligible`. | **Implement (rule correction).** Strategy rule now mirrors the authoritative gate (Intel, hybrid, AC, Editing only). Apply handler accepts the Editing aliases the strategy accepts. No value change. |

## 2. Optimizations that remain unchanged (single documented value; already hardware-gated)

- `TUNE_GPU_HAGS` (HwSchMode=2): only one valid enabled value; gated by OS feature, WDDM ≥ 2.7, ≥ 6 GB VRAM, delegated to `GpuRegistryValueEngine`.
- `TUNE_MMCSS_RESPONSIVENESS` (10), `TUNE_NETWORK_THROTTLING`: not profile-dependent in `GlobalSystemSettingRegistry`; single documented value.
- Intel hybrid (`TUNE_CPU_INTEL_THREAD_DIRECTOR`, `TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY`, `TUNE_CORE_CPU_HYBRID_PCORE_ROUTING`), AMD asymmetric L3 (`TUNE_CPU_AMD_3D_VCACHE`): applicability is hardware-adaptive (Phase 2); values are fixed policy indices.
- Power (`TUNE_POWER_*`), `TUNE_POWER_DISABLE_SLEEP_AC`: applicability adapts to battery/AC; no documented alternative values.
- Storage (`TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT`, `…BYPASSIO…`, `TUNE_STORAGE_DISABLE_8DOT3`, `…LAST_ACCESS`, `TUNE_STORAGE_TRIM_ENABLE`): applicability adapts to detected technology; single values.
- VRR / flip model / Agility (`TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL`, `TUNE_GPU_DXGI_FLIP_MODEL_VRR`, `TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS`): applicability adapts to OS build/WDDM; single values.
- Memory pressure (`TUNE_STANDBY_CACHE_PURGE`, `…STANDBY_DYNAMIC_PRESSURE_RELIEF`, `…MEM_STANDBY_CACHE_PRESSURE_RELIEF`): decided at runtime by `MemoryPressureIntelligenceEngine`; no RAM-capacity thresholds may be added.
- Gaming network (`TUNE_NET_LOW_LATENCY_ACK`, `TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE`) and `TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY`: workload applicability only.
- Eliminated regressive candidates (PowerMizer, SSD prefetch, X3D scheduler lock, CPU Sets isolation, TDR, …): remain blocked by the shared eliminated set.

## 3. Deferred — evidence insufficient

| Candidate / setting | Alternative that exists | Missing evidence |
|---|---|---|
| Win32PrioritySeparation for **Emulator** (`26`) and **Streaming** | Registry declares Emulator `26`; no Streaming value. | Emulator/Streaming are outside the four validated workloads; changing them alters current behaviour without a validated requirement. Needs a workload definition and documented scheduling requirement. |
| `MouseDataQueueSize` / `KeyboardDataQueueSize` profiles (`20` / `200` / `100`) | Input-category profile values. | Device report rate (polling Hz) is not detected; different category (Input Optimizer). Needs HID report-rate evidence. |
| `SVC:WSEARCH` `LowEndRescue` (Disabled) | Service profile. | Would require a "low-end" RAM/storage threshold (finite capacity assumption, forbidden) and touches a service. |
| Power plan variant (High Performance vs Ultimate vs vendor plans) | None documented in authoritative sources. | Needs documented per-platform power-plan requirements. |
| `TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC` alternative EPP values | None documented. | Needs vendor-documented EPP guidance per CPU capability (CPPC exposure is not detected). |
| GPU architecture-dependent settings | — | No OS API for GPU microarchitecture (Phase 1: Unsupported). |

## 4. Evidence required per implemented alternative

- **Win32PrioritySeparation**: (a) `GlobalSystemSettingRegistry` policy present, profile-dependent, value parses as DWORD and is one of the declared profile values; (b) the selected workload maps to exactly one declared profile key. If (a) fails the candidate fails closed (not applied). No hardware evidence is required or used.
- **Creative export cooperation**: Detected CPU vendor Intel (CPUID), exact hybrid topology, Detected AC power, Editing workload. Missing/stale/contradictory evidence → Deferred.
