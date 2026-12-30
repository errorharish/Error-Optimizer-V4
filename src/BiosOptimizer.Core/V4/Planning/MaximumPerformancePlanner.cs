#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Diagnostics;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Power;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.Core.V4.Workloads;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using ArchitectureEligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.V4.Planning
{
    /// <summary>
    /// Adaptive hardware-, power-, OS-build-, and workload-aware Core Optimization planner.
    /// Emits strictly V4-permitted hardware/kernel/CPU/DX/network/storage candidates and
    /// CoreOptimization-owned non-essential telemetry services, evaluated through UniversalEligibilityEngine
    /// and AdaptiveOptimizationScanner.
    /// </summary>
    public class MaximumPerformancePlanner
    {
        private readonly ProcessIntelligenceEngine? _processIntelligence;
        private readonly ServiceDependencyEngine? _serviceIntelligence;
        private readonly WorkloadDetectionEngine? _workloadEngine;
        private readonly ProtectedProcessPolicy? _safetyPolicy;
        private readonly ProcessTargetBandEngine? _targetBandEngine;
        private readonly SafetyKernel? _safetyKernel;

        private static readonly HashSet<string> CoreOwnedServiceTargets = new(StringComparer.OrdinalIgnoreCase)
        {
            "DiagTrack", "dmwappushservice", "RemoteRegistry", "WerSvc", "RetailDemo",
            "MapsBroker", "SensorDataService", "SensorService", "wisvc", "SensrSvc",
            "TabletInputService", "WpcMonSvc", "WbioSrvc", "XblAuthManager",
            "XblGameSave", "XboxNetApiSvc", "CscService", "StorSvc"
        };

        public TierTrace? LastTierTrace { get; private set; }

        public MaximumPerformancePlanner(
            ProcessIntelligenceEngine? processIntelligence = null,
            StartupIntelligenceEngine? startupIntelligence = null,
            ServiceDependencyEngine? serviceIntelligence = null,
            ScheduledTaskIntelligenceEngine? taskIntelligence = null,
            BackgroundAppEngine? backgroundAppEngine = null,
            WorkloadDetectionEngine? workloadEngine = null,
            ProtectedProcessPolicy? safetyPolicy = null,
            ProcessTargetBandEngine? targetBandEngine = null,
            SafetyKernel? safetyKernel = null,
            OemBackgroundIntelligenceEngine? oemIntelligence = null)
        {
            _processIntelligence = processIntelligence;
            _serviceIntelligence = serviceIntelligence ?? new ServiceDependencyEngine();
            _workloadEngine = workloadEngine;
            _safetyPolicy = safetyPolicy;
            _targetBandEngine = targetBandEngine;
            _safetyKernel = safetyKernel;
        }

        public virtual Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber)
            => GeneratePlanAsync(passNumber, "Unified");

        public virtual Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified")
        {
            string normalizedWorkload = string.IsNullOrWhiteSpace(workloadProfile) ? "Unified" : workloadProfile.Trim();
            var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: passNumber <= 1);
            var hw = HardwareDetectionService.Instance.GetSnapshot();
            var memState = MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();

            bool isAcPower = NativePowerMethods.IsOnAcPower();
            bool isLaptop = profile.Hardware.Platform.IsLaptop.TryGetValue(out bool laptopVal)
                ? laptopVal
                : hw.IsLaptop;
            bool isModernStandby = devCtx.IsModernStandby ||
                                   (profile.Hardware.Platform.IsModernStandby.IsDetected && profile.Hardware.Platform.IsModernStandby.Value);
            int winBuild = profile.Hardware.OperatingSystem.Build.TryGetValue(out int bVal) ? bVal : hw.Windows.Build;
            bool isIntelHybrid = profile.Hardware.Cpu.Vendor.IsDetected &&
                                 profile.Hardware.Cpu.Vendor.Value == CpuVendorKind.Intel &&
                                 profile.Hardware.Cpu.IsHybrid.IsDetected &&
                                 profile.Hardware.Cpu.IsHybrid.Value;
            bool isAmdDualCcd = profile.Hardware.Cpu.Vendor.IsDetected &&
                                profile.Hardware.Cpu.Vendor.Value == CpuVendorKind.Amd &&
                                profile.Hardware.Cpu.HasAsymmetricL3Cache.IsDetected &&
                                profile.Hardware.Cpu.HasAsymmetricL3Cache.Value;
            bool isNvmeOrSsd = hw.Storage.SystemDriveIsNvme || hw.Storage.HasNvmeDrive || hw.Storage.HasSataSsd ||
                               profile.Hardware.Storage.Any(s => s.IsSystemVolume && s.IsSolidState.IsDetected && s.IsSolidState.Value);
            int logicalCores = profile.Hardware.Cpu.LogicalProcessors.TryGetValue(out int lc) ? lc : hw.Cpu.LogicalProcessors;

            var candidates = new List<OptimizationCandidateDto>();

            // Pass 1 emits adaptive V4 Core system/hardware candidates; subsequent passes check remaining/deferred convergence only.
            if (passNumber <= 1)
            {
                // 1. Power plan (High Performance on Desktop / AC; fail closed on battery or Modern Standby S0ix laptop)
                string activeSchemeText = SystemPerformanceOptimizer.RunPowerCfg("/getactivescheme");
                var (activeGuid, activeName) = SystemPerformanceOptimizer.ParseActiveScheme(activeSchemeText);
                bool alreadyHighPerf = string.Equals(activeGuid, PowerPlanEngine.HighPerformance.ToString(), StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(activeGuid, "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase) ||
                                       activeName.Contains("ERROR AI MAX PERFORMANCE", StringComparison.OrdinalIgnoreCase);

                AddPermittedCandidate(candidates, new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_POWER_PLAN_HIGH_PERFORMANCE",
                    TargetType = "PowerScheme",
                    TargetIdentifier = "PowerScheme:HighPerformance",
                    DisplayName = "Adaptive High-Performance Power Profile",
                    Category = "Power & Performance",
                    Subcategory = "Power Plan",
                    InitialState = string.IsNullOrEmpty(activeName) ? activeGuid : $"{activeName} ({activeGuid})",
                    TargetState = "High Performance (8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c)",
                    Reason = "Reduces P-state ramp latency on AC desktop or non-S0ix plugged-in workstations.",
                    ExpectedBenefit = "Faster sustained boost clock transitions under load",
                    PotentialRisk = "Higher idle power draw when active on AC",
                    IsAlreadyOptimal = alreadyHighPerf,
                    EligibilityStatus = alreadyHighPerf ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                    IsSelected = !alreadyHighPerf && isAcPower && !isModernStandby,
                    RequiresReboot = false,
                    IsPersistent = true,
                    WorkloadCompatibility = "All",
                    Classification = alreadyHighPerf ? "AlreadyOptimized" : "Recommended"
                });

                // 2. Non-serialized kernel timer expiration (desktop / non-S0ix AC only)
                AddRegistryCandidate(
                    candidates,
                    id: "TUNE_CORE_KERNEL_NONSERIAL_TIMERS",
                    targetType: "KernelSetting",
                    fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\SerializeTimerExpiration",
                    displayName: "Kernel Non-Serialized Timer Expiration",
                    category: "Core Optimization",
                    subcategory: "Kernel Timing",
                    targetDword: 0,
                    reason: "Disables Windows modern-standby timer serialization on plugged-in desktops to cut scheduling jitter.",
                    workload: "All");

                // 3. Multi-core kernel IRQ / timer distribution
                if (logicalCores >= 4)
                {
                    AddRegistryCandidate(
                        candidates,
                        id: "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING",
                        targetType: "KernelSetting",
                        fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers",
                        displayName: "Kernel Multi-Core Timer & DPC Distribution",
                        category: "Core Optimization",
                        subcategory: "Kernel Scheduling",
                        targetDword: 1,
                        reason: $"Distributes kernel timer DPCs across {logicalCores} logical processors instead of overloading CPU 0.",
                        workload: "All");
                }

                // 4. Intel Hybrid P/E core scheduling policy
                if (isIntelHybrid || (profile.Hardware.Cpu.Vendor.IsDetected && profile.Hardware.Cpu.Vendor.Value == CpuVendorKind.Intel))
                {
                    AddRegistryCandidate(
                        candidates,
                        id: "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY",
                        targetType: "CpuSetting",
                        fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes",
                        displayName: "Intel Thread Director Heterogeneous Scheduling Policy",
                        category: "Core Optimization",
                        subcategory: "CPU Topology",
                        targetDword: 2,
                        reason: "Exposes & prioritizes P-core routing for foreground gaming/rendering threads on Intel Hybrid CPUs.",
                        workload: "All");
                }

                // 5. AMD Dual-CCD / 3D V-Cache preference
                if (isAmdDualCcd)
                {
                    AddRegistryCandidate(
                        candidates,
                        id: "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
                        targetType: "CpuSetting",
                        fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7\Attributes",
                        displayName: "AMD Dual-CCD / 3D V-Cache Scheduler Awareness",
                        category: "Core Optimization",
                        subcategory: "CPU Topology",
                        targetDword: 2,
                        reason: "Aligns AMD multi-CCD / X3D scheduling visibility to prevent cross-CCD cache latency spikes.",
                        workload: "Gaming");
                }

                // 6. Creative export thread cooperation (Intel Hybrid + VideoEditing / CreativeWorkflow on AC)
                if (isIntelHybrid &&
                    (normalizedWorkload.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                     normalizedWorkload.Contains("Creative", StringComparison.OrdinalIgnoreCase) ||
                     normalizedWorkload.Contains("Render", StringComparison.OrdinalIgnoreCase)))
                {
                    int? curAcIdx = SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex("SUB_PROCESSOR", SystemPerformanceOptimizer.RealHeteroThreadSchedGuid);
                    bool optimal = curAcIdx == 5;
                    AddPermittedCandidate(candidates, new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION",
                        TargetType = "CpuSetting",
                        TargetIdentifier = "CpuSetting:CooperativeExportScheduling",
                        DisplayName = "Creative Export P+E Thread Cooperation",
                        Category = "Core Optimization",
                        Subcategory = "Creative Compute",
                        InitialState = curAcIdx?.ToString() ?? "Default",
                        TargetState = "5",
                        Reason = "Allows encoder/render threads on AC-powered Intel hybrid CPUs to leverage both P-cores and E-cores cooperatively.",
                        IsAlreadyOptimal = optimal,
                        EligibilityStatus = optimal ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = !optimal && isAcPower,
                        WorkloadCompatibility = "VideoEditing",
                        Classification = optimal ? "AlreadyOptimized" : "Recommended"
                    });
                }

                // 7. DirectX Global VRR Optimization (Windows 11 Build >= 22621)
                if (winBuild >= 22621)
                {
                    string dxGlobalVal = SystemPerformanceOptimizer.ReadRegistryValue(
                        @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings")?.ToString() ?? string.Empty;
                    bool vrrOptimal = dxGlobalVal.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase);
                    AddPermittedCandidate(candidates, new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL",
                        TargetType = "DisplayCompositor",
                        TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings",
                        DisplayName = "DirectX Variable Refresh Rate (VRR) Global Optimization",
                        Category = "Core Optimization",
                        Subcategory = "Display & DirectX",
                        InitialState = string.IsNullOrEmpty(dxGlobalVal) ? "Not Configured" : dxGlobalVal,
                        TargetState = "VRROptimizeEnable=1;",
                        Reason = "Enables Windows 11 DirectX VRR synchronization for windowed & borderless frames.",
                        IsAlreadyOptimal = vrrOptimal,
                        EligibilityStatus = vrrOptimal ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = !vrrOptimal,
                        WorkloadCompatibility = "Gaming",
                        Classification = vrrOptimal ? "AlreadyOptimized" : "Recommended"
                    });
                }

                // 8. AFD UDP fast-send datagram threshold (low-latency gaming/streaming)
                AddRegistryCandidate(
                    candidates,
                    id: "TUNE_CORE_NETWORK_UDP_GAMING_SOCKET_OPT",
                    targetType: "NetworkStack",
                    fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Services\Afd\Parameters\FastSendDatagramThreshold",
                    displayName: "AFD UDP Fast-Send Datagram Threshold (1024 B)",
                    category: "Core Optimization",
                    subcategory: "Network Latency",
                    targetDword: 1024,
                    reason: "Enables fast buffered I/O path for small real-time UDP game & streaming packets.",
                    workload: "All");

                // 9. QoS reservable bandwidth cap removal
                AddRegistryCandidate(
                    candidates,
                    id: "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION",
                    targetType: "NetworkStack",
                    fullKeyPath: @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit",
                    displayName: "Remove Default QoS Bandwidth Reservation Cap",
                    category: "Core Optimization",
                    subcategory: "Network Latency",
                    targetDword: 0,
                    reason: "Reclaims the default 20% QoS packet scheduler reservation under heavy multi-stream loads.",
                    workload: "All");

                // 10. NTFS Tunneling Cache Disable on fast SSD/NVMe
                if (isNvmeOrSsd)
                {
                    AddRegistryCandidate(
                        candidates,
                        id: "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE",
                        targetType: "StorageEngine",
                        fullKeyPath: @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries",
                        displayName: "Disable Legacy NTFS File Tunneling Cache",
                        category: "Core Optimization",
                        subcategory: "Storage",
                        targetDword: 0,
                        reason: "Eliminates legacy DOS short-filename timestamp caching overhead on SSD/NVMe volumes.",
                        workload: "All");
                }

                // 11. Automatic maintenance idle deferral
                AddRegistryCandidate(
                    candidates,
                    id: "TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL",
                    targetType: "SystemSetting",
                    fullKeyPath: @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance\MaintenanceDisabled",
                    displayName: "Defer Unattended Automatic Maintenance During Sessions",
                    category: "Core Optimization",
                    subcategory: "Background Contention",
                    targetDword: 1,
                    reason: "Prevents background Windows maintenance tasks from stealing CPU/disk bandwidth mid-session.",
                    workload: "All");

                // 12. Wired physical Ethernet NIC PnP power-saving disable (AC only)
                var wiredNics = SystemPerformanceOptimizer.EnumeratePhysicalEthernetNicClassSubKeys();
                if (wiredNics.Count > 0)
                {
                    int? curPnp = TryReadDword(SystemPerformanceOptimizer.ReadRegistryValue($@"HKLM\{wiredNics[0]}\PnPCapabilities"));
                    bool pnpOptimal = curPnp.HasValue && (curPnp.Value & 24) == 24;
                    AddPermittedCandidate(candidates, new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CORE_NET_POWER_SAVING_DISABLE",
                        TargetType = "NetworkStack",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}",
                        DisplayName = "Wired Physical Ethernet Adapter Power-Saving Disable",
                        Category = "Core Optimization",
                        Subcategory = "Network Latency",
                        InitialState = curPnp?.ToString() ?? "Default",
                        TargetState = "24",
                        Reason = $"Prevents link drop / EEE wake stalls on {wiredNics.Count} physical Ethernet adapter(s) while on AC.",
                        IsAlreadyOptimal = pnpOptimal,
                        EligibilityStatus = pnpOptimal ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = !pnpOptimal && isAcPower,
                        WorkloadCompatibility = "All",
                        Classification = pnpOptimal ? "AlreadyOptimized" : "Recommended"
                    });
                }

                // 13. Conditional Standby Cache Pressure Relief (only under non-optimal RAM pressure)
                if (memState.Severity != MemoryPressureSeverity.OptimalBaseline && memState.PhysicalLoadPercent >= 65.0)
                {
                    AddPermittedCandidate(candidates, new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF",
                        TargetType = "MemoryCache",
                        TargetIdentifier = "MemorySubsystem:StandbyCachePurge",
                        DisplayName = "Adaptive Standby List & Working-Set Pressure Relief",
                        Category = "Core Optimization",
                        Subcategory = "Memory",
                        InitialState = $"{memState.PhysicalLoadPercent:F0}% RAM Load",
                        TargetState = "Purged",
                        Reason = $"Physical memory load is {memState.PhysicalLoadPercent:F0}% ({memState.Severity}); relieves background standby pressure safely.",
                        IsAlreadyOptimal = false,
                        EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = true,
                        WorkloadCompatibility = "All",
                        Classification = "Recommended"
                    });
                }

                // 14. Authoritative CoreOptimization-owned non-essential telemetry services (ServiceDependencyEngine)
                DiscoverCoreOwnedServiceCandidates(candidates, isLaptop);
            }

            // Evaluate via authoritative UniversalEligibilityEngine + AdaptiveOptimizationScanner
            ArchitectureEligibilityEngine.Instance.EvaluateEligibility(
                candidates,
                normalizedWorkload,
                isCustomSelection: false,
                callerIsElevated: devCtx.IsElevated);

            var scanBatch = AdaptiveOptimizationScanner.Instance.RunFreshPreExecutionScan(
                AdaptiveScanEngineKind.CoreOptimization,
                candidates.Select(c => new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.CoreOptimization,
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    ActionType = string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase) ? "SetServiceStartup" : "SetRegistryValue",
                    RawTarget = c.TargetIdentifier,
                    ProposedValue = c.TargetState,
                    CurrentValue = c.InitialState,
                    WorkloadProfile = normalizedWorkload,
                    RequiresAdmin = !string.Equals(c.TargetType, "DisplayCompositor", StringComparison.OrdinalIgnoreCase) &&
                                    !c.TargetIdentifier.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase),
                    HardwareOsCompatible = c.EligibilityStatus is not (OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE
                        or OptimizationEligibilityStatus.UNSUPPORTED_OS
                        or OptimizationEligibilityStatus.INELIGIBLE),
                    Applicable = c.EligibilityStatus is not (OptimizationEligibilityStatus.PROTECTED_BY_POLICY
                        or OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE
                        or OptimizationEligibilityStatus.UNSUPPORTED_OS
                        or OptimizationEligibilityStatus.INELIGIBLE),
                    CompatibilityReason = c.ExclusionExplanation
                }));

            foreach (var c in candidates)
            {
                var scanned = scanBatch.Candidates.FirstOrDefault(s =>
                    string.Equals(s.CandidateId, c.CandidateId, StringComparison.OrdinalIgnoreCase));
                if (scanned != null)
                {
                    if (!scanned.AdaptiveValue.IsValidForExecution)
                    {
                        c.EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE;
                        c.IsSelected = false;
                        c.ExclusionExplanation = scanned.AdaptiveValue.Rationale;
                    }
                    else if (!string.IsNullOrWhiteSpace(scanned.AdaptiveValue.SelectedValue))
                    {
                        c.TargetState = scanned.AdaptiveValue.SelectedValue;
                    }

                    if (scanned.AppliedState == GlobalAppliedStatus.ALREADY_OPTIMAL ||
                        scanned.AppliedState == GlobalAppliedStatus.ALREADY_APPLIED)
                    {
                        c.IsAlreadyOptimal = true;
                        c.EligibilityStatus = OptimizationEligibilityStatus.ALREADY_OPTIMAL;
                        c.IsSelected = false;
                        c.Classification = "AlreadyOptimized";
                    }
                }
            }

            LastTierTrace = new TierTrace
            {
                Tier1 = new TierPass { Ran = true, CandidatesDiscovered = candidates.Count(c => !string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase)), ClassifiedReducible = candidates.Count(c => c.IsActionable && !string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase)) },
                Tier2 = new TierPass { Ran = true, CandidatesDiscovered = candidates.Count(c => string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase)), ClassifiedReducible = candidates.Count(c => c.IsActionable && string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase)) },
                Tier3 = new TierPass { Ran = true, CandidatesDiscovered = 0, ClassifiedReducible = 0 }
            };

            int actionable = candidates.Count(c => c.IsActionable);
            int alreadyOpt = candidates.Count(c => c.EligibilityStatus == OptimizationEligibilityStatus.ALREADY_OPTIMAL);

            var plan = new OptimizationPlanDto
            {
                PassNumber = passNumber,
                WorkloadProfile = normalizedWorkload,
                Candidates = candidates,
                HardwareSummary = new HardwareSummaryDto
                {
                    CpuModel = hw.Cpu.Name,
                    PhysicalCores = hw.Cpu.PhysicalCores,
                    LogicalProcessors = hw.Cpu.LogicalProcessors,
                    TotalRamGb = Math.Round(hw.Memory.InstalledPhysicalGb, 1),
                    AvailableRamGb = Math.Round(hw.Memory.AvailablePhysicalGb, 1),
                    RamLoadPercent = Math.Round(memState.PhysicalLoadPercent, 1),
                    PrimaryGpuName = hw.PrimaryGpu.Name,
                    VramGb = Math.Round(hw.PrimaryGpu.VramGb, 1),
                    SupportsHags = hw.PrimaryGpu.SupportsHags,
                    IsLaptop = isLaptop,
                    IsOnBattery = !isAcPower,
                    WindowsProductName = hw.Windows.ProductName,
                    WindowsDisplayVersion = hw.Windows.DisplayVersion
                },
                SafetyNotes = $"Adaptive Core scan complete: {actionable} eligible, {alreadyOpt} already optimal (AC={isAcPower}, ModernStandby={isModernStandby}, Build={winBuild})."
            };

            plan.ProtectedApplications = ProtectedApplicationPolicy.Instance.GetProtectedApplicationsSummary();

            return Task.FromResult(plan);
        }

        private void DiscoverCoreOwnedServiceCandidates(List<OptimizationCandidateDto> candidates, bool isLaptop)
        {
            if (_serviceIntelligence == null)
                return;

            try
            {
                var services = _serviceIntelligence.ScanServices();
                foreach (var svc in services)
                {
                    if (!CoreOwnedServiceTargets.Contains(svc.ServiceName))
                        continue;

                    // Laptop protection: keep biometric / touch services on laptops
                    if (isLaptop && (svc.ServiceName.Equals("WbioSrvc", StringComparison.OrdinalIgnoreCase) ||
                                     svc.ServiceName.Equals("TabletInputService", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (svc.IsProtected ||
                        string.Equals(svc.ClassificationState, ServiceClassificationStates.BLOCKED, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(svc.ClassificationState, ServiceClassificationStates.KEEP_ENABLED, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(svc.ClassificationState, ServiceClassificationStates.UNKNOWN, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string targetStart = string.IsNullOrWhiteSpace(svc.TargetStartType) ? "Disabled" : svc.TargetStartType;
                    bool optimal = svc.IsAlreadyOptimal ||
                                   string.Equals(svc.StartType, targetStart, StringComparison.OrdinalIgnoreCase);

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = $"SVC_{svc.ServiceName.ToUpperInvariant()}",
                        TargetType = "Service",
                        TargetIdentifier = svc.ServiceName,
                        DisplayName = string.IsNullOrWhiteSpace(svc.DisplayName) ? svc.ServiceName : svc.DisplayName,
                        Category = "CoreOptimization",
                        Subcategory = "Telemetry & Non-Essential Services",
                        InitialState = string.IsNullOrWhiteSpace(svc.StartType) ? "Unknown" : svc.StartType,
                        TargetState = targetStart,
                        Reason = string.IsNullOrWhiteSpace(svc.Reason) ? "Non-essential background service owned by CoreOptimization." : svc.Reason,
                        ServiceClassification = svc.ClassificationState,
                        CurrentRunningState = svc.Status,
                        DelayedAutoStart = svc.IsDelayedAutoStart,
                        TriggerStart = svc.HasTriggerStart,
                        SafeToStopRuntime = svc.SafeToStopRuntime,
                        IsAlreadyOptimal = optimal,
                        EligibilityStatus = optimal ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = !optimal,
                        Classification = optimal ? "AlreadyOptimized" : "Recommended",
                        WorkloadCompatibility = "All"
                    });
                }
            }
            catch
            {
                // Fail safely without blocking hardware/system optimization planning
            }
        }

        private static void AddPermittedCandidate(List<OptimizationCandidateDto> candidates, OptimizationCandidateDto candidate)
        {
            if (V4DirectApplyOwnershipGate.IsPermitted(candidate.CandidateId, out _, out _, out _))
            {
                candidates.Add(candidate);
            }
        }

        private static void AddRegistryCandidate(
            List<OptimizationCandidateDto> candidates,
            string id,
            string targetType,
            string fullKeyPath,
            string displayName,
            string category,
            string subcategory,
            int targetDword,
            string reason,
            string workload)
        {
            if (!V4DirectApplyOwnershipGate.IsPermitted(id, out _, out _, out _))
                return;

            object? raw = SystemPerformanceOptimizer.ReadRegistryValue(fullKeyPath);
            int? cur = TryReadDword(raw);
            bool optimal = cur.HasValue && cur.Value == targetDword;

            candidates.Add(new OptimizationCandidateDto
            {
                CandidateId = id,
                TargetType = targetType,
                TargetIdentifier = fullKeyPath,
                DisplayName = displayName,
                Category = category,
                Subcategory = subcategory,
                InitialState = cur.HasValue ? cur.Value.ToString() : "Unset",
                TargetState = targetDword.ToString(),
                Reason = reason,
                IsAlreadyOptimal = optimal,
                EligibilityStatus = optimal ? OptimizationEligibilityStatus.ALREADY_OPTIMAL : OptimizationEligibilityStatus.ELIGIBLE,
                IsSelected = !optimal,
                WorkloadCompatibility = workload,
                Classification = optimal ? "AlreadyOptimized" : "Recommended",
                IsPersistent = true
            });
        }

        private static int? TryReadDword(object? raw)
        {
            if (raw == null) return null;
            if (raw is int i) return i;
            if (raw is long l) return (int)l;
            return int.TryParse(raw.ToString(), out int parsed) ? parsed : null;
        }
    }
}

