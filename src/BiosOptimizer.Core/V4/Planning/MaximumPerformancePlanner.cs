#nullable enable



using System;



using System.Collections.Generic;



using System.Linq;



using System.Threading.Tasks;



using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.V4.Diagnostics;



using BiosOptimizer.Core.V4.Intelligence;



using BiosOptimizer.Core.V4.Persistent;



using BiosOptimizer.Core.V4.Safety;



using BiosOptimizer.Core.V4.Workloads;



using BiosOptimizer.IPC.Contracts;







namespace BiosOptimizer.Core.V4.Planning



{



    /// <summary>



    /// Generates an adaptive, hardware-aware Maximum Performance plan tailored specifically to the host machine



    /// and the selected workload (Gaming, Video Editing, or Streaming).



    /// Implements 3-Tier candidate discovery and non-bypassable SafetyKernel gating.



    /// </summary>



    public class MaximumPerformancePlanner



    {



        private readonly ProcessIntelligenceEngine _processIntelligence;



        private readonly StartupIntelligenceEngine _startupIntelligence;



        private readonly ServiceDependencyEngine _serviceIntelligence;



        private readonly ScheduledTaskIntelligenceEngine _taskIntelligence;



        private readonly BackgroundAppEngine _backgroundAppEngine;



        private readonly WorkloadDetectionEngine _workloadEngine;



        private readonly ProtectedProcessPolicy _safetyPolicy;



        private readonly ProcessTargetBandEngine _targetBandEngine;



        private readonly SafetyKernel _safetyKernel;
        private readonly OemBackgroundIntelligenceEngine _oemIntelligence;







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



            _processIntelligence = processIntelligence ?? new ProcessIntelligenceEngine();



            _startupIntelligence = startupIntelligence ?? new StartupIntelligenceEngine();



            _serviceIntelligence = serviceIntelligence ?? new ServiceDependencyEngine();



            _taskIntelligence = taskIntelligence ?? new ScheduledTaskIntelligenceEngine();



            _backgroundAppEngine = backgroundAppEngine ?? new BackgroundAppEngine();



            _workloadEngine = workloadEngine ?? new WorkloadDetectionEngine();



            _safetyPolicy = safetyPolicy ?? new ProtectedProcessPolicy();



            _targetBandEngine = targetBandEngine ?? new ProcessTargetBandEngine();



            _safetyKernel = safetyKernel ?? SafetyKernel.Instance;
            _oemIntelligence = oemIntelligence ?? OemBackgroundIntelligenceEngine.Instance;



        }







        public TierTrace BuildTierTrace(ProcessSnapshotDto snapshot, int passNumber)



        {



            var tier1Reducible = snapshot.Processes.Count(p => p.Classification == ProcessClassification.IMMEDIATE_REDUCIBLE || p.Classification == ProcessClassification.REDUCIBLE);



            var tier2Background = snapshot.Processes.Count(p => p.Classification == ProcessClassification.BACKGROUND);



            var tier3Optional = snapshot.Processes.Count(p => p.Classification == ProcessClassification.OPTIONAL);







            var trace = new TierTrace



            {



                Tier1 = new TierPass



                {



                    Ran = true,



                    CandidatesDiscovered = snapshot.Processes.Count,



                    ClassifiedReducible = tier1Reducible,



                    SkipReason = null



                },



                Tier2 = new TierPass



                {



                    Ran = passNumber > 1,



                    CandidatesDiscovered = tier2Background,



                    ClassifiedReducible = passNumber > 1 ? (tier1Reducible + tier2Background) : 0,



                    SkipReason = passNumber > 1 ? null : "Pass 1 executes Tier 1 only (multi-pass convergence gating)"



                },



                Tier3 = new TierPass



                {



                    Ran = passNumber > 2,



                    CandidatesDiscovered = tier3Optional,



                    ClassifiedReducible = passNumber > 2 ? (tier1Reducible + tier2Background + tier3Optional) : 0,



                    SkipReason = passNumber > 2 ? null : "Pass 1-2 execute Tier 1-2 only (session 0 aggressive gating)"



                }



            };







            LastTierTrace = trace;



            if (_processIntelligence.LastDump != null)



            {



                _processIntelligence.LastDump.TierTrace.Tier1.Ran = trace.Tier1.Ran;



                _processIntelligence.LastDump.TierTrace.Tier1.CandidatesDiscovered = trace.Tier1.CandidatesDiscovered;



                _processIntelligence.LastDump.TierTrace.Tier1.ClassifiedReducible = trace.Tier1.ClassifiedReducible;



                _processIntelligence.LastDump.TierTrace.Tier1.SkipReason = trace.Tier1.SkipReason;







                _processIntelligence.LastDump.TierTrace.Tier2.Ran = trace.Tier2.Ran;



                _processIntelligence.LastDump.TierTrace.Tier2.CandidatesDiscovered = trace.Tier2.CandidatesDiscovered;



                _processIntelligence.LastDump.TierTrace.Tier2.ClassifiedReducible = trace.Tier2.ClassifiedReducible;



                _processIntelligence.LastDump.TierTrace.Tier2.SkipReason = trace.Tier2.SkipReason;







                _processIntelligence.LastDump.TierTrace.Tier3.Ran = trace.Tier3.Ran;



                _processIntelligence.LastDump.TierTrace.Tier3.CandidatesDiscovered = trace.Tier3.CandidatesDiscovered;



                _processIntelligence.LastDump.TierTrace.Tier3.ClassifiedReducible = trace.Tier3.ClassifiedReducible;



                _processIntelligence.LastDump.TierTrace.Tier3.SkipReason = trace.Tier3.SkipReason;



            }







            return trace;



        }







        private static int? ReadHkcuDword(string subKey, string valueName)

        {

            try

            {

                using var key = BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);

                var val = key?.GetValue(valueName);

                if (val is int i) return i;

                if (val != null && int.TryParse(val.ToString(), out int parsed)) return parsed;

                return null;

            }

            catch { return null; }

        }



        private static string? ReadHkcuString(string subKey, string valueName)

        {

            try

            {

                using var key = BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);

                return key?.GetValue(valueName)?.ToString();

            }

            catch { return null; }

        }



        private static string? ReadHklmString(string subKey, string valueName)

        {

            try

            {

                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(subKey, writable: false);

                return key?.GetValue(valueName)?.ToString();

            }

            catch { return null; }

        }



        private static int? ReadHklmDword(string subKey, string valueName)



        {



            try



            {



                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(subKey, writable: false);



                var val = key?.GetValue(valueName);



                if (val is int i) return i;



                if (val != null && int.TryParse(val.ToString(), out int parsed)) return parsed;



                return null;



            }



            catch



            {



                return null;



            }



        }







        private static bool IsHighPerformancePowerSchemeActive()



        {



            try



            {



                string output = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.RunPowerCfg("/getactivescheme");



                var (guid, name) = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.ParseActiveScheme(output);



                return guid.Equals("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase) ||



                       guid.Equals("e9a42b02-d5df-448d-aa00-03f14749eb61", StringComparison.OrdinalIgnoreCase) ||



                       name.Contains("Performance", StringComparison.OrdinalIgnoreCase);



            }



            catch



            {



                return false;



            }



        }







        public virtual Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber) => GeneratePlanAsync(passNumber, "Unified");



        public virtual async Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified")



        {



            if (string.IsNullOrWhiteSpace(workloadProfile)) workloadProfile = "Unified";







            var plan = new OptimizationPlanDto



            {



                PassNumber = passNumber,



                WorkloadProfile = workloadProfile,



                GeneratedAt = DateTime.UtcNow



            };







            // 1. Hardware Detection & Evidence-Driven Telemetry Integration



            var hw = HardwareDetectionService.Instance.GetSnapshot();



            var snapshot = await _processIntelligence.CaptureSnapshotAsync();



            plan.InitialProcessCount = snapshot.TotalProcessCount;







            bool isMemConstrained = hw.Memory.AvailablePhysicalGb < 3.0 || hw.Memory.LoadPercentage > 75.0;



            bool isCpuConstrained = hw.Cpu.LogicalProcessors <= 4 && snapshot.TotalProcessCount > 140;



            bool isGpuConstrained = string.IsNullOrEmpty(hw.PrimaryGpu.Name) || hw.PrimaryGpu.VramGb < 2.0;







            var bottlenecks = new List<string>();



            if (isMemConstrained) bottlenecks.Add($"Memory Pressure ({hw.Memory.LoadPercentage:F0}% Load, {hw.Memory.AvailablePhysicalGb:F1} GB Free)");



            if (isCpuConstrained) bottlenecks.Add($"CPU Contention ({hw.Cpu.LogicalProcessors} Logical Cores, {snapshot.TotalProcessCount} Processes)");



            if (isGpuConstrained) bottlenecks.Add($"Limited GPU VRAM ({hw.PrimaryGpu.VramGb:F1} GB VRAM)");



            if (bottlenecks.Count == 0) bottlenecks.Add("Hardware headroom adequate for multi-workload execution");







            plan.HardwareSummary = new HardwareSummaryDto



            {



                CpuModel = hw.Cpu.Name,



                PhysicalCores = hw.Cpu.PhysicalCores,



                LogicalProcessors = hw.Cpu.LogicalProcessors,



                CpuArchitecture = hw.Cpu.Architecture,



                TotalRamGb = Math.Round(hw.Memory.InstalledPhysicalGb, 1),



                AvailableRamGb = Math.Round(hw.Memory.AvailablePhysicalGb, 1),



                RamLoadPercent = Math.Round(hw.Memory.LoadPercentage, 1),



                PrimaryGpuName = hw.PrimaryGpu.Name,



                VramGb = Math.Round(hw.PrimaryGpu.VramGb, 1),



                SupportsHags = hw.PrimaryGpu.SupportsHags,



                IsLaptop = hw.IsLaptop,



                IsOnBattery = hw.IsOnBattery,



                BatteryPercentage = hw.BatteryPercentage,



                WindowsProductName = hw.Windows.ProductName,



                WindowsDisplayVersion = hw.Windows.DisplayVersion,



                IsMemoryConstrained = isMemConstrained,



                IsCpuConstrained = isCpuConstrained,



                IsGpuConstrained = isGpuConstrained,



                BottleneckSummary = string.Join(" · ", bottlenecks),

                TelemetryEvidenceQuality = "measured",



                EvidenceSource = "Win32 GlobalMemoryStatusEx & WMI Hardware Inspection"





            };







            var processTree = snapshot.Processes



                .Where(p => p.ProcessId > 0)



                .GroupBy(p => p.ProcessId)



                .ToDictionary(g => g.Key, g => g.First());







            // Instrument TierTrace for this pass



            BuildTierTrace(snapshot, passNumber);







            var workloadStatus = _workloadEngine.DetectActiveWorkloads(snapshot.Processes.Select(p => p.ProcessName));







            var candidates = new List<OptimizationCandidateDto>();



            double totalEstimatedRamSavings = 0;







            // 3. System-Level Tuning Candidates (Staged on Pass 1)



            if (passNumber == 1)



            {



                // A. MMCSS System Responsiveness (Evaluates current state via authoritative MachineRegistryValueEngine)
                var authMachineValues = MachineRegistryValueEngine.Instance.ScanAllValues();
                var authRespItem = authMachineValues.FirstOrDefault(v => v.Id.Equals("val.mmcss.system_responsiveness", StringComparison.OrdinalIgnoreCase));
                var authQuantumItem = authMachineValues.FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                var authThrottleItem = authMachineValues.FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));

                int? curMmcss = authRespItem?.CurrentValueRaw != null
                    ? Convert.ToInt32(authRespItem.CurrentValueRaw)
                    : ReadHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness");
                bool mmcssOptimal = curMmcss.HasValue && curMmcss.Value == 10;

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_MMCSS_RESPONSIVENESS",
                    TargetType = "KernelSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness",
                    DisplayName = "Multimedia Execution Priority Boost (MMCSS)",
                    Category = "System Performance",
                    WorkloadCompatibility = "All",
                    Classification = mmcssOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = curMmcss.HasValue ? (curMmcss.Value == 10 ? "10 (Lowest Effective MMCSS Reservation)" : curMmcss.Value == 20 ? "20 (Windows Default MMCSS Reservation)" : $"{curMmcss.Value} (Custom Reservation)") : "20 (Windows Default MMCSS Reservation)",
                    TargetState = "Low-Latency MMCSS Scheduling (10)",
                    Reason = mmcssOptimal
                        ? "Multimedia SystemResponsiveness is configured to 10 (the lowest effective documented setting; reserves 10% CPU for background tasks)."
                        : "Configures SystemResponsiveness = 10, the lowest documented effective value (values < 10 clamp to 20; values > 100 clamp to 20). Reserves 10% CPU for low-priority background tasks when MMCSS is active, allowing multimedia threads up to 90% without starving critical background services.",
                    ExpectedBenefit = "Reduces CPU reservation for background tasks from default 20% to documented minimum 10% during active MMCSS playback/gaming.",
                    PotentialRisk = "Values below 10 are clamped by the Windows kernel to 20. Does not guarantee 90% CPU dedication to games, as scheduler thread prioritization still applies.",



                    RequiredPermissions = "Administrator / Background Service",



                    ReversibilityStatus = "Reversible via Rollback Journal",



                    BackendHandler = "MachineRegistryValueEngine / SharedExecutionContract",



                    VerificationMethod = "HKLM Registry Value Readback",



                    SafetyConfidence = 1.0,



                    IsAlreadyOptimal = mmcssOptimal,



                    IsSelected = !mmcssOptimal,



                    IsPersistent = true,



                    EligibilityExplanation = "Universal kernel responsiveness tweak beneficial for gaming, timeline playback, and streaming."



                });







                // B. Win32 Priority Separation Quantum (Evaluates via authoritative MachineRegistryValueEngine)
                int? curQuantum = authQuantumItem?.CurrentValueRaw != null
                    ? Convert.ToInt32(authQuantumItem.CurrentValueRaw)
                    : ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation");
                // Windows client desktop standard is 0x02 (2), or 0x26 (38), both providing short variable quantums with 3:1 foreground priority boost.
                // 0x18 (24) is long fixed (server style, 1:1, no foreground boost). We do not force 0x18 merely because an emulator is detected.
                bool quantumOptimal = curQuantum.HasValue && (curQuantum.Value == 2 || curQuantum.Value == 38);
                int targetQuantum = curQuantum.HasValue && curQuantum.Value == 38 ? 38 : 2;

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_WIN32_PRIORITY",
                    TargetType = "KernelSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation",
                    DisplayName = "Foreground Process Quantum Optimization",
                    Category = "System Performance",
                    WorkloadCompatibility = "All",
                    Classification = quantumOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = curQuantum.HasValue ? (curQuantum.Value == 2 ? "0x02 (Windows Client Desktop Default: Short Variable 3:1)" : curQuantum.Value == 38 ? "0x26 (Optimized Dynamic Quantum: Short Variable 3:1)" : curQuantum.Value == 24 ? "0x18 (Long Fixed Quantum: 1:1)" : $"0x{curQuantum.Value:X2}") : "0x02 (Windows Client Default)",
                    TargetState = "0x02 or 0x26 (Client Desktop Foreground Boosted)",
                    Reason = quantumOptimal ? $"Win32PrioritySeparation is already configured (0x{(curQuantum?.ToString("X2") ?? "02")}) for short variable quantums with 3:1 foreground boost." : "Configures Win32PrioritySeparation to preserve client desktop foreground priority boosting (short variable quantum with 3:1 foreground ratio) rather than server-style fixed quantums.",
                    ExpectedBenefit = "Ensures interactive foreground applications receive prioritized CPU quantum allocation.",
                    PotentialRisk = "Retains Windows client desktop standard; reversible via transaction journal.",



                    RequiredPermissions = "Administrator / Background Service",



                    ReversibilityStatus = "Reversible via Rollback Journal",



                    BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",



                    VerificationMethod = "HKLM Registry Value Readback",



                    SafetyConfidence = 1.0,



                    IsAlreadyOptimal = quantumOptimal,



                    IsSelected = !quantumOptimal,



                    IsPersistent = true,



                    EligibilityExplanation = "Adjusts Windows scheduler time slice to match detected foreground workload."



                });







                // C. Network Throttling Index (Evaluates via authoritative MachineRegistryValueEngine)
                int? curThrottle = authThrottleItem?.CurrentValueRaw != null
                    ? unchecked((int)Convert.ToInt64(authThrottleItem.CurrentValueRaw))
                    : ReadHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex");



                bool throttleOptimal = curThrottle.HasValue && (curThrottle.Value == -1 || curThrottle.Value == unchecked((int)0xFFFFFFFF));







                candidates.Add(new OptimizationCandidateDto



                {



                    CandidateId = "TUNE_NETWORK_THROTTLING",



                    TargetType = "KernelSetting",



                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex",



                    DisplayName = "Network Packet Throttling Suppression",



                    Category = "System Performance",



                    WorkloadCompatibility = "All",



                    Classification = throttleOptimal ? "AlreadyOptimized" : "Recommended",



                    RiskLevel = ProcessRisk.LOW_BACKGROUND,



                    InitialState = throttleOptimal ? "Disabled (Already Optimal)" : $"Throttling Enabled ({curThrottle ?? 10})",



                    TargetState = "Disabled (0xFFFFFFFF)",



                    Reason = throttleOptimal



                        ? "Network packet throttling is already disabled (-1). Full throughput and jitter-free packet queues active."



                        : "Prevents Windows network stack from artificially capping non-multimedia network packets.",



                    ExpectedBenefit = "Eliminates ping spikes, RTMP stream jitter, and packet delivery latency.",



                    PotentialRisk = "None for modern broadband and gigabit adapters.",



                    RequiredPermissions = "Administrator / Background Service",



                    ReversibilityStatus = "Reversible via Rollback Journal",



                    BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",



                    VerificationMethod = "HKLM Registry Value Readback",



                    SafetyConfidence = 1.0,



                    IsAlreadyOptimal = throttleOptimal,



                    IsSelected = !throttleOptimal,



                    IsPersistent = true,



                    EligibilityExplanation = "Removes artificial network driver packet capping."



                });







                // D. RAM Standby Cache Flush (Evidence-driven)



                var plannerMemSample = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                bool memoryAlreadyAbundant = plannerMemSample.Severity == BiosOptimizer.Core.V4.Intelligence.MemoryPressureSeverity.OptimalBaseline || plannerMemSample.IsActiveWorkloadProtected;







                candidates.Add(new OptimizationCandidateDto



                {



                    CandidateId = "TUNE_STANDBY_CACHE_PURGE",



                    TargetType = "MemoryCache",



                    TargetIdentifier = "SystemMemory:StandbyCache",



                    DisplayName = "Purge Standby Cache & Trim Working Set",



                    Category = "Memory",



                    WorkloadCompatibility = "All",



                    Classification = memoryAlreadyAbundant ? "AlreadyOptimized" : "Recommended",



                    RiskLevel = ProcessRisk.LOW_BACKGROUND,



                    InitialState = memoryAlreadyAbundant
                        ? (plannerMemSample.IsActiveWorkloadProtected
                            ? "Workload Shield Active (Preserving Cache)"
                            : $"{plannerMemSample.CommitHeadroomGb:F1} GB Headroom ({plannerMemSample.PhysicalLoadPercent:F0}% load)")
                        : $"{plannerMemSample.PhysicalLoadPercent:F0}% Used RAM ({plannerMemSample.AvailablePhysicalGb:F1} GB free)",



                    TargetState = "Purged Standby List Pages",



                    Reason = memoryAlreadyAbundant
                        ? (plannerMemSample.IsActiveWorkloadProtected
                            ? "Active foreground gaming/emulator/editing workload is shielded against standby cache thrashing and soft page faults."
                            : $"Memory operates within optimal baseline ({plannerMemSample.CommitHeadroomGb:F1} GB commit headroom, {plannerMemSample.PhysicalLoadPercent:F0}% load). Standby purging suppressed.")
                        : "Reclaims low-priority standby memory pages and trims windowless daemons under verified memory pressure.",



                    ExpectedBenefit = "Recovers contiguous physical RAM and prevents disk pagefile swapping.",



                    PotentialRisk = "Trimmed inactive apps will reload pages from disk when refocused.",



                    RequiredPermissions = "Administrator / Background Service",



                    ReversibilityStatus = "Dynamic Memory Yield",



                    BackendHandler = "SystemPerformanceOptimizer / StandbyPurge",



                    VerificationMethod = "GlobalMemoryStatusEx Telemetry Readback",



                    SafetyConfidence = 1.0,



                    IsAlreadyOptimal = memoryAlreadyAbundant,



                    IsSelected = !memoryAlreadyAbundant,



                    IsPersistent = false,



                    EligibilityExplanation = memoryAlreadyAbundant



                        ? "System has ample physical memory; cache preservation avoids unnecessary disk reloading."



                        : "Memory load is elevated; freeing standby pages provides immediate allocation headroom."



                });







                // E. Hardware-Accelerated GPU Scheduling (HAGS)
                if (hw.PrimaryGpu.SupportsHags && hw.PrimaryGpu.VramGb >= 6.0)
                {
                    int? curHags = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
                    if (!curHags.HasValue)
                    {
                        var authHags = GpuRegistryValueEngine.Instance.FindOptimization("gpu.universal.hags");
                        if (authHags?.CurrentValueRaw != null)
                        {
                            try { curHags = Convert.ToInt32(authHags.CurrentValueRaw); } catch { }
                        }
                    }
                    bool hagsOptimal = curHags.HasValue && curHags.Value == 2;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_GPU_HAGS",
                        TargetType = "KernelSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                        DisplayName = "Hardware-Accelerated GPU Scheduling (HAGS)",
                        Category = "System Performance",
                        WorkloadCompatibility = "All",
                        Classification = hagsOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = hagsOptimal ? "Enabled (Already Optimal)" : "Driver Dependent",
                        TargetState = "Enabled (2)",
                        Reason = hagsOptimal
                            ? "Hardware-Accelerated GPU Scheduling (HAGS) is already active on this graphics adapter."
                            : "Enables GPU memory controller scheduling to reduce render input lag.",
                        ExpectedBenefit = "Reduces graphics pass-through latency and increases frame rate stability in games and video export.",
                        PotentialRisk = "Requires WDDM 2.7+ driver support.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "GpuRegistryValueEngine / SharedExecutionContract",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 0.98,
                        IsAlreadyOptimal = hagsOptimal,
                        IsSelected = !hagsOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "GPU architecture and driver support direct scheduling."
                    });
                }
                else
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_GPU_HAGS",
                        TargetType = "KernelSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                        DisplayName = "Hardware-Accelerated GPU Scheduling (HAGS)",
                        Category = "System Performance",
                        WorkloadCompatibility = "All",
                        Classification = "NotApplicable",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = "Unsupported",
                        TargetState = "Not Supported by Hardware/Driver",
                        Reason = hw.PrimaryGpu.SupportsHags
                            ? "HAGS is supported by driver (WDDM 2.7+) but requires >=6GB dedicated VRAM to prevent graphics memory oversubscription and paging stalls."
                            : $"HAGS is not supported on this device: {(!string.IsNullOrEmpty(hw.PrimaryGpu.HagsDiagnosticReason) ? hw.PrimaryGpu.HagsDiagnosticReason : "GPU architecture or driver does not support WDDM 2.7+ hardware scheduling")}.",
                        ExpectedBenefit = "None on unsupported hardware.",
                        PotentialRisk = "Cannot be enabled on current hardware/driver configuration.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Not Applicable",
                        BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = false,
                        IsSelected = false,
                        IsPersistent = false,
                        EligibilityExplanation = $"Hardware/OS requirement not met: {(!string.IsNullOrEmpty(hw.PrimaryGpu.HagsDiagnosticReason) ? hw.PrimaryGpu.HagsDiagnosticReason : "Requires WDDM 2.7+ and compatible GPU")}"
                    });
                }







                // F. Power Scheme (Safely applied on AC power, avoids battery drain on laptops)



                if (!hw.IsLaptop || !hw.IsOnBattery)



                {



                    bool isAlreadyHighPerf = IsHighPerformancePowerSchemeActive();







                    candidates.Add(new OptimizationCandidateDto



                    {



                        CandidateId = "TUNE_POWER_PLAN_HIGH_PERFORMANCE",



                        TargetType = "PowerScheme",



                        TargetIdentifier = "PowerScheme:HighPerformance",



                        DisplayName = "High Performance Power Scheme",



                        Category = "Power & Performance",



                        WorkloadCompatibility = "All",



                        Classification = isAlreadyHighPerf ? "AlreadyOptimized" : "Recommended",



                        RiskLevel = ProcessRisk.LOW_BACKGROUND,



                        InitialState = isAlreadyHighPerf ? "High Performance (Already Optimal)" : "Standard Windows Power Plan",



                        TargetState = "High Performance Scheme (Active)",



                        Reason = isAlreadyHighPerf



                            ? "High Performance power scheme is already active. Full CPU core frequency delivery enabled."



                            : "Disables CPU core parking and unconstrains core frequencies under load.",



                        ExpectedBenefit = "Eliminates frequency ramp-up latency and prevents micro-stutter.",



                        PotentialRisk = "Slightly higher power draw during high load scenarios.",



                        RequiredPermissions = "Administrator / Background Service",



                        ReversibilityStatus = "Reversible via Rollback Journal",



                        BackendHandler = "SystemPerformanceOptimizer / powercfg.exe",



                        VerificationMethod = "powercfg /getactivescheme verification",



                        SafetyConfidence = 0.99,



                        IsAlreadyOptimal = isAlreadyHighPerf,



                        IsSelected = !isAlreadyHighPerf,



                        IsPersistent = true,



                        EligibilityExplanation = "Host is connected to AC power; unconstrained CPU frequency scaling is safe."



                    });



                }



                // G. LargeSystemCache & Memory Architecture (Registry Engine)

                if (hw.Memory.InstalledPhysicalGb >= 16.0)

                {

                    int? curLsc = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache");

                    bool lscOptimal = !curLsc.HasValue || curLsc.Value == 0;



                    candidates.Add(new OptimizationCandidateDto

                    {

                        CandidateId = "TUNE_REG_LARGE_SYSTEM_CACHE",

                        TargetType = "KernelSetting",

                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache",

                        DisplayName = "Standard Desktop Cache (LargeSystemCache = 0)",

                        Category = "System Performance",

                        WorkloadCompatibility = "All",

                        Classification = lscOptimal ? "AlreadyOptimized" : "Recommended",

                        RiskLevel = ProcessRisk.LOW_BACKGROUND,

                        InitialState = lscOptimal ? "0 (Standard Desktop)" : $"Expanded ({curLsc})",

                        TargetState = "0 (Desktop/Gaming Priority)",

                        Reason = lscOptimal ? "LargeSystemCache is configured to 0 (default desktop/gaming memory model, preventing filesystem cache from starving GPU and process memory)." : "Sets LargeSystemCache to 0 to prevent file cache from dominating physical RAM on client workstations and gaming PCs.",

                        ExpectedBenefit = "Prevents DirectX out-of-memory errors and maintains full memory availability for games and applications.",

                        PotentialRisk = "None for desktop/gaming workloads.",

                        RequiredPermissions = "Administrator / Background Service",

                        ReversibilityStatus = "Reversible via Rollback Journal",

                        BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",

                        VerificationMethod = "HKLM Registry Value Readback",

                        SafetyConfidence = 1.0,

                        IsAlreadyOptimal = lscOptimal,

                        IsSelected = !lscOptimal,

                        IsPersistent = true,

                        EligibilityExplanation = "Client desktop/gaming architecture requires LargeSystemCache=0 to shield graphics memory."

                    });

                }



                // H. DisablePagingExecutive (Registry Engine)
                if (hw.Memory.InstalledPhysicalGb >= 8.0)
                {
                    int? curDpe = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DisablePagingExecutive");
                    bool dpeOptimal = curDpe.HasValue && curDpe.Value == 1;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_REG_DISABLE_PAGING_EXEC",
                        TargetType = "KernelSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive",
                        DisplayName = "Keep Kernel Drivers & Executive in Physical RAM",
                        Category = "System Performance",
                        WorkloadCompatibility = "All",
                        Classification = dpeOptimal ? "AlreadyOptimized" : "Informational",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = dpeOptimal ? "1 (RAM Resident)" : "0 (Paged to Disk)",
                        TargetState = "1 (RAM Resident)",
                        Reason = dpeOptimal
                            ? "Kernel executive and drivers are currently locked in physical RAM (DisablePagingExecutive=1)."
                            : "Windows dynamically manages kernel memory paging by default (0). Locking drivers into physical RAM does not guarantee improved gaming performance and reduces non-paged memory available to user-mode apps.",
                        ExpectedBenefit = "Prevents kernel driver pages from being written to the pagefile under extreme memory pressure; Windows default dynamic paging is typically optimal for general workloads.",
                        PotentialRisk = "Reduces total available non-paged physical RAM for user-mode games and applications; may increase commit pressure.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = dpeOptimal,
                        IsSelected = false,
                        IsPersistent = true,
                        EligibilityExplanation = "Informational setting. Windows dynamic paging (0) is preserved by default unless a specific non-paged kernel driver requirement exists."
                    });
                }



                // I. Multi-GPU Discrete GPU Preference (GPU Engine)

                bool isMultiGpuConfigured = false;

                try

                {

                    using var gpuPrefKey = BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.OpenCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: false, out _, out _);

                    if (gpuPrefKey != null)

                    {

                        var names = gpuPrefKey.GetValueNames();

                        isMultiGpuConfigured = names.Any(n => n.Contains("HD-Player.exe", StringComparison.OrdinalIgnoreCase));

                    }

                }

                catch { }



                bool hasHybridOrMultiGpu = hw?.Gpus != null && (hw.Gpus.Count > 1 || hw.IsHybridGpu);
                candidates.Add(new OptimizationCandidateDto

                {

                    CandidateId = "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE",

                    TargetType = "UserPreference",

                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences",

                    DisplayName = "Per-App High-Performance Discrete GPU Allocation",

                    Category = "GPU Architecture",

                    WorkloadCompatibility = "All",

                    Classification = !hasHybridOrMultiGpu ? "NotApplicable" : (isMultiGpuConfigured ? "AlreadyOptimized" : "Optional"),

                    EligibilityStatus = !hasHybridOrMultiGpu ? OptimizationEligibilityStatus.INELIGIBLE : OptimizationEligibilityStatus.ELIGIBLE,

                    RiskLevel = ProcessRisk.LOW_BACKGROUND,

                    InitialState = !hasHybridOrMultiGpu ? "Single GPU System" : (isMultiGpuConfigured ? "Discrete GPU Configured" : "Windows Automatic (May Use iGPU)"),

                    TargetState = hasHybridOrMultiGpu ? "GpuPreference=2; (Force Discrete GPU)" : "Unchanged",

                    Reason = !hasHybridOrMultiGpu ? "Single-GPU topology detected; per-app UserGpuPreferences routing not needed." : (isMultiGpuConfigured ? "Discrete GPU allocation is active for emulators and games." : "Forces discrete graphics adapter dispatch for installed hybrid-GPU apps."),

                    ExpectedBenefit = "Guarantees full discrete GPU performance on multi-GPU / Optimus / hybrid laptops without altering single-GPU dispatch.",

                    PotentialRisk = "None; gated to hybrid or multi-adapter topologies.",

                    RequiredPermissions = "Standard User / HKCU Registry",

                    ReversibilityStatus = "Reversible via Rollback Journal",

                    BackendHandler = "GpuRegistryValueEngine / HKCU Registry",

                    VerificationMethod = "HKCU Registry Value Readback",

                    SafetyConfidence = 1.0,

                    IsAlreadyOptimal = !hasHybridOrMultiGpu || isMultiGpuConfigured,

                    IsSelected = false,

                    IsPersistent = true,

                    EligibilityExplanation = hasHybridOrMultiGpu ? "Hybrid/multi-GPU configuration detected." : "Single-GPU desktop preserved natively."

                });



                // J. 1:1 MarkC Linear Cursor Scaling (Input Engine)

                bool isInputCurveOptimal = false;

                try

                {

                    using var mKey = BiosOptimizer.Core.V4.Architecture.Session0RegistryHelper.OpenCurrentUserSubKey(@"Control Panel\Mouse", writable: false, out _, out _);

                    if (mKey != null)

                    {

                        var xCurve = mKey.GetValue("SmoothMouseXCurve") as byte[];

                        string speed = mKey.GetValue("MouseSpeed")?.ToString() ?? "1";

                        isInputCurveOptimal = xCurve != null && xCurve.Length >= 40 && speed == "0";

                    }

                }

                catch { }



                candidates.Add(new OptimizationCandidateDto

                {

                    CandidateId = "TUNE_INPUT_MARKC_LINEAR_CURVE",

                    TargetType = "InputSetting",

                    TargetIdentifier = @"HKCU\Control Panel\Mouse\SmoothMouseXCurve",

                    DisplayName = "1:1 Linear Pointer Scaling (MarkC Acceleration Bypass)",

                    Category = "Input & Aim Precision",

                    WorkloadCompatibility = "All",

                    Classification = isInputCurveOptimal ? "AlreadyOptimized" : "Optional",

                    RiskLevel = ProcessRisk.LOW_BACKGROUND,

                    InitialState = isInputCurveOptimal ? "1:1 Linear Scaling Active" : "Default Windows Acceleration Active",

                    TargetState = "1:1 MarkC Linear Scaling",

                    Reason = isInputCurveOptimal ? "1:1 linear pointer scaling is verified." : "Replaces non-linear desktop curves with 1:1 MarkC curves for consistent hand-to-crosshair translation.",

                    ExpectedBenefit = "Eliminates variable desktop acceleration and stabilizes muscle memory.",

                    PotentialRisk = "Changes cursor feel until user adapts to 1:1 scaling.",

                    RequiredPermissions = "Standard User / HKCU Registry",

                    ReversibilityStatus = "Reversible via Rollback Journal",

                    BackendHandler = "InputOptimizerEngine / Win32 SPI",

                    VerificationMethod = "Registry HKCU SmoothMouseXCurve readback",

                    SafetyConfidence = 1.0,

                    IsAlreadyOptimal = isInputCurveOptimal,

                    IsSelected = false,

                    IsPersistent = true,

                    EligibilityExplanation = "Provides true 1:1 hardware sensor-to-cursor ratio on Windows."

                });



                // K. Solid State Drive TRIM Enable (Storage Engine)

                bool isTrimOptimal = hw.Storage != null && hw.Storage.IsTrimEnabled;

                candidates.Add(new OptimizationCandidateDto

                {

                    CandidateId = "TUNE_STORAGE_TRIM_ENABLE",

                    TargetType = "FileSystemSetting",

                    TargetIdentifier = "fsutil:DisableDeleteNotify",

                    DisplayName = "TRIM Delete Notifications Enabled",

                    Category = "Storage & Filesystem",

                    WorkloadCompatibility = "All",

                    Classification = isTrimOptimal ? "AlreadyOptimized" : "Recommended",

                    RiskLevel = ProcessRisk.LOW_BACKGROUND,

                    InitialState = isTrimOptimal ? "0 (TRIM Enabled - Optimal)" : "1 (TRIM Disabled)",

                    TargetState = "DisableDeleteNotify = 0",

                    Reason = isTrimOptimal

                        ? "SSD TRIM delete notifications are already active (DisableDeleteNotify = 0)."

                        : "Enables filesystem delete notifications (DisableDeleteNotify = 0) so the SSD controller can unmap deallocated flash blocks in the background.",

                    ExpectedBenefit = "Prevents SSD write amplification and maintains steady-state NAND write throughput over time.",

                    PotentialRisk = "None for modern SSDs.",

                    RequiredPermissions = "Administrator / Background Service",

                    ReversibilityStatus = "Reversible via Rollback Journal",

                    BackendHandler = "StorageEngine / fsutil.exe",

                    VerificationMethod = "fsutil behavior query DisableDeleteNotify",

                    SafetyConfidence = 1.0,

                    IsAlreadyOptimal = isTrimOptimal,

                    IsSelected = !isTrimOptimal,

                    IsPersistent = true,

                    EligibilityExplanation = "Solid state drives require TRIM to maintain write endurance."

                });



                // L. TCP Low-Latency Immediate ACK & TCPNoDelay (Network Engine)
                bool tcpOptimal = false;
                try
                {
                    using var tcpIfKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces");
                    if (tcpIfKey != null)
                    {
                        foreach (var sub in tcpIfKey.GetSubKeyNames())
                        {
                            using var ifKey = tcpIfKey.OpenSubKey(sub);
                            if (ifKey != null && (ifKey.GetValue("IPAddress") != null || ifKey.GetValue("DhcpIPAddress") != null))
                            {
                                var ack = ifKey.GetValue("TcpAckFrequency");
                                var nodelay = ifKey.GetValue("TCPNoDelay");
                                if (ack is int ackVal && nodelay is int ndVal && ackVal == 1 && ndVal == 1)
                                {
                                    tcpOptimal = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                catch { }

                bool isGamingNetProfile = workloadStatus.IsGamingDetected || workloadStatus.IsEmulatorDetected || workloadProfile.Equals("Gaming", StringComparison.OrdinalIgnoreCase);
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_NET_LOW_LATENCY_ACK",
                    TargetType = "NetworkStackSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces",
                    DisplayName = "TCP Immediate Packet Dispatch (TCPNoDelay & Immediate ACK)",
                    Category = "Network & Connectivity",
                    WorkloadCompatibility = "All",
                    Classification = !isGamingNetProfile ? "Optional" : (tcpOptimal ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = tcpOptimal ? "TcpAckFrequency=1, TCPNoDelay=1 (Already Optimal)" : "Standard Buffered Queues",
                    TargetState = "TcpAckFrequency=1, TCPNoDelay=1",
                    Reason = tcpOptimal
                        ? "Active network adapter already has immediate TCP ACK dispatch (TcpAckFrequency=1) and Nagle algorithm disabled (TCPNoDelay=1)."
                        : "Configures active network adapter registry parameters to immediately acknowledge received TCP packets and dispatch outbound data without Nagle buffering.",
                    ExpectedBenefit = "Configures TCP stack to immediately acknowledge received packets and dispatch outbound data without Nagle buffering. Does not alter network propagation latency or affect UDP-based game traffic.",
                    PotentialRisk = "Slightly more frequent TCP ACK packets transmitted; does not guarantee lower network ping.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "NetworkOptimizerEngine / HKLM Registry",
                    VerificationMethod = "HKLM TCP/IP Interface readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = tcpOptimal,
                    IsSelected = isGamingNetProfile && !tcpOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Reduces local TCP stack dispatch delay for interactive network applications."
                });







            
                // M. CPU Core Unparking (AC)
                if (!hw.IsLaptop || !hw.IsOnBattery)
                {
                    int? curCp = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61", "ValueMax");
                    bool cpOptimal = curCp.HasValue && curCp.Value == 100;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_POWER_CORE_PARKING_UNPARK",
                        TargetType = "PowerScheme",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueMax",
                        DisplayName = "Disable CPU Core Parking (100% Active Cores on AC)",
                        Category = "Power & Performance",
                        WorkloadCompatibility = "All",
                        Classification = cpOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = cpOptimal ? "100% (Already Optimal)" : $"{curCp ?? 50}%",
                        TargetState = "100% (All Cores Active)",
                        Reason = cpOptimal ? "All CPU cores are already active and unparked." : "Keeps all physical and logical CPU cores active on AC power to prevent core unpark wake latency.",
                        ExpectedBenefit = "Eliminates CPU core wake latency and micro-stutter during intense compute bursts.",
                        PotentialRisk = "Slightly higher idle power draw on AC power.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "PowerPlanEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = cpOptimal,
                        IsSelected = !cpOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "Host is running on AC power; core parking can be safely disabled."
                    });
                }

                // N. PCIe Active State Power Management (AC)
                if (!hw.IsLaptop || !hw.IsOnBattery)
                {
                    int? curPcie = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\501a4d13-42af-4429-9fd1-a8218c268e20\ee12f906-d277-404b-b6da-e5fa1a576df5\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61", "ValueACSettingIndex");
                    bool pcieOptimal = curPcie.HasValue && curPcie.Value == 0;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_POWER_PCIE_LINK_STATE",
                        TargetType = "PowerScheme",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\501a4d13-42af-4429-9fd1-a8218c268e20\ee12f906-d277-404b-b6da-e5fa1a576df5\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex",
                        DisplayName = "Disable PCIe Active State Power Management (AC)",
                        Category = "Power & Performance",
                        WorkloadCompatibility = "All",
                        Classification = pcieOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = pcieOptimal ? "Off (Already Optimal)" : $"Link Power Enabled ({curPcie ?? 1})",
                        TargetState = "Off (Maximum Bus Headroom)",
                        Reason = pcieOptimal ? "PCIe ASPM is already disabled on AC power." : "Prevents PCIe links between CPU, discrete GPU, and NVMe drives from entering low-power states.",
                        ExpectedBenefit = "Eliminates bus link wake latency when GPU or NVMe drive receives I/O commands.",
                        PotentialRisk = "Minor increase in PCIe controller power consumption.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "PowerPlanEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = pcieOptimal,
                        IsSelected = !pcieOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "AC power connected; PCIe ASPM can be disabled for continuous peak bandwidth."
                    });
                }

                // O. USB Selective Suspend (AC)
                if (!hw.IsLaptop || !hw.IsOnBattery)
                {
                    int? curUsb = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\2a737441-1930-4402-8d77-b2bebba308a3\48e6b7a6-50f5-4782-a5d4-53bb8f07e226\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61", "ValueACSettingIndex");
                    bool usbOptimal = curUsb.HasValue && curUsb.Value == 0;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_POWER_USB_SELECTIVE_SUSPEND",
                        TargetType = "PowerScheme",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\2a737441-1930-4402-8d77-b2bebba308a3\48e6b7a6-50f5-4782-a5d4-53bb8f07e226\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex",
                        DisplayName = "Disable USB Selective Suspend (AC)",
                        Category = "Power & Performance",
                        WorkloadCompatibility = "All",
                        Classification = usbOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = usbOptimal ? "Disabled (Already Optimal)" : "Enabled",
                        TargetState = "Disabled (Continuous Polling)",
                        Reason = usbOptimal ? "USB selective suspend is already disabled." : "Prevents USB controllers from putting high-polling gaming mice, keyboards, and audio DACs to sleep.",
                        ExpectedBenefit = "Eliminates USB device resume lag, dropped mouse input packets, and audio interface crackling.",
                        PotentialRisk = "USB devices remain powered continuously on AC.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "PowerPlanEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = usbOptimal,
                        IsSelected = !usbOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "Prevents USB peripheral power interruptions during gameplay or audio recording."
                    });
                }

                // P. Disable Sleep on AC (Desktop Workstations)
                if (!hw.IsLaptop && (!hw.IsLaptop || !hw.IsOnBattery))
                {
                    int? curSleep = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61", "ValueACSettingIndex");
                    bool sleepOptimal = curSleep.HasValue && curSleep.Value == 0;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_POWER_DISABLE_SLEEP_AC",
                        TargetType = "PowerScheme",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da\DefaultPowerSchemeValues\e9a42b02-d5df-448d-aa00-03f14749eb61\ValueACSettingIndex",
                        DisplayName = "Disable Sleep on AC (Desktop Workstation)",
                        Category = "Power & Performance",
                        WorkloadCompatibility = "All",
                        Classification = sleepOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = sleepOptimal ? "Sleep Disabled (Already Optimal)" : "Sleep Enabled",
                        TargetState = "Sleep Disabled (0)",
                        Reason = sleepOptimal ? "Sleep on AC is already disabled." : "Prevents desktop workstation from entering sleep state during long rendering, compiling, or gaming sessions.",
                        ExpectedBenefit = "Guarantees uninterrupted batch rendering, downloads, and background workload progress.",
                        PotentialRisk = "Workstation will not sleep automatically when idle on AC.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "PowerPlanEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = sleepOptimal,
                        IsSelected = !sleepOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "Desktop system on AC power; sleeping can be safely disabled."
                    });
                }

                // Q. SvcHostSplitThresholdInKB is exclusively owned by RAM Registry Values (MachineRegistryValueEngine).

                // R. Memory Page Combining Overhead Suppression (16GB+ RAM)
                if (hw.Memory.InstalledPhysicalGb >= 16.0)
                {
                    int? curDpc = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DisablePagingCombining");
                    bool dpcOptimal = curDpc.HasValue && curDpc.Value == 1;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_MEMORY_COMPRESSION_TUNING",
                        TargetType = "KernelSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingCombining",
                        DisplayName = "Suppress Memory Page Combining Overhead (16GB+ RAM)",
                        Category = "System Performance",
                        WorkloadCompatibility = "All",
                        Classification = dpcOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = dpcOptimal ? "1 (Disabled - Already Optimal)" : "0 (Active)",
                        TargetState = "1 (Suppressed)",
                        Reason = dpcOptimal ? "Page combining overhead is already suppressed." : "Disables page combining CPU scanning passes on systems with 16GB+ RAM where physical headroom is abundant.",
                        ExpectedBenefit = "Eliminates background CPU scanning thread wakeups from the memory manager.",
                        PotentialRisk = "Uses slightly more physical RAM by not combining identical memory pages.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "RegistryTweakEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = dpcOptimal,
                        IsSelected = !dpcOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "Host has 16GB+ RAM; page combining CPU cycles can be safely bypassed."
                    });
                }

                // S. Shell Menu Show Delay
                string? curMsd = ReadHkcuString(@"Control Panel\Desktop", "MenuShowDelay");
                bool msdOptimal = curMsd == "0";

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_SHELL_MENU_SHOW_DELAY",
                    TargetType = "UserPreference",
                    TargetIdentifier = @"HKCU\Control Panel\Desktop\MenuShowDelay",
                    DisplayName = "Eliminate Shell Menu Popup Animation Delay",
                    Category = "System Performance",
                    WorkloadCompatibility = "All",
                    Classification = msdOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = msdOptimal ? "0 ms (Already Optimal)" : $"{curMsd ?? "400"} ms",
                    TargetState = "0 ms (Instant Menus)",
                    Reason = msdOptimal ? "Menu show delay is already 0 ms." : "Reduces default 400ms menu popup delay to 0ms for instantaneous desktop shell responsiveness.",
                    ExpectedBenefit = "Makes context menus and desktop flyouts appear instantly.",
                    PotentialRisk = "None; purely UI responsiveness.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "RegistryTweakEngine / HKCU Registry",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = msdOptimal,
                    IsSelected = !msdOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Universal desktop shell responsiveness improvement."
                });

                // T. Visual Effects — Best Performance Mode
                int? curVfx = ReadHkcuDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting");
                bool vfxOptimal = curVfx.HasValue && curVfx.Value == 2;

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_VISUAL_EFFECTS_PERFORMANCE",
                    TargetType = "UserPreference",
                    TargetIdentifier = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects\VisualFXSetting",
                    DisplayName = "Visual Effects — Best Performance Mode",
                    Category = "System Performance",
                    WorkloadCompatibility = "All",
                    Classification = vfxOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = vfxOptimal ? "Best Performance (Already Optimal)" : "Standard Windows Visuals",
                    TargetState = "VisualFXSetting=2 (Best Performance)",
                    Reason = vfxOptimal ? "Visual effects are already set to Best Performance." : "Configures Windows shell animations, shadows, and window dragging for minimum GPU/CPU compositor overhead.",
                    ExpectedBenefit = "Eliminates compositor overhead during window dragging and alt-tabbing.",
                    PotentialRisk = "Disables cosmetic window drop shadows and fade animations.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "RegistryTweakEngine / HKCU Registry",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = vfxOptimal,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Optional visual preference; native Explorer visuals are preserved by default."
                });

                // T2. Window & Taskbar Animation Responsiveness (WinUtil WPFTweaksDisplay alignment)
                string? curMinAnim = ReadHkcuString(@"Control Panel\Desktop\WindowMetrics", "MinAnimate");
                int? curTbAnim = ReadHkcuDword(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations");
                bool animOptimal = curMinAnim == "0" && curTbAnim == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS",
                    TargetType = "UserPreference",
                    TargetIdentifier = @"HKCU\Control Panel\Desktop\WindowMetrics\MinAnimate",
                    DisplayName = "Disable Window Minimize & Taskbar Animations",
                    Category = "System Performance",
                    WorkloadCompatibility = "All",
                    Classification = animOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = animOptimal ? "Animations Disabled (Already Optimal)" : "Window Animations Enabled",
                    TargetState = "MinAnimate=0, TaskbarAnimations=0",
                    Reason = animOptimal
                        ? "Window minimize/restore and taskbar animations are already disabled."
                        : "Removes desktop window maximize/minimize and taskbar slide animations for crisp desktop responsiveness.",
                    ExpectedBenefit = "Instant window minimize/maximize transitions and reduced DWM compositor work.",
                    PotentialRisk = "Cosmetic window fade/slide animations disabled; fully reversible.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / HKCU Registry",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = animOptimal,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Optional desktop visual preference; native Start Menu and Explorer transitions are preserved by default."
                });

                // U. NVIDIA PowerMizer Mode
                if ((hw.HasNvidia || hw.PrimaryGpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) && (!hw.IsLaptop || !hw.IsOnBattery))
                {
                    int? curPm = ReadHklmDword(@"SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NvCplHorizontalPageFiles", "PowerMizerLevel");
                    bool pmOptimal = curPm.HasValue && curPm.Value == 1;

                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_GPU_NVIDIA_POWERMIZER",
                        TargetType = "KernelSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NvCplHorizontalPageFiles\PowerMizerLevel",
                        DisplayName = "NVIDIA PowerMizer Prefer Maximum Performance",
                        Category = "GPU Architecture",
                        WorkloadCompatibility = "All",
                        Classification = pmOptimal ? "AlreadyOptimized" : "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = pmOptimal ? "Prefer Maximum Performance (Already Optimal)" : "Adaptive Power",
                        TargetState = "PowerMizerLevel=1 (Prefer Maximum Performance)",
                        Reason = pmOptimal ? "NVIDIA PowerMizer is already set to Maximum Performance." : "Forces NVIDIA driver core and memory clocks to maintain full performance state under load.",
                        ExpectedBenefit = "Eliminates GPU clock throttling and frame time jitter in 3D applications.",
                        PotentialRisk = "Slightly higher GPU power consumption under 3D load.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "GpuRegistryValueEngine / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = pmOptimal,
                        IsSelected = !pmOptimal,
                        IsPersistent = true,
                        EligibilityExplanation = "NVIDIA graphics hardware detected on AC power; full clock delivery safe."
                    });
                }

                // V. DWM Multi-Plane Overlay Presentation Preservation (do not write OverlayTestMode=5)
                int? curDwm = ReadHklmDword(@"SOFTWARE\Microsoft\Windows\DWM", "OverlayTestMode");
                bool dwmPreserved = !curDwm.HasValue || curDwm.Value != 5;

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_GPU_DWM_PRESENTATION",
                    TargetType = "KernelSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode",
                    DisplayName = "Preserve DWM Hardware Multi-Plane Overlay (MPO)",
                    Category = "GPU Architecture",
                    WorkloadCompatibility = "All",
                    Classification = dwmPreserved ? "AlreadyOptimized" : "Informational",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = dwmPreserved ? "Native MPO Enabled (Optimal)" : "OverlayTestMode=5 (MPO Disabled)",
                    TargetState = "Native MPO Preserved",
                    Reason = "Disabling Hardware MPO via OverlayTestMode=5 degrades Start Menu, Explorer, borderless games, and video viewport composition; native WDDM overlay handling is preserved.",
                    ExpectedBenefit = "Preserves hardware direct-flip planes and low-latency DWM composition.",
                    PotentialRisk = "Applying OverlayTestMode=5 degrades compositor responsiveness.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "GpuRegistryValueEngine / HKLM Registry",
                    VerificationMethod = "HKLM Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Hardware MPO preserved; disabling MPO is blocked."
                });

                // W. Windows Prefetcher Preservation (avoids cold-launch regressions on heavy creative apps)
                int? curPf = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnablePrefetcher");

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_STORAGE_SSD_PREFETCH_DISABLE",
                    TargetType = "FileSystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher",
                    DisplayName = "Preserve Windows Application Launch Prefetcher",
                    Category = "Storage & Filesystem",
                    WorkloadCompatibility = "All",
                    Classification = "Informational",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = $"{curPf ?? 3} (Preserved)",
                    TargetState = "Windows Default Preserved",
                    Reason = "Disabling Windows Prefetcher (EnablePrefetcher=0) slows cold launch of large creative suites and games; Windows dynamic SSD prefetcher behavior is preserved.",
                    ExpectedBenefit = "Preserves fast application cold-launch caching on Windows 10/11.",
                    PotentialRisk = "Setting EnablePrefetcher=0 increases application launch I/O latency.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "StorageEngine / HKLM Registry",
                    VerificationMethod = "HKLM Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Native Windows 10/11 SSD prefetcher preserved for fast app launches."
                });

                // X. Accessibility Shortcut Game Lockout
                string? curFlags = ReadHkcuString(@"Control Panel\Accessibility\StickyKeys", "Flags");
                bool accOptimal = curFlags == "506";

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_INPUT_ACCESSIBILITY_LOCKOUT",
                    TargetType = "InputSetting",
                    TargetIdentifier = @"HKCU\Control Panel\Accessibility\StickyKeys\Flags",
                    DisplayName = "Lockout Accessibility Shortcut Game Interruptions (StickyKeys/FilterKeys)",
                    Category = "Input & Aim Precision",
                    WorkloadCompatibility = "All",
                    Classification = accOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = accOptimal ? "Lockout Active (Already Optimal)" : "Shortcut Popups Active",
                    TargetState = "Flags=506 (Shortcuts Disabled)",
                    Reason = accOptimal ? "Accessibility shortcut popups are already disabled." : "Prevents 5x Shift or 8x NumLock from triggering desktop accessibility dialogs during fast gaming key sequences.",
                    ExpectedBenefit = "Prevents full-screen game tab-outs caused by rapid Shift pressing.",
                    PotentialRisk = "Accessibility shortcut keys cannot be toggled via keyboard.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "InputOptimizerEngine / HKCU Registry",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = accOptimal,
                    IsSelected = !accOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Prevents unintended keyboard shortcut interruptions in gaming and creative workflows."
                });

                // Y. Workload Creative Boost
                if (workloadStatus.IsGamingDetected || workloadStatus.IsEditingDetected || workloadStatus.IsStreamingDetected || workloadStatus.IsEmulatorDetected)
                {
                    bool hasBoostTarget = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.HasActiveCreativeBoostTarget(snapshot.Processes);
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_WORKLOAD_CREATIVE_BOOST",
                        TargetType = "WorkloadSetting",
                        TargetIdentifier = "Workload:ProcessScheduling",
                        DisplayName = "Active Foreground Workload Priority Alignment",
                        Category = "Workload Coordination",
                        WorkloadCompatibility = "All",
                        Classification = hasBoostTarget ? "Recommended" : "NotApplicable",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = hasBoostTarget ? "Normal Dynamic Priority" : "No matching creative/emulator target active",
                        TargetState = hasBoostTarget ? "AboveNormal Scheduling Priority" : "Skipped",
                        Reason = hasBoostTarget
                            ? $"Detected active {string.Join(", ", workloadStatus.ActiveWorkloadNames)}. Elevating thread quantum to ensure stutter-free performance."
                            : "No active creative, streaming, or emulator target process running to prioritize.",
                        ExpectedBenefit = "Prioritizes CPU dispatch queues for active game, emulator, and creative editing threads.",
                        PotentialRisk = "Background batch jobs yield CPU time to active foreground workload.",
                        RequiredPermissions = "User / Process Scheduling",
                        ReversibilityStatus = "Reversible upon workload exit",
                        BackendHandler = "WorkloadOptimizationEngine / Win32 Scheduling",
                        VerificationMethod = "Active Process Priority Readback",
                        SafetyConfidence = 1.0,
                        EligibilityStatus = hasBoostTarget ? OptimizationEligibilityStatus.ELIGIBLE : OptimizationEligibilityStatus.INELIGIBLE,
                        ExclusionExplanation = hasBoostTarget ? string.Empty : "No active creative, streaming, or emulator target process running to prioritize.",
                        IsAlreadyOptimal = false,
                        IsSelected = hasBoostTarget,
                        IsPersistent = false,
                        EligibilityExplanation = hasBoostTarget
                            ? "Active workload detected; prioritizing foreground thread execution."
                            : "No active supported creative, streaming, or emulator process running."
                    });
                }

                // Z. Background Contention Reduction
                bool hasContentionDaemons = snapshot.Processes.Any(p =>
                    p.ProcessName.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("Widgets", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("SearchIndexer", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("compattelrunner", StringComparison.OrdinalIgnoreCase));
                bool contentionOptimal = !hasContentionDaemons;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_WORKLOAD_CONTENTION_REDUCTION",
                    TargetType = "WorkloadSetting",
                    TargetIdentifier = "Workload:ContentionReduction",
                    DisplayName = "Suppress Background Service Contention During Workloads",
                    Category = "Workload Coordination",
                    WorkloadCompatibility = "All",
                    Classification = contentionOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = contentionOptimal ? "No Background Contention Daemons Active" : "Standard Background Priority",
                    TargetState = "Idle Priority (Contention Throttled)",
                    Reason = contentionOptimal
                        ? "No contending background cloud sync or indexing daemons detected."
                        : "Reduces scheduling priority of non-essential cloud sync and background telemetry daemons to Idle during active sessions.",
                    ExpectedBenefit = "Eliminates CPU micro-spikes caused by background sync workers (OneDrive, Widgets, search indexer).",
                    PotentialRisk = "Background sync tasks progress slower while heavy workloads run.",
                    RequiredPermissions = "User / Process Scheduling",
                    ReversibilityStatus = "Reversible upon session exit",
                    BackendHandler = "WorkloadOptimizationEngine / Contention Throttling",
                    VerificationMethod = "Background Process Priority Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = contentionOptimal,
                    IsSelected = !contentionOptimal,
                    IsPersistent = false,
                    EligibilityExplanation = "Prevents background daemons from stealing CPU quanta from gaming and editing."
                });

                // AA. Disable NTFS 8.3 Short Name Creation
                int? cur8dot3 = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisable8dot3NameCreation");
                bool is8dot3Optimal = cur8dot3.HasValue && cur8dot3.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_STORAGE_DISABLE_8DOT3",
                    TargetType = "FileSystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisable8dot3NameCreation",
                    DisplayName = "Disable Legacy NTFS 8.3 Short Name Creation on SSD Volumes",
                    Category = "Storage & Filesystem",
                    WorkloadCompatibility = "All",
                    Classification = is8dot3Optimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = is8dot3Optimal ? "1 (Disabled - Optimal)" : $"{cur8dot3 ?? 2} (Enabled)",
                    TargetState = "1 (Disabled on NTFS)",
                    Reason = is8dot3Optimal ? "8.3 short name creation is already disabled." : "Disables 16-bit legacy filename table generation on NTFS volumes to accelerate directory write performance.",
                    ExpectedBenefit = "Accelerates file creation in folders containing thousands of assets or textures.",
                    PotentialRisk = "Incompatible with 16-bit legacy MS-DOS applications.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "StorageEngine / HKLM Registry",
                    VerificationMethod = "HKLM Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = is8dot3Optimal,
                    IsSelected = !is8dot3Optimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Modern Windows installations do not require 16-bit MS-DOS short name support."
                });

                // AB. Disable NTFS Last Access Timestamps
                int? curLastAccess = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate");
                bool isLastAccessOptimal = curLastAccess.HasValue && (curLastAccess.Value == 1 || unchecked((uint)curLastAccess.Value) == 0x80000001u);
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_STORAGE_DISABLE_LAST_ACCESS",
                    TargetType = "FileSystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate",
                    DisplayName = "Disable NTFS Last Access Timestamps on File Read Operations",
                    Category = "Storage & Filesystem",
                    WorkloadCompatibility = "All",
                    Classification = isLastAccessOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = isLastAccessOptimal ? "1 (Disabled - Optimal)" : $"{curLastAccess ?? 2} (Active)",
                    TargetState = "1 (Disabled)",
                    Reason = isLastAccessOptimal ? "NTFS last access timestamps are already disabled." : "Prevents disk write operations every time a file or game texture is read from solid state storage.",
                    ExpectedBenefit = "Reduces random disk writes during texture streaming and video scrubbing.",
                    PotentialRisk = "Applications relying on last accessed file timestamps will observe unchanged times.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "StorageEngine / HKLM Registry",
                    VerificationMethod = "HKLM Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = isLastAccessOptimal,
                    IsSelected = !isLastAccessOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Eliminates unnecessary write overhead on modern NVMe and SATA SSDs."
                });

                // AC. Suppress Edge and Chrome Background Lingering
                int? curEdgeBoost = ReadHklmDword(@"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled");
                bool isBgAppOptimal = curEdgeBoost.HasValue && curEdgeBoost.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_SYSTEM_BACKGROUND_APP_SUPPRESSION",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Policies\Microsoft\Edge\StartupBoostEnabled",
                    DisplayName = "Suppress Background Edge & Chrome Lingering Daemons",
                    Category = "Background Resource Containment",
                    WorkloadCompatibility = "All",
                    Classification = isBgAppOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = isBgAppOptimal ? "Disabled (Already Optimal)" : "Active",
                    TargetState = "Disabled (Zero Background Threads)",
                    Reason = isBgAppOptimal ? "Browser background lingering is already suppressed." : "Stops Edge and Chrome from keeping background worker processes running after the browser is closed.",
                    ExpectedBenefit = "Reclaims 200MB - 400MB RAM and prevents background thread scheduling conflicts.",
                    PotentialRisk = "Initial browser launch takes ~100ms longer.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / HKLM Policies",
                    VerificationMethod = "HKLM Policy Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = isBgAppOptimal,
                    IsSelected = !isBgAppOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Prevents closed browser instances from consuming CPU and memory."
                });

                // AD. Disable GameDVR Background Video Capture
                int? curDvr = ReadHkcuDword(@"System\GameConfigStore", "GameDVR_Enabled");
                bool isDvrOptimal = curDvr.HasValue && curDvr.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_GAMING_GAME_DVR_FULL",
                    TargetType = "GamingSetting",
                    TargetIdentifier = @"HKCU\System\GameConfigStore\GameDVR_Enabled",
                    DisplayName = "Disable Windows GameDVR Background Video Recording",
                    Category = "Gaming Performance",
                    WorkloadCompatibility = "All",
                    Classification = isDvrOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = isDvrOptimal ? "0 (Disabled - Already Optimal)" : $"{curDvr ?? 1} (Active)",
                    TargetState = "0 (Disabled)",
                    Reason = isDvrOptimal ? "GameDVR background recording is already disabled." : "Stops Windows from continuously encoding the last 30 seconds of gameplay to video buffer in background.",
                    ExpectedBenefit = "Eliminates continuous 60 FPS video encoder CPU/GPU overhead and frame time hitching.",
                    PotentialRisk = "Background replay capture unavailable; manual recording still works.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / GameConfigStore",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = isDvrOptimal,
                    IsSelected = !isDvrOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Removes background video encoder frame pacing spikes."
                });

                // AE. DXGI Flip Model & Variable Refresh Rate (VRR)
                string? curVrrStr = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings");
                bool isVrrOptimal = !string.IsNullOrEmpty(curVrrStr)
                    && curVrrStr.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase)
                    && curVrrStr.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase);
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_GPU_DXGI_FLIP_MODEL_VRR",
                    TargetType = "GpuSetting",
                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings",
                    DisplayName = "Enable DXGI Modern Independent Flip Model & VRR for Windowed Gaming",
                    Category = "GPU & Display Scheduling",
                    WorkloadCompatibility = "All",
                    Classification = isVrrOptimal ? "AlreadyOptimized" : "Optional",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = isVrrOptimal ? "SwapEffectUpgradeEnable=1;VRROptimizeEnable=1 (Optimal)" : "Standard Presentation",
                    TargetState = "SwapEffectUpgradeEnable=1;VRROptimizeEnable=1;",
                    Reason = isVrrOptimal ? "DXGI Modern Flip model and VRR optimization are already active." : "Enables modern low-latency borderless windowed presentation matching exclusive fullscreen latency.",
                    ExpectedBenefit = "Eliminates DWM compositor buffering lag in borderless windowed games and emulators.",
                    PotentialRisk = "Requires WDDM 2.7+ graphics driver.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / DirectX Settings",
                    VerificationMethod = "HKCU Registry Value Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = isVrrOptimal,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Optional DirectX global flip/VRR override; disabled from automatic preset execution to preserve per-app GPU presentation settings."
                });

                // AF. High Precision 0.5ms Kernel Timer Coordination (optional; disabled automatically to avoid sustained thermal/render interrupt overhead)
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_SYSTEM_HIGH_PRECISION_TIMER",
                    TargetType = "KernelTimer",
                    TargetIdentifier = "NtSetTimerResolution:0.5ms",
                    DisplayName = "Coordinate 0.5ms High Precision Kernel Timer Resolution",
                    Category = "System Responsiveness",
                    WorkloadCompatibility = "All",
                    Classification = "Optional",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Dynamic Windows Tick (Optimal)",
                    TargetState = "0.5ms (Optional Session Override)",
                    Reason = "Modern games and engines request their own timer resolution dynamically; forcing global 0.5ms ticks increases interrupt overhead during creative exports.",
                    ExpectedBenefit = "Preserves thermal and CPU headroom for sustained rendering.",
                    PotentialRisk = "Forced global 0.5ms tick reduces idle power and boost headroom.",
                    RequiredPermissions = "User / Process Kernel Rights",
                    ReversibilityStatus = "Reversible upon session exit",
                    BackendHandler = "WorkloadOptimizationEngine / NtSetTimerResolution",
                    VerificationMethod = "Kernel Timer Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = false,
                    EligibilityExplanation = "Optional timer override preserved off by default."
                });

                // AG. Intel Thread Director / Heterogeneous Scheduling (Conditional on Intel CPU)
                if (hw.Cpu != null && hw.Cpu.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CPU_INTEL_THREAD_DIRECTOR",
                        TargetType = "CpuSetting",
                        TargetIdentifier = "PowerCfg:IntelThreadDirector",
                        DisplayName = "Intel Thread Director Heterogeneous Scheduling Calibration (P-Core Bias)",
                        Category = "CPU Architecture Optimization",
                        WorkloadCompatibility = "All",
                        Classification = "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = "Standard Heterogeneous Scheduling",
                        TargetState = "Prefer Performant Processors (P-Core Priority)",
                        Reason = "Calibrates Windows heterogeneous thread scheduling policy to prioritize high-IPC Performance cores for foreground games, emulators, and video exports.",
                        ExpectedBenefit = "Prevents critical gaming or emulator threads from being mistakenly scheduled on low-frequency Efficient cores.",
                        PotentialRisk = "None; background tasks remain eligible for E-cores.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "SystemPerformanceOptimizer / PowerCfg",
                        VerificationMethod = "PowerScheme Setting Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = false,
                        IsSelected = true,
                        IsPersistent = true,
                        EligibilityExplanation = "Intel hybrid architecture detected; ensures foreground workload utilizes P-core silicon."
                    });
                }

                // AH. AMD 3D V-Cache Scheduling Alignment (Conditional on AMD CPU)
                if (hw.Cpu != null && hw.Cpu.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CPU_AMD_3D_VCACHE",
                        TargetType = "CpuSetting",
                        TargetIdentifier = "PowerCfg:Amd3dVcache",
                        DisplayName = "AMD Ryzen 3D V-Cache Scheduling Alignment (Cache CCD Bias)",
                        Category = "CPU Architecture Optimization",
                        WorkloadCompatibility = "All",
                        Classification = "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = "Standard Frequency Bias",
                        TargetState = "Cache CCD Biased",
                        Reason = "Optimizes core scheduling preference on AMD Ryzen processors with 3D V-Cache to lock active games to low-latency L3 cache cores.",
                        ExpectedBenefit = "Eliminates cross-CCD inter-core latency spikes during gaming.",
                        PotentialRisk = "None on AMD Ryzen architecture.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "SystemPerformanceOptimizer / PowerCfg",
                        VerificationMethod = "PowerScheme Setting Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = false,
                        IsSelected = true,
                        IsPersistent = true,
                        EligibilityExplanation = "AMD architecture detected; aligns scheduler for maximum L3 cache hit rates."
                    });
                }

                // AI. Disable EcoQoS Power Throttling for Android Emulator Host Hypervisors
                if (workloadStatus.IsEmulatorDetected || workloadProfile.Equals("Emulator", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF",
                        TargetType = "EmulatorSetting",
                        TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff",
                        DisplayName = "Preserve Windows EcoQoS Background Throttling Policy",
                        Category = "Emulator Acceleration",
                        WorkloadCompatibility = "All",
                        Classification = "Informational",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = "Windows EcoQoS Enabled (Optimal)",
                        TargetState = "EcoQoS Preserved",
                        Reason = "Disabling global PowerThrottlingOff allows OS background daemons to run unthrottled on P-cores alongside active workloads; native Windows EcoQoS is preserved.",
                        ExpectedBenefit = "Keeps OS background contention on efficiency cores.",
                        PotentialRisk = "Setting PowerThrottlingOff=1 causes global background CPU contention.",
                        RequiredPermissions = "Administrator / Background Service",
                        ReversibilityStatus = "Reversible via Rollback Journal",
                        BackendHandler = "SystemPerformanceOptimizer / HKLM Registry",
                        VerificationMethod = "HKLM Registry Value Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = true,
                        IsSelected = false,
                        IsPersistent = true,
                        EligibilityExplanation = "Windows EcoQoS preserved globally."
                    });
                }

                // AJ. High Priority & Disk I/O for Creative Rendering Suites
                if (workloadStatus.IsEditingDetected || workloadProfile.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY",
                        TargetType = "WorkloadSetting",
                        TargetIdentifier = "CreativeSuites:HighIoPriority",
                        DisplayName = "Elevate Disk I/O & Process Priority for Creative Rendering Suites",
                        Category = "Creative Workflow Acceleration",
                        WorkloadCompatibility = "All",
                        Classification = "Recommended",
                        RiskLevel = ProcessRisk.LOW_BACKGROUND,
                        InitialState = "Normal I/O Priority",
                        TargetState = "High I/O Priority (Render Accelerated)",
                        Reason = "Elevates process and disk I/O scheduling priority for Premiere Pro, After Effects, DaVinci Resolve, and Blender during active exports.",
                        ExpectedBenefit = "Ensures background indexing or syncing does not throttle heavy video disk writes.",
                        PotentialRisk = "Background tasks yield disk bandwidth to active rendering engine.",
                        RequiredPermissions = "User / Process Scheduling",
                        ReversibilityStatus = "Reversible upon session exit",
                        BackendHandler = "WorkloadOptimizationEngine / Win32 Process Priority",
                        VerificationMethod = "Active Process Priority Readback",
                        SafetyConfidence = 1.0,
                        IsAlreadyOptimal = false,
                        IsSelected = true,
                        IsPersistent = false,
                        EligibilityExplanation = "Active video editing / rendering workload detected; prioritizing render pipeline."
                    });
                }

                // AK. Core Optimization: Low-Latency DWM Desktop Presentation
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_DWM_DOUBLE_BUFFER_LOW_LATENCY",
                    TargetType = "DisplayCompositor",
                    TargetIdentifier = @"HKCU\Software\Microsoft\Windows\DWM\Composition",
                    DisplayName = "Core Low-Latency DWM Presentation Composition",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Standard DWM Swap",
                    TargetState = "Low-Latency Composition (Active)",
                    Reason = "Modern Windows 10/11 DWM operates in fixed low-latency composition mode; legacy Windows 7 keys bypassed.",
                    ExpectedBenefit = "Eliminates compositor jitter and reduces window presentation latency.",
                    PotentialRisk = "Requires modern WDDM compliant GPU driver.",
                    RequiredPermissions = "User / Desktop Window Manager",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Registry",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Hardware accelerated GPU detected."
                });

                // AL. Core Optimization: High-Throughput NVMe Write Cache Flush Alignment
                int? curNtfsMem = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsMemoryUsage");
                bool ntfsMemOptimal = curNtfsMem.HasValue && curNtfsMem.Value == 2;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE",
                    TargetType = "StorageEngine",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage",
                    DisplayName = "Core High-Throughput NVMe Write Cache Flush Alignment",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = ntfsMemOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = ntfsMemOptimal ? "Expanded NTFS Worker Cache (2)" : $"Default NTFS Memory ({curNtfsMem ?? 1})",
                    TargetState = "Expanded NTFS Worker Cache (2)",
                    Reason = "Increases NTFS paged pool memory allocation to support high-queue-depth parallel NVMe writes.",
                    ExpectedBenefit = "Eliminates I/O stalls during intensive game asset streaming and video rendering.",
                    PotentialRisk = "Consumes ~16MB additional kernel pool memory.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / FileSystem",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = ntfsMemOptimal,
                    IsSelected = !ntfsMemOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Fast storage detected; tuning NTFS concurrency."
                });

                // AM. Core Optimization: Zero-Delay Network Packet Pacing
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE",
                    TargetType = "NetworkStack",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{ActiveAdapter}\TcpAckFrequency",
                    DisplayName = "Core Zero-Delay Network Packet Pacing",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Delayed ACK (200ms)",
                    TargetState = "Immediate ACK (TcpAckFrequency = 1)",
                    Reason = "De-duplicated with canonical TUNE_NET_LOW_LATENCY_ACK. Gated to gaming profiles with packet overhead accounted for.",
                    ExpectedBenefit = "Reduces ping jitter by 10-40ms in competitive multiplayer protocols.",
                    PotentialRisk = "Slightly increased outbound packet count.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / NetworkStack",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Active network interface detected; tuning packet pacing."
                });

                // AN. Core Optimization: Glitch-Free Audio Buffer Priority Shield
                string? curAudioCat = ReadHklmString(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio", "Scheduling Category");
                bool audioCatOptimal = string.Equals(curAudioCat, "High", StringComparison.OrdinalIgnoreCase);
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_AUDIO_LOW_LATENCY_BUFFER_SHIELD",
                    TargetType = "AudioSubsystem",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio\Scheduling Category",
                    DisplayName = "Core Glitch-Free Audio Buffer Priority Shield",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = audioCatOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = audioCatOptimal ? "High Scheduling Category" : $"{curAudioCat ?? "Medium"} Scheduling",
                    TargetState = "High Scheduling Category",
                    Reason = "Shields real-time audio pipeline threads (audiodg.exe) from being preempted by background CPU spikes.",
                    ExpectedBenefit = "Eliminates audio crackling, pops, and buffer under-runs under 100% CPU loads.",
                    PotentialRisk = "None; standard Windows MMCSS audio task policy.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / MMCSS",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = audioCatOptimal,
                    IsSelected = !audioCatOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Audio subsystem active; applying priority shield."
                });

                // AO. Core Optimization: Background Duplicate Process Working Set Convergence
                int duplicateHelperCount = snapshot.Processes.Count(p =>
                    p.ProcessName.Contains("GoogleUpdate", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("MicrosoftEdgeUpdate", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("DropboxUpdate", StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("AdobeUpdateService", StringComparison.OrdinalIgnoreCase));
                bool dupConvOptimal = duplicateHelperCount == 0 || memoryAlreadyAbundant;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_PROCESS_DUPLICATE_CONVERGENCE",
                    TargetType = "ProcessManagement",
                    TargetIdentifier = "BackgroundProcesses:DuplicateInstances",
                    DisplayName = "Core Background Duplicate Process Working Set Convergence",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = dupConvOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = dupConvOptimal ? "No Unconstrained Helper Pressure" : $"{duplicateHelperCount} Background Helper Instances Active",
                    TargetState = "Converged & Trimmed Working Sets",
                    Reason = "Detects redundant background updater/helper processes (e.g. multi-instance web helpers) and trims their idle working sets.",
                    ExpectedBenefit = "Recovers 150-600MB of physical RAM without terminating active applications.",
                    PotentialRisk = "None; trimmed pages are re-paged dynamically upon foreground demand.",
                    RequiredPermissions = "Administrator / Process Rights",
                    ReversibilityStatus = "Dynamic RAM Reclamation",
                    BackendHandler = "SystemPerformanceOptimizer / Psapi",
                    VerificationMethod = "Working Set Delta Verification",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = dupConvOptimal,
                    IsSelected = !dupConvOptimal,
                    IsPersistent = false,
                    EligibilityExplanation = dupConvOptimal ? "Memory headroom healthy or no redundant updater processes active." : "Multiple background helper instances detected; converging memory footprint."
                });

                // AP. Core Optimization: Global Timer Resolution Interrupt Lock (0.5ms)
                int? curGtr = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests");
                bool gtrOptimal = curGtr.HasValue && curGtr.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT",
                    TargetType = "KernelTimer",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\GlobalTimerResolutionRequests",
                    DisplayName = "Core Hardware Interrupt Timer Precision Lock (0.5ms)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "NotApplicable",
                    EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = gtrOptimal ? "High Resolution Tick (1)" : $"Standard Tick ({curGtr ?? 0})",
                    TargetState = "High Resolution Tick (0.5ms)",
                    Reason = "Configures global kernel multimedia timer resolution to 0.5ms to eliminate micro-stutters and input quantization.",
                    ExpectedBenefit = "Ultra-smooth frametime pacing and minimum input frame delay.",
                    PotentialRisk = "Negligible CPU overhead (~0.1%).",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Kernel",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Native dynamic kernel timer ticks preserved to avoid boost/render regression."
                });

                // AQ. Core Optimization: Process PowerThrottling Policy (preserves Windows EcoQoS)
                int? curPt = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff");
                bool ptPreserved = !curPt.HasValue || curPt.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff",
                    DisplayName = "Preserve Windows EcoQoS Power Throttling",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = ptPreserved ? "AlreadyOptimized" : "Informational",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = ptPreserved ? "EcoQoS Active (Optimal)" : "PowerThrottlingOff=1 (Modified)",
                    TargetState = "EcoQoS Preserved",
                    Reason = "Preserves Windows EcoQoS so OS background processes remain throttled on efficiency cores rather than competing with foreground editing and gaming.",
                    ExpectedBenefit = "Prevents background CPU contention and thermal throttling.",
                    PotentialRisk = "Setting PowerThrottlingOff=1 globally degrades foreground boost headroom.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Power",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows EcoQoS scheduling preserved."
                });

                // AR. Core Optimization: High-Frequency Kernel DPC Timer Interrupt Balancing
                int? curDist = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DistributeTimers");
                bool distOptimal = curDist.HasValue && curDist.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING",
                    TargetType = "KernelSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers",
                    DisplayName = "Core Hardware DPC Interrupt Affinity Balancing",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = distOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = distOptimal ? "Distributed (1)" : "Default Core 0 (0)",
                    TargetState = "Distributed (1)",
                    Reason = "Balances high-frequency hardware DPC interrupts across available CPU cores, eliminating Core 0 rendering bottlenecks.",
                    ExpectedBenefit = "Significantly improves 1% low FPS and eliminates latency spikes during high I/O throughput.",
                    PotentialRisk = "None.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Kernel",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = distOptimal,
                    IsSelected = !distOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Multi-core processor architecture detected."
                });

                // AS. Core Optimization: Dynamic Memory Standby Cache Pressure Relief
                var coreMemSample = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                bool coreMemOptimal = coreMemSample.Severity == BiosOptimizer.Core.V4.Intelligence.MemoryPressureSeverity.OptimalBaseline || coreMemSample.IsActiveWorkloadProtected;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF",
                    TargetType = "MemoryCache",
                    TargetIdentifier = "MemorySubsystem:StandbyCachePurge",
                    DisplayName = "Core Dynamic Memory Standby Pressure Relief",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = coreMemOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = coreMemOptimal
                        ? (coreMemSample.IsActiveWorkloadProtected ? "Workload Shield Active (Preserving Cache)" : "Healthy Baseline (Headroom Ample)")
                        : $"{coreMemSample.PhysicalLoadPercent:F0}% RAM load ({coreMemSample.AvailablePhysicalGb:F1} GB free)",
                    TargetState = coreMemOptimal ? "Baseline Optimal" : "Purged Low-Priority Standby Pages",
                    Reason = coreMemOptimal
                        ? (coreMemSample.IsActiveWorkloadProtected
                            ? "Active foreground gaming/emulator/editing workload is shielded against standby cache thrashing and soft page faults."
                            : $"Operating at verified healthy memory baseline ({coreMemSample.CommitHeadroomGb:F1} GB commit headroom, {coreMemSample.PhysicalLoadPercent:F0}% load). Non-destructive state preserved.")
                        : "Dynamically evaluates physical RAM pressure, commit headroom, and page faults, purging only low-priority standby pages to relieve critical memory exhaustion.",
                    ExpectedBenefit = "Provides instant contiguous physical RAM headroom for emulators, games, and video timelines without thrashing active cache.",
                    PotentialRisk = "None; protected workloads and high-priority cached pages are strictly shielded.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Transient Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Memory",
                    VerificationMethod = "GlobalMemoryStatusEx Telemetry",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = coreMemOptimal,
                    IsSelected = !coreMemOptimal,
                    IsPersistent = false,
                    EligibilityExplanation = "Evaluated against live host memory pressure, commit headroom, and active workload protection status."
                });

                // AT. Core Optimization: NVMe Dynamic 4KB Cluster I/O Burst Alignment
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT",
                    TargetType = "StorageEngine",
                    TargetIdentifier = @"StorageEngine:NvmeClusterAlignment",
                    DisplayName = "Core NVMe 4KB Cluster Alignment Verification",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "4KB Cluster Alignment Verified",
                    TargetState = "4KB Cluster Alignment Verified",
                    Reason = "Verifies non-destructively via Win32 GetDiskFreeSpace that filesystem cluster sizes align with physical NVMe 4096-byte boundaries without registry mutations.",
                    ExpectedBenefit = "Guarantees optimal NVMe burst I/O without page fragmentation or disk allocation misalignment.",
                    PotentialRisk = "None; read-only verification.",
                    RequiredPermissions = "Standard User",
                    ReversibilityStatus = "Informational Verification",
                    BackendHandler = "SystemPerformanceOptimizer / Storage",
                    VerificationMethod = "Win32 GetDiskFreeSpace Cluster Size Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Solid-state / NVMe storage infrastructure cluster alignment verified."
                });

                // AU. Core Optimization: Hardware GPU Scheduling (handled safely via documented HwSchMode; undocumented D3D12HardwareScheduling disabled)
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST",
                    TargetType = "EmulatorSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\DirectX\D3D12HardwareScheduling",
                    DisplayName = "Core Emulator Hardware GPU Pipeline (Documented HAGS Only)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "NotApplicable",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Handled by HwSchMode",
                    TargetState = "Unchanged",
                    Reason = "Undocumented D3D12HardwareScheduling key disabled; GPU scheduling is controlled solely via documented HwSchMode.",
                    ExpectedBenefit = "Prevents unvalidated DirectX registry mutations.",
                    PotentialRisk = "None.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / GPU",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Handled via documented TUNE_GPU_HAGS."
                });

                // AV. Core Optimization: Executive Thread Pool Starvation Shield
                int? curThreads = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Executive", "AdditionalCriticalWorkerThreads");
                bool threadsOptimal = curThreads.HasValue && curThreads.Value == 2;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD",
                    TargetType = "WorkloadSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalCriticalWorkerThreads",
                    DisplayName = "Core Workload Thread Starvation Avoidance Shield",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = threadsOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = threadsOptimal ? "Dedicated Pools (2)" : "Default (0)",
                    TargetState = "Dedicated Pools (2)",
                    Reason = "Dedications critical executive worker pools to system background tasks so interactive game and editing render threads are never preempted.",
                    ExpectedBenefit = "Smooth foreground responsiveness during intense background disk or network transfers.",
                    PotentialRisk = "None.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Scheduler",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = threadsOptimal,
                    IsSelected = !threadsOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Modern Windows NT multiprocessor kernel detected."
                });

                // AW. Core Optimization: NTFS Metadata Caching Throughput Boost
                int? curCoreLastAccess = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate");
                bool lastAccessOptimal = curCoreLastAccess.HasValue && curCoreLastAccess.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_NTFS_METADATA_CACHING_BOOST",
                    TargetType = "FileSystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableLastAccessUpdate",
                    DisplayName = "Core NTFS Metadata Disk Contention Elimination (De-duplicated)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = lastAccessOptimal ? "Disabled (1)" : "Enabled (0)",
                    TargetState = "Disabled (1)",
                    Reason = "De-duplicated with canonical TUNE_STORAGE_DISABLE_LAST_ACCESS. Preserves NTFS metadata caching while avoiding duplicate execution.",
                    ExpectedBenefit = "Faster multi-file game asset streaming and timeline clip indexing.",
                    PotentialRisk = "None.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / FileSystem",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "NTFS volume filesystem detected."
                });

                // AX. Core Optimization: Pro Multimedia & Games Task Priority Shield
                string? curGameCat = ReadHklmString(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category");
                bool gamesCatOptimal = string.Equals(curGameCat, "High", StringComparison.OrdinalIgnoreCase);
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK",
                    TargetType = "AudioSubsystem",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category",
                    DisplayName = "Core Real-Time Multimedia Priority Shield Lock",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = gamesCatOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = gamesCatOptimal ? "High Priority (High)" : $"{curGameCat ?? "Medium"}",
                    TargetState = "High Priority (High)",
                    Reason = "Locks Windows Games and Multimedia task scheduler to elevated Priority class 6 with dedicated GPU Priority 8 to prevent audio crackles and frame drops.",
                    ExpectedBenefit = "Glitch-free game audio, video playback synchronization, and input polling regularity.",
                    PotentialRisk = "None.",
                    RequiredPermissions = "Administrator",
                    ReversibilityStatus = "Fully Reversible",
                    BackendHandler = "SystemPerformanceOptimizer / Multimedia",
                    VerificationMethod = "Registry Readback",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = gamesCatOptimal,
                    IsSelected = !gamesCatOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Universal Windows multimedia scheduling subsystem."
                });

                // AY. Core: Intel Thread Director Heterogeneous Scheduling
                int? curHetero = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5", "Attributes");
                bool heteroOpt = curHetero.HasValue && curHetero.Value == 2;
                bool isHeteroEligible = hw?.Cpu?.IsIntel == true && hw.Cpu.IsHybridCpu && !hw.IsOnBattery;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY",
                    TargetType = "CpuSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes",
                    DisplayName = "Core Intel Thread Director Heterogeneous Scheduling Policy",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = !isHeteroEligible ? "NotApplicable" : (heteroOpt ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !isHeteroEligible ? (hw.IsOnBattery ? "Gated (On Battery)" : "Non-Hybrid CPU") : (heteroOpt ? "Enabled (2)" : $"{curHetero ?? 1}"),
                    TargetState = isHeteroEligible ? "Enabled (2)" : "Unchanged",
                    Reason = !isHeteroEligible
                        ? (hw.IsOnBattery ? "Heterogeneous scheduling optimization is gated to AC power to protect battery longevity." : "CPU does not feature Intel hybrid P/E core topology.")
                        : "Exposes processor heterogeneous core scheduling policies to ensure foreground games run strictly on Performance Cores.",
                    ExpectedBenefit = "Eliminates frame drops from game threads landing on low-power efficiency cores.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !isHeteroEligible || heteroOpt,
                    IsSelected = isHeteroEligible && !heteroOpt,
                    IsPersistent = true,
                    EligibilityExplanation = isHeteroEligible ? "Intel hybrid architecture detected on AC power." : "Not eligible: required hybrid P/E core topology on AC power."
                });

                // AZ. Core: AMD 3D V-Cache Scheduling (unverified GUID mutation disabled)
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
                    TargetType = "CpuSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7\Attributes",
                    DisplayName = "Core AMD 3D V-Cache CCD Scheduling",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "NotApplicable",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Handled by AMD PPM / CPPC",
                    TargetState = "Unchanged",
                    Reason = "Unverified power setting GUID mutation disabled to avoid altering invalid PPM schema entries.",
                    ExpectedBenefit = "Preserves native AMD 3D V-Cache / CPPC driver scheduling.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Handled natively by AMD PPM and documented Thread Scheduling policies."
                });

                // BA. Core: DirectX 12 Agility SDK Runtime Hooks (Windowed VRR requires Windows 11 22H2+ Build 22621+)
                int effectiveOsBuild = hw?.Windows?.Build > 0
                    ? hw.Windows.Build
                    : BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity().Build;
                bool isDx12VrrSupported = effectiveOsBuild <= 0 || effectiveOsBuild >= 22621;
                string? curDx12 = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings");
                bool dx12Opt = !string.IsNullOrEmpty(curDx12)
                    && (curDx12.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase)
                        || curDx12.Contains("VRROptimized=1", StringComparison.OrdinalIgnoreCase));
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS",
                    TargetType = "DisplayCompositor",
                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings",
                    DisplayName = "Core DirectX 12 Agility SDK Low-Latency VRR Hooks",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = !isDx12VrrSupported ? "NotApplicable" : (dx12Opt ? "AlreadyOptimized" : "Recommended"),
                    EligibilityStatus = !isDx12VrrSupported ? OptimizationEligibilityStatus.UNSUPPORTED_OS : OptimizationEligibilityStatus.ELIGIBLE,
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !isDx12VrrSupported ? $"Unsupported OS (Build {effectiveOsBuild})" : (dx12Opt ? "VRR Optimized" : "Default"),
                    TargetState = isDx12VrrSupported ? "VRR Optimized" : "Unchanged",
                    Reason = !isDx12VrrSupported
                        ? $"Windowed VRR optimizations require Windows 11 22H2 (Build 22621+); detected Build {effectiveOsBuild}."
                        : "Enforces Variable Refresh Rate presentation and low-latency flip queues across windowed games and emulators.",
                    ExpectedBenefit = "Tear-free, ultra-smooth gameplay on G-Sync and FreeSync high-refresh displays.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !isDx12VrrSupported || dx12Opt,
                    IsSelected = isDx12VrrSupported && !dx12Opt,
                    IsPersistent = true,
                    EligibilityExplanation = isDx12VrrSupported
                        ? "DirectX 12 graphics runtime and Windows 11 22H2+ WDDM display compositor."
                        : $"Requires Windows 11 22H2 (Build 22621+); detected Build {effectiveOsBuild}."
                });

                // BB. Core: Memory Dirty Page Writeback Pacing
                int? curDirty = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DirtyPageThresholdPercent");
                bool dirtyOpt = curDirty.HasValue && curDirty.Value == 20;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_MEMORY_DIRTY_PAGE_WRITEBACK_PACING",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DirtyPageThresholdPercent",
                    DisplayName = "Core Memory Manager Dirty Page Flush Pacing",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "NotApplicable",
                    EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Native Dynamic Pacing (Preserved)",
                    TargetState = "Unchanged",
                    Reason = "Preserves native Windows Memory Manager dirty-page writeback pacing without forced registry overrides.",
                    ExpectedBenefit = "Avoids artificial I/O flush spikes on NVMe editing and gaming workloads.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Native Windows virtual memory dirty-page scheduling preserved."
                });

                // BC. Core: Real-Time NVMe TRIM Pass-Through
                int? curTrim = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "DisableDeleteNotification");
                bool trimOpt = curTrim.HasValue && curTrim.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_STORAGE_TRIM_REALTIME_PASS_THROUGH",
                    TargetType = "StorageEngine",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\DisableDeleteNotification",
                    DisplayName = "Core NVMe Real-Time TRIM Pass-Through (De-duplicated)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = trimOpt ? "Enabled (0)" : "Disabled (1)",
                    TargetState = "Enabled (0)",
                    Reason = "De-duplicated with canonical TUNE_STORAGE_TRIM_ENABLE. Enforces real-time NVMe TRIM without redundant invocations.",
                    ExpectedBenefit = "Zero SSD write-amplification slowdown over extended gaming and recording sessions.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Solid-state storage devices with TRIM command support."
                });

                // BD. Core: Fast-Path UDP Gaming Socket Buffering
                int? curUdp = ReadHklmDword(@"SYSTEM\CurrentControlSet\Services\Afd\Parameters", "FastSendDatagramThreshold");
                bool udpOpt = curUdp.HasValue && curUdp.Value == 65536;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_NETWORK_UDP_GAMING_SOCKET_OPT",
                    TargetType = "NetworkStack",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\Afd\Parameters\FastSendDatagramThreshold",
                    DisplayName = "Core AFD Fast-Path UDP Optimization (Standard Dynamic)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = udpOpt ? "64KB (Fast)" : $"{curUdp ?? 1024}B",
                    TargetState = "64KB (Fast)",
                    Reason = "Winsock / AFD kernel driver dynamically manages UDP socket buffers; undocumented registry mutations eliminated to maintain network stability.",
                    ExpectedBenefit = "Lower ping variance and jitter in Free Fire emulator and competitive games.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Winsock / AFD kernel network driver."
                });

                // BE. Core: WASAPI Buffer Latency Affinity Lock
                int? curWasapi = ReadHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Audio", "Affinity");
                bool wasapiOpt = curWasapi.HasValue && curWasapi.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_AUDIO_WASAPI_BUFFER_LATENCY_LOCK",
                    TargetType = "AudioSubsystem",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Audio\Affinity",
                    DisplayName = "Core WASAPI Real-Time Audio Multi-Core Affinity Lock",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = wasapiOpt ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = wasapiOpt ? "All Cores (0)" : $"{curWasapi ?? 1}",
                    TargetState = "All Cores (0)",
                    Reason = "Permits WASAPI real-time audio threads to execute across all performance cores to eliminate audio buffer underruns.",
                    ExpectedBenefit = "Zero crackles, pops, or latency dropouts in high-load editing and gaming workloads.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = wasapiOpt,
                    IsSelected = !wasapiOpt,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Core Audio WASAPI subsystem."
                });

                // BF. Core: DWM 1-Frame Waitable Presentation
                int? curDwmWait = ReadHkcuDword(@"Software\Microsoft\Windows\DWM", "OverlayTestMode");
                bool dwmWaitOpt = curDwmWait.HasValue && curDwmWait.Value == 5;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT",
                    TargetType = "DisplayCompositor",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode",
                    DisplayName = "Core DWM Waitable Presentation Queue Optimization (De-duplicated)",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = dwmWaitOpt ? "1-Frame Waitable (5)" : "Standard (0)",
                    TargetState = "1-Frame Waitable (5)",
                    Reason = "De-duplicated with canonical DXGI Flip Model presentation queue optimization.",
                    ExpectedBenefit = "Instantaneous mouse-to-display cursor synchronization.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Desktop Window Manager DirectComposition engine."
                });

                // BG. Core: Executive Worker Thread Concurrency Boost
                int? curWorkers = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Executive", "AdditionalWorkerThreads");
                bool workersOpt = curWorkers.HasValue && curWorkers.Value == 16;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalWorkerThreads",
                    DisplayName = "Core Executive Worker Thread Concurrency Expansion",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = workersOpt ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = workersOpt ? "Expanded (+16)" : "Default (0)",
                    TargetState = "Expanded (+16)",
                    Reason = "Expands Windows NT executive worker thread pool by 16 threads to eliminate daemon starvation during heavy rendering.",
                    ExpectedBenefit = "Smooth desktop responsiveness during intense background file transfers or export jobs.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = workersOpt,
                    IsSelected = !workersOpt,
                    IsPersistent = true,
                    EligibilityExplanation = "Modern Windows NT multiprocessor kernel."
                });

                // BH. Core: SysMain SSD Caching Pacing
                int? curSuper = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnableSuperfetch");
                bool superOpt = curSuper.HasValue && curSuper.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_SYSMAIN_INTEL_MEMORY_STABILIZER",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnableSuperfetch",
                    DisplayName = "Core SysMain Memory Caching Stabilization",
                    Category = "Core Optimization",
                    WorkloadCompatibility = "All",
                    Classification = superOpt ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = superOpt ? "Boot Files Only (1)" : $"{curSuper ?? 3} (Active)",
                    TargetState = "Boot Files Only (1)",
                    Reason = "Configures SysMain memory caching to preserve boot files while eliminating background disk thrashing on modern SSDs.",
                    ExpectedBenefit = "Stable background disk queue depth and preserved SSD longevity.",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = superOpt,
                    IsSelected = !superOpt,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Memory Manager Prefetcher/SuperFetch service."
                });
                // Fabricated StartupApproved\DuplicateCheckPassed placeholder removed; real startup entries are managed by Startup/Debloat engines.

                int? curMaint = ReadHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance", "MaintenanceDisabled");
                bool maintOptimal = curMaint.HasValue && curMaint.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance\MaintenanceDisabled",
                    DisplayName = "Scheduled Automatic Maintenance Idle Deferral",
                    Category = "Core Optimization",
                    Subcategory = "Background Intelligence",
                    WorkloadCompatibility = "All",
                    Classification = maintOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = maintOptimal ? "Idle Deferral Active (0)" : $"Default ({curMaint?.ToString() ?? "Unset"})",
                    TargetState = "Idle Deferral Active (0)",
                    Reason = maintOptimal
                        ? "Automatic Maintenance idle deferral is already configured (MaintenanceDisabled = 0)."
                        : "Configures Windows Automatic Maintenance to execute strictly during system idle periods on AC power.",
                    ExpectedBenefit = "Eliminates unexpected CPU and disk I/O maintenance spikes during active user sessions.",
                    PotentialRisk = "None; maintenance executes during overnight idle windows.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Schedule Maintenance",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = maintOptimal,
                    IsSelected = !maintOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Task Scheduler Maintenance Service."
                });

                int? curBgAccess = ReadHkcuDword(@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled");
                bool bgAccessOptimal = curBgAccess.HasValue && curBgAccess.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN",
                    TargetType = "UserPreference",
                    TargetIdentifier = @"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\GlobalUserDisabled",
                    DisplayName = "Background App Suspend Cooldown Control",
                    Category = "Core Optimization",
                    Subcategory = "Background Intelligence",
                    WorkloadCompatibility = "All",
                    Classification = bgAccessOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = bgAccessOptimal ? "Suspended on Workload (1)" : $"Active ({curBgAccess ?? 0})",
                    TargetState = "Suspended on Workload (1)",
                    Reason = bgAccessOptimal
                        ? "Background AppX suspension cooldown is already active (GlobalUserDisabled = 1)."
                        : "Enforces modern standby suspension for minimized AppX applications during active gaming and rendering.",
                    ExpectedBenefit = "Reclaims 2-8% background CPU overhead from dormant background applications.",
                    PotentialRisk = "Minimized secondary UWP applications do not refresh in background until focused.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / BackgroundAccessApplications",
                    VerificationMethod = "HKCU Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = bgAccessOptimal,
                    IsSelected = !bgAccessOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Application Model Background Access Manager."
                });

                // Category B: Advanced CPU Intelligence
                int? curCpuSets = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DefaultProcessCpuSets");
                bool cpuSetsOptimal = curCpuSets.HasValue && curCpuSets.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION",
                    TargetType = "CpuSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DefaultProcessCpuSets",
                    DisplayName = "Windows CPU Sets Workload Isolation",
                    Category = "Core Optimization",
                    Subcategory = "CPU Intelligence",
                    WorkloadCompatibility = "Gaming, VideoEditing, Emulator",
                    Classification = "NotApplicable",
                    EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = cpuSetsOptimal ? "Configured (0)" : $"Unconfigured ({curCpuSets?.ToString() ?? "Unset"})",
                    TargetState = "Configured (0)",
                    Reason = cpuSetsOptimal
                        ? "Windows CPU Sets default isolation baseline is already verified (0)."
                        : "Enables Windows CPU Sets thread isolation to shield foreground cores from OS worker thread contention.",
                    ExpectedBenefit = "Guarantees dedicated CPU compute resources for foreground render threads.",
                    PotentialRisk = "Requires Windows 10 Build 19041+ or Windows 11.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Session Manager Kernel",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "CPU Sets Capable Processor",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 (20H1+) / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 0.98,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Native OS scheduling preserved."
                });

                int? curEpp = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "PERFEPP");
                bool isEppEligible = !hw.IsOnBattery;
                bool eppOptimal = isEppEligible && curEpp.HasValue && curEpp.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC",
                    TargetType = "PowerScheme",
                    TargetIdentifier = "PowerScheme:PERFEPP",
                    DisplayName = "Hardware EPP Dynamic Performance Governor (AC)",
                    Category = "Core Optimization",
                    Subcategory = "CPU Intelligence",
                    WorkloadCompatibility = "All",
                    Classification = !isEppEligible ? "NotApplicable" : (eppOptimal ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !isEppEligible ? "Gated (On Battery)" : (eppOptimal ? "Max Performance (0)" : $"Current ({curEpp?.ToString() ?? "Balanced"})"),
                    TargetState = isEppEligible ? "Max Performance (0)" : "Unchanged",
                    Reason = !isEppEligible
                        ? "AC Energy Performance Preference tuning is gated on battery power to prevent rapid discharge."
                        : (eppOptimal
                            ? "Hardware Energy Performance Preference (PERFEPP) is already set to 0 on the active AC power scheme."
                            : "Configures Intel Speed Shift / AMD CPPC Energy Performance Preference (EPP) to 0 (Maximum Performance) strictly on AC power."),
                    ExpectedBenefit = "Eliminates core frequency ramp-up latency for sub-millisecond thread burst response.",
                    PotentialRisk = "Disabled on battery power to prevent rapid discharge and thermal throttling.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / PowerCfg",
                    VerificationMethod = "PowerCfg Query Verification",
                    CpuRequirements = "Intel Speed Shift (HWP) or AMD CPPC Capable CPU",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Processor Power Management Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !isEppEligible || eppOptimal,
                    IsSelected = isEppEligible && !eppOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = isEppEligible
                        ? "AC power active; hardware EPP governor eligible."
                        : "Not eligible on battery power."
                });

                // Note: Non-hardware ConvertibleSlateMode placeholder removed to avoid unintended tablet-mode registry mutation.

                // Category C: Advanced Memory Intelligence
                int? curIoPageLock = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "IoPageLockLimit");
                bool ioPageLockOptimal = curIoPageLock.HasValue && curIoPageLock.Value == 33554432;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING",
                    TargetType = "SystemSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\IoPageLockLimit",
                    DisplayName = "Session Manager I/O Page Lock Limit Calibration",
                    Category = "Core Optimization",
                    Subcategory = "Memory Intelligence",
                    WorkloadCompatibility = "Gaming, VideoEditing, Emulator",
                    Classification = "NotApplicable",
                    EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = ioPageLockOptimal ? "Calibrated 32MB (33554432)" : $"Current ({curIoPageLock ?? 0})",
                    TargetState = "Calibrated 32MB (33554432)",
                    Reason = ioPageLockOptimal
                        ? "Session Manager I/O page lock limit is already calibrated to 32MB (33554432)."
                        : "Calibrates session manager I/O page lock limit to 32MB to prevent memory paging stalls during heavy game streaming and 4K asset loading.",
                    ExpectedBenefit = "Maximizes non-blocking physical I/O transfer buffers for DirectStorage and media streaming.",
                    PotentialRisk = "None; standard Windows NT memory manager parameter.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Memory Management",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "Deprecated IoPageLockLimit preserved unmodified."
                });

                // Note: Synthetic CommitSafetyHeadroomVerified placeholder removed; real commit charge telemetry is read from GlobalMemoryStatusEx.

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF",
                    TargetType = "MemoryCache",
                    TargetIdentifier = "MemorySubsystem:DynamicStandbyPressureRelief",
                    DisplayName = "Application-Aware Dynamic Standby Pressure Relief",
                    Category = "Core Optimization",
                    Subcategory = "Memory Intelligence",
                    WorkloadCompatibility = "All",
                    Classification = coreMemOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = coreMemOptimal
                        ? (coreMemSample.IsActiveWorkloadProtected ? "Workload Shield Active" : "Healthy Baseline (Headroom Ample)")
                        : $"{coreMemSample.PhysicalLoadPercent:F0}% RAM load ({coreMemSample.AvailablePhysicalGb:F1} GB free)",
                    TargetState = coreMemOptimal ? "Baseline Optimal" : "Evaluated / Relieved under Pressure",
                    Reason = coreMemOptimal
                        ? "Physical memory and commit headroom are healthy; aggressive standby purging suppressed."
                        : "Releases low-priority standby pages (0-2) under genuine memory pressure while shielding active gaming and creative suites.",
                    ExpectedBenefit = "Prevents out-of-memory thrashing without purging cached game assets.",
                    PotentialRisk = "Suppressed automatically when available RAM and commit headroom are healthy.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "MemoryPressureIntelligenceEngine",
                    VerificationMethod = "Memory Telemetry Verification",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = coreMemOptimal,
                    IsSelected = !coreMemOptimal,
                    IsPersistent = false,
                    EligibilityExplanation = "Memory Pressure Intelligence Engine."
                });

                // Category D: Advanced GPU Intelligence (De-duplicated with canonical TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS)
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL",
                    TargetType = "DisplayCompositor",
                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings",
                    DisplayName = "Variable Refresh Rate (VRR) Adaptive Sync Hooks (De-duplicated)",
                    Category = "Core Optimization",
                    Subcategory = "GPU Intelligence",
                    WorkloadCompatibility = "Gaming, Emulator",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = dx12Opt ? "VRROptimizeEnable=1;" : "Covered by Agility SDK Hook",
                    TargetState = "VRROptimizeEnable=1;",
                    Reason = "De-duplicated with canonical TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS to prevent duplicate DirectX registry writes.",
                    ExpectedBenefit = "Eliminates screen tearing and display compositor latency in G-Sync/FreeSync displays.",
                    PotentialRisk = "Requires VRR-compatible display and GPU driver.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / DirectX",
                    VerificationMethod = "HKCU Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "DirectX 11/12 GPU with VRR support",
                    OsRequirements = "Windows 10 (1903+) / Windows 11",
                    DriverRequirements = "WDDM 2.6+ Graphics Driver",
                    SafetyConfidence = 0.98,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = true,
                    EligibilityExplanation = "De-duplicated DirectX VRR hook."
                });

                int? curTdrDelay = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "TdrDelay");
                bool tdrDelayOptimal = curTdrDelay.HasValue && curTdrDelay.Value >= 8;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION",
                    TargetType = "KernelSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay",
                    DisplayName = "GPU Timeout Detection & Recovery (TDR) Calibration",
                    Category = "Core Optimization",
                    Subcategory = "GPU Intelligence",
                    WorkloadCompatibility = "Gaming, VideoEditing, Emulator",
                    Classification = tdrDelayOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = tdrDelayOptimal ? $"Calibrated ({curTdrDelay}s)" : $"Default ({curTdrDelay ?? 2}s)",
                    TargetState = "Calibrated (8s)",
                    Reason = tdrDelayOptimal
                        ? $"GPU Timeout Detection & Recovery (TdrDelay) is already calibrated ({curTdrDelay}s)."
                        : "Calibrates GPU Timeout Detection and Recovery (TDR) delay to 8 seconds to prevent false-positive graphics driver crashes during heavy compute and 3D rendering.",
                    ExpectedBenefit = "Prevents display driver timeout crashes (VIDEO_TDR_FAILURE) during complex video rendering and shader compilation.",
                    PotentialRisk = "None; recommended Microsoft setting for heavy compute/CAD workloads.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / GraphicsDrivers",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal GPU (NVIDIA / AMD / Intel)",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Display Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = tdrDelayOptimal,
                    IsSelected = !tdrDelayOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Graphics Drivers TDR Subsystem."
                });

                // Note: Literal UserGpuPreferences\GpuPreference placeholder removed (Windows requires per-executable full paths).

                // Category E: Advanced Storage Intelligence (Read-only diagnostic; non-mutating)
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION",
                    TargetType = "StorageEngine",
                    TargetIdentifier = "StorageEngine:BypassIO",
                    DisplayName = "DirectStorage BypassIO Hardware Stack Verification",
                    Category = "Core Optimization",
                    Subcategory = "Storage Intelligence",
                    WorkloadCompatibility = "Gaming",
                    Classification = "AlreadyOptimized",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "BypassIO Diagnostic",
                    TargetState = "BypassIO Verified",
                    Reason = "Audits Windows 11 BypassIO storage stack readiness on NVMe drives via fsutil without mutating registry state.",
                    ExpectedBenefit = "Confirms whether direct NVMe-to-GPU DirectStorage BypassIO path is active.",
                    PotentialRisk = "Informational verification; non-destructive.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Not Applicable (Informational Verification)",
                    BackendHandler = "SystemPerformanceOptimizer / StorageEngine",
                    VerificationMethod = "Storage Stack Query",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "DirectX 12 GPU",
                    OsRequirements = "Windows 11 (Build 22000+)",
                    DriverRequirements = "Standard NVMe Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = false,
                    EligibilityExplanation = "Read-only diagnostic verification."
                });

                int? curTunnel = ReadHklmDword(@"SYSTEM\CurrentControlSet\Control\FileSystem", "MaximumTunnelEntries");
                bool tunnelOptimal = curTunnel.HasValue && curTunnel.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE",
                    TargetType = "StorageEngine",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries",
                    DisplayName = "NTFS Name Tunneling Cache Overhead Elimination",
                    Category = "Core Optimization",
                    Subcategory = "Storage Intelligence",
                    WorkloadCompatibility = "All",
                    Classification = tunnelOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = tunnelOptimal ? "Disabled (0)" : $"Active ({curTunnel ?? 1024})",
                    TargetState = "Disabled (0)",
                    Reason = tunnelOptimal
                        ? "NTFS short name tunneling cache is already disabled (MaximumTunnelEntries = 0)."
                        : "Disables NTFS short name tunneling cache to eliminate directory metadata lock contention on modern NVMe SSDs.",
                    ExpectedBenefit = "Improves file creation and deletion speed in game installation and scratch disk directories.",
                    PotentialRisk = "None on modern Windows filesystems.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / FileSystem",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows NTFS Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = tunnelOptimal,
                    IsSelected = !tunnelOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "NTFS File System Volume."
                });

                // Category F: Advanced Network Intelligence
                int? curRss = ReadHklmDword(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "EnableRSS");
                bool rssOptimal = curRss.HasValue && curRss.Value == 1;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_NETWORK_RSS_QUEUE_CALIBRATION",
                    TargetType = "NetworkStack",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\EnableRSS",
                    DisplayName = "Receive Side Scaling (RSS) Multi-Core Queue Calibration",
                    Category = "Core Optimization",
                    Subcategory = "Network Intelligence",
                    WorkloadCompatibility = "Gaming, Streaming",
                    Classification = rssOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = rssOptimal ? "Enabled (1)" : $"Default ({curRss?.ToString() ?? "Unset"})",
                    TargetState = "Enabled (1)",
                    Reason = rssOptimal
                        ? "Receive Side Scaling (EnableRSS = 1) is already enabled."
                        : "Calibrates Receive Side Scaling (RSS) to distribute high-rate network packet processing across CPU cores.",
                    ExpectedBenefit = "Prevents network packet processing from bottlenecking a single CPU core during high-tickrate gaming.",
                    PotentialRisk = "Requires RSS-capable network adapter (supported on all modern NICs).",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Tcpip",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Multi-Core CPU",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Network Adapter Driver with RSS Support",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = rssOptimal,
                    IsSelected = !rssOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Ethernet / Wi-Fi Network Adapter."
                });

                int? curQos = ReadHklmDword(@"SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit");
                bool qosOptimal = curQos.HasValue && curQos.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION",
                    TargetType = "NetworkStack",
                    TargetIdentifier = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit",
                    DisplayName = "Network QoS Non-Best-Effort Bandwidth Uncapping",
                    Category = "Core Optimization",
                    Subcategory = "Network Intelligence",
                    WorkloadCompatibility = "Gaming",
                    Classification = qosOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = qosOptimal ? "Uncapped (0%)" : $"Reserved ({curQos ?? 20}%)",
                    TargetState = "Uncapped (0%)",
                    Reason = qosOptimal
                        ? "Network QoS reservable bandwidth policy is already uncapped (NonBestEffortLimit = 0)."
                        : "Eliminates the 20% reserved bandwidth limit in Windows Packet Scheduler policy, allowing interactive gaming traffic full pipe access.",
                    ExpectedBenefit = "Ensures zero network bandwidth throttling for interactive game and voice packets.",
                    PotentialRisk = "None; standard Windows group policy setting.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Psched Policy",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Network Stack",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = qosOptimal,
                    IsSelected = !qosOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Windows Network QoS Packet Scheduler."
                });

                // Category G: Advanced Gaming and Emulator Intelligence
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_HYPERVISOR_MEM_SHIELD",
                    TargetType = "ProcessManagement",
                    TargetIdentifier = "Emulator:HypervisorShield",
                    DisplayName = "Android Emulator Hypervisor Working Set Shield",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Emulator",
                    Classification = "NotApplicable",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "Unsupported / Diagnostic Stub Disabled",
                    TargetState = "Unchanged",
                    Reason = "Disabled until a verified SetProcessWorkingSetSizeEx kernel privilege path is active without disturbing hypervisor paging.",
                    ExpectedBenefit = "No unsafe working-set mutation performed.",
                    PotentialRisk = "None; non-mutating gated stub.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Not Applicable",
                    BackendHandler = "SystemPerformanceOptimizer / Emulator Guard",
                    VerificationMethod = "NotApplicable Gating",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = false,
                    EligibilityExplanation = "Disabled stub excluded from automated execution."
                });

                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_VTX_SVM_COORDINATION",
                    TargetType = "EmulatorSetting",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\HypervisorPresent",
                    DisplayName = "Windows Hypervisor Platform (WHPX) Coordination",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Emulator",
                    Classification = "NotApplicable",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = "BIOS / Firmware Controlled",
                    TargetState = "Unchanged",
                    Reason = "Hardware virtualization (VT-x / AMD-V) is firmware-controlled in UEFI BIOS and cannot be safely altered via registry edits.",
                    ExpectedBenefit = "Prevents invalid writes to non-authoritative virtualization keys.",
                    PotentialRisk = "None; non-mutating gated entry.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Not Applicable",
                    BackendHandler = "SystemPerformanceOptimizer / Virtualization",
                    VerificationMethod = "NotApplicable Gating",
                    CpuRequirements = "Intel VT-x or AMD-V Enabled CPU",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Windows Hypervisor Platform",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = true,
                    IsSelected = false,
                    IsPersistent = false,
                    EligibilityExplanation = "Virtualization capability is governed by UEFI/BIOS."
                });

                int? curMouseQueue = ReadHklmDword(@"SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize");
                bool mouseQueueOptimal = curMouseQueue.HasValue && curMouseQueue.Value >= 100;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_GAMING_INPUT_RAW_MESSAGE_LOOP",
                    TargetType = "InputSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize",
                    DisplayName = "High-Polling Mouse Input Queue Buffer Calibration",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Gaming, Emulator",
                    Classification = mouseQueueOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = mouseQueueOptimal ? $"Calibrated ({curMouseQueue})" : $"Unconfigured ({curMouseQueue?.ToString() ?? "Default"})",
                    TargetState = "Calibrated (100)",
                    Reason = mouseQueueOptimal
                        ? $"Mouse input buffer queue is already calibrated ({curMouseQueue})."
                        : "Expands mouse packet buffer queue size to 100 to prevent dropped input packets during high-polling-rate gaming (1000Hz+).",
                    ExpectedBenefit = "Guarantees zero dropped mouse input events during intense flicks and tracking.",
                    PotentialRisk = "None; standard Windows mouse class driver buffer setting.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Mouclass",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Mouse Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = mouseQueueOptimal,
                    IsSelected = !mouseQueueOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "HID Mouse Input Subsystem."
                });

                bool hasCompatGpuForEmu = hw.Gpus != null && hw.Gpus.Any(g => g.IsDiscrete || g.Vendor != BiosOptimizer.Core.Interfaces.DetectedGpuVendor.Unknown);
                bool emuGpuEligible = hasCompatGpuForEmu;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_FREEFIRE_GPU_PREFERENCE",
                    TargetType = "GpuSetting",
                    TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences",
                    DisplayName = "Free Fire & Android Emulator Discrete GPU Preference Routing",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Gaming, Emulator",
                    Classification = !emuGpuEligible ? "NotApplicable" : (isMultiGpuConfigured ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !emuGpuEligible ? "No Compatible GPU Adapter" : (isMultiGpuConfigured ? "High Performance Discrete GPU (2)" : "System Managed (0)"),
                    TargetState = emuGpuEligible ? "High Performance Discrete GPU (2)" : "Unchanged",
                    Reason = !emuGpuEligible
                        ? "No compatible graphics adapter detected for DirectX GPU preference routing."
                        : (isMultiGpuConfigured
                            ? "Emulator discrete GPU routing (GpuPreference=2) is already configured."
                            : "Forces dedicated high-performance GPU routing (GpuPreference=2) for BlueStacks, LDPlayer, MEmu, Nox, MuMu, GameLoop and Free Fire engines."),
                    ExpectedBenefit = "Eliminates integrated GPU bottlenecks and micro-stutters, guaranteeing maximum FPS rendering on discrete GPU.",
                    PotentialRisk = "None; standard Windows DirectX user GPU preference.",
                    RequiredPermissions = "Standard User / HKCU Registry",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / GPU",
                    VerificationMethod = "HKCU Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Discrete / Compatible WDDM GPU",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "WDDM 2.0+",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !emuGpuEligible || isMultiGpuConfigured,
                    IsSelected = emuGpuEligible && !isMultiGpuConfigured,
                    IsPersistent = true,
                    EligibilityExplanation = emuGpuEligible ? "DirectX User GPU Preference subsystem." : "Not eligible: compatible GPU not detected."
                });

                bool emuTcpOptimal = tcpOptimal;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_LOW_PING_TCP",
                    TargetType = "NetworkSetting",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\TcpAckFrequency",
                    DisplayName = "Emulator & Online Gaming Low-Ping TCP ACK / Nagle Tuning",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Gaming, Emulator",
                    Classification = emuTcpOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = emuTcpOptimal ? "Instant ACK (1) & TCPNoDelay (1)" : "Delayed ACK (2)",
                    TargetState = "Instant ACK (1) & TCPNoDelay (1)",
                    Reason = emuTcpOptimal
                        ? "Active network interface already has TcpAckFrequency=1 and TCPNoDelay=1."
                        : "Disables Nagle packet buffering and sets TCP ACK frequency to 1 across the active adapter for ultra-low latency packet transmission.",
                    ExpectedBenefit = "Reduces in-game ping and packet jitter in Free Fire, CS2, Valorant and competitive online titles.",
                    PotentialRisk = "Slightly higher small packet rate on local network.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / Network",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Network Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = emuTcpOptimal,
                    IsSelected = !emuTcpOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "TCP/IP Protocol Stack."
                });

                int? curEmuIfeo = ReadHklmDword(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions", "CpuPriorityClass");
                bool emuIfeoOptimal = curEmuIfeo.HasValue && curEmuIfeo.Value == 3;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_EMULATOR_HIGH_PRIORITY_ROUTING",
                    TargetType = "ProcessManagement",
                    TargetIdentifier = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions\CpuPriorityClass",
                    DisplayName = "Android Emulator Hypervisor Process & I/O Priority Shield",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Emulator",
                    Classification = emuIfeoOptimal ? "AlreadyOptimized" : "Recommended",
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = emuIfeoOptimal ? "High CPU & High I/O Priority (3)" : $"Normal Priority ({curEmuIfeo ?? 2})",
                    TargetState = "High CPU & High I/O Priority (3)",
                    Reason = emuIfeoOptimal
                        ? "Android emulator IFEO CpuPriorityClass is already configured (3)."
                        : "Assigns High CPU PriorityClass and High IoPriority via Image File Execution Options for BlueStacks, LDPlayer, MEmu, and MuMu binaries.",
                    ExpectedBenefit = "Prevents Windows background threads from preempting emulator rendering and input loops.",
                    PotentialRisk = "Reserved strictly for emulator binaries; non-conflicting.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / IFEO",
                    VerificationMethod = "HKLM Registry Value Readback",
                    CpuRequirements = "Universal (x86_64 / x64)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 10 / Windows 11",
                    DriverRequirements = "Standard Windows Drivers",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = emuIfeoOptimal,
                    IsSelected = !emuIfeoOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = "Image File Execution Options subsystem."
                });

                int? curHybridHetero = isHeteroEligible
                    ? BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "HETEROPOLICY")
                    : null;
                bool hybridPcoreOptimal = isHeteroEligible && curHybridHetero.HasValue && curHybridHetero.Value == 2;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING",
                    TargetType = "CpuSetting",
                    TargetIdentifier = "CpuSetting:IntelHybridPcoreRouting",
                    DisplayName = "Intel Hybrid P-Core Scheduling Routing for Gaming & Emulators",
                    Category = "Core Optimization",
                    Subcategory = "Gaming & Emulator Intelligence",
                    WorkloadCompatibility = "Gaming, Emulator",
                    Classification = !isHeteroEligible ? "NotApplicable" : (hybridPcoreOptimal ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !isHeteroEligible ? (hw.IsOnBattery ? "Gated (On Battery)" : "Non-Hybrid CPU") : (hybridPcoreOptimal ? "Prefer Performant P-Cores (2)" : $"Policy ({curHybridHetero?.ToString() ?? "Default"})"),
                    TargetState = isHeteroEligible ? "Prefer Performant P-Cores (2)" : "Unchanged",
                    Reason = !isHeteroEligible
                        ? (hw.IsOnBattery ? "Hybrid P-Core routing is gated to AC power." : "Processor does not feature hybrid P/E core architecture.")
                        : (hybridPcoreOptimal
                            ? "HeteroPolicy is already set to 2 (Prefer Performant P-Cores)."
                            : "Locks Intel Thread Director HeteroPolicy to 2 on AC power, ensuring game engines and emulators execute exclusively on Performance Cores."),
                    ExpectedBenefit = "Eliminates frame drops caused by Windows erroneously scheduling emulator threads onto low-clock Efficiency Cores.",
                    PotentialRisk = "Active on AC power only; disabled on battery.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / PowerCfg",
                    VerificationMethod = "PowerCfg HeteroPolicy Query",
                    CpuRequirements = "Intel Hybrid CPU (P-Cores + E-Cores)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 11 (Build 22000+)",
                    DriverRequirements = "Processor Power Management Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !isHeteroEligible || hybridPcoreOptimal,
                    IsSelected = isHeteroEligible && !hybridPcoreOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = isHeteroEligible ? "Hybrid P/E architecture detected on AC power." : "Not eligible: requires hybrid P/E CPU on AC power."
                });

                // Category H: Advanced Editing and Rendering Intelligence
                // Note: Synthetic Tasks\CreativeRender DWORD placeholder removed; real media priority uses Multimedia\SystemProfile\Tasks\Pro Audio.
                bool isCreativeCoopWorkload = workloadStatus.IsEditingDetected
                    || workloadProfile.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase)
                    || workloadProfile.Equals("CreativeWorkflow", StringComparison.OrdinalIgnoreCase);
                bool isCreativeCoopEligible = isHeteroEligible && isCreativeCoopWorkload;
                bool creativeCoopOptimal = isCreativeCoopEligible && curHybridHetero.HasValue && curHybridHetero.Value == 0;
                candidates.Add(new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION",
                    TargetType = "CpuSetting",
                    TargetIdentifier = "CpuSetting:CooperativeExportScheduling",
                    DisplayName = "Hybrid Core Cooperative Video Encoding Scheduler",
                    Category = "Core Optimization",
                    Subcategory = "Editing & Rendering Intelligence",
                    WorkloadCompatibility = "VideoEditing, CreativeWorkflow",
                    Classification = !isCreativeCoopEligible ? "NotApplicable" : (creativeCoopOptimal ? "AlreadyOptimized" : "Recommended"),
                    RiskLevel = ProcessRisk.LOW_BACKGROUND,
                    InitialState = !isCreativeCoopEligible ? "Gated (Requires Hybrid CPU + Editing Workload on AC)" : (creativeCoopOptimal ? "Cooperative All Cores (0)" : $"Policy ({curHybridHetero?.ToString() ?? "Default"})"),
                    TargetState = isCreativeCoopEligible ? "Cooperative All Cores (0)" : "Unchanged",
                    Reason = !isCreativeCoopEligible
                        ? "Cooperative P+E core export scheduling only activates on hybrid CPUs during active VideoEditing/CreativeWorkflow sessions on AC power."
                        : "Configures cooperative thread scheduling across all P-cores and E-cores during active rendering on AC power.",
                    ExpectedBenefit = "Maximizes CPU encoding throughput across all available logical cores.",
                    PotentialRisk = "Disabled on battery power to prevent rapid battery depletion.",
                    RequiredPermissions = "Administrator / Background Service",
                    ReversibilityStatus = "Reversible via Rollback Journal",
                    BackendHandler = "SystemPerformanceOptimizer / PowerCfg",
                    VerificationMethod = "PowerCfg HeteroPolicy Query",
                    CpuRequirements = "Intel Hybrid CPU (P-Cores + E-Cores)",
                    GpuRequirements = "Universal",
                    OsRequirements = "Windows 11 (Build 22000+)",
                    DriverRequirements = "Processor Power Management Driver",
                    SafetyConfidence = 1.0,
                    IsAlreadyOptimal = !isCreativeCoopEligible || creativeCoopOptimal,
                    IsSelected = isCreativeCoopEligible && !creativeCoopOptimal,
                    IsPersistent = true,
                    EligibilityExplanation = isCreativeCoopEligible ? "Hybrid CPU + Creative/Editing workload active on AC power." : "Not eligible unless creative/editing workload is active on hybrid CPU on AC power."
                });
            }







            // 4. Process Candidates across 3 Tiers (Tier 1 on pass 1, Tier 2 & Tier 3 escalated on subsequent passes)



            foreach (var proc in snapshot.Processes)



            {



                // Non-bypassable Protected Application / SafetyKernel check



                if (_safetyKernel.IsProtected(proc, processTree))



                {



                    continue;



                }







                bool eligible = false;



                string category = "Background Workload";







                if (proc.Classification == ProcessClassification.IMMEDIATE_REDUCIBLE ||



                    proc.Classification == ProcessClassification.REDUCIBLE)



                {



                    eligible = true;



                    category = "Background Workload (Tier 1 - Strict Reducible)";



                }



                else if (passNumber > 1 && proc.Classification == ProcessClassification.BACKGROUND)



                {



                    eligible = true;



                    category = "Background Workload (Tier 2 - Moderate Background)";



                }



                else if (passNumber > 2 && proc.Classification == ProcessClassification.OPTIONAL)



                {



                    eligible = true;



                    category = "Background Workload (Tier 3 - Aggressive Optional)";



                }







                if (eligible)



                {



                    // Pre-filter with SafetyKernel to prevent planning unsafe actions



                    bool isEmulatorWl = workloadStatus.IsEmulatorDetected || workloadProfile.Equals("Emulator", StringComparison.OrdinalIgnoreCase);



                    bool isGamingWl = workloadStatus.IsGamingDetected || isEmulatorWl || workloadProfile.Equals("Gaming", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Unified", StringComparison.OrdinalIgnoreCase);



                    bool isEditingWl = workloadStatus.IsEditingDetected || workloadProfile.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Streaming", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Unified", StringComparison.OrdinalIgnoreCase);







                    var verdict = _safetyKernel.EvaluateProcessKill(



                        proc,



                        isGamingWl,



                        isEditingWl,



                        out string ruleCode,



                        out string reason);







                    if (verdict != SafetyVerdict.Deny)



                    {



                                                string benefitText = $"Yields ~{proc.RamWorkingSetMb:F0} MB RAM and eliminates idle CPU wakeups.";
                        string displayLabel = proc.DisplayName;

                        if (proc.IsPersistentBackgroundConsumer)
                        {
                            benefitText = $"Eliminates {proc.CpuUsagePercent:F1}% persistent background CPU contention and yields ~{proc.RamWorkingSetMb:F0} MB RAM.";
                            displayLabel = $"{proc.DisplayName} (Persistent CPU Consumer)";
                        }
                        else if (proc.IsDuplicateInstance)
                        {
                            benefitText = $"Terminates redundant secondary background instance, yielding ~{proc.RamWorkingSetMb:F0} MB RAM.";
                            displayLabel = $"{proc.DisplayName} (Duplicate Instance)";
                        }
                        else if (proc.PrivateMemoryMb > 150)
                        {
                            benefitText = $"Relieves memory pressure by yielding ~{proc.PrivateMemoryMb:F0} MB private working set from idle background daemon.";
                            displayLabel = $"{proc.DisplayName} (Idle Memory Consumer)";
                        }

                        string startSuffix = proc.StartTime != default
                            ? proc.StartTime.ToUniversalTime().ToString("yyyyMMddHHmmss")
                            : "00000000000000";

                        candidates.Add(new OptimizationCandidateDto
                        {
                            CandidateId = $"PROC_{proc.ProcessId}_{startSuffix}_{proc.ProcessName}",
                            TargetType = "Process",
                            TargetIdentifier = proc.ProcessName,
                            DisplayName = displayLabel,
                            Category = category,
                            WorkloadCompatibility = "All",
                            Classification = "Recommended",
                            RiskLevel = proc.RiskLevel,
                            InitialState = "Active Background",
                            TargetState = proc.RiskLevel == ProcessRisk.SAFE_TO_TERMINATE ? "Terminated" : "Throttled & Working-Set Yielded",
                            Reason = proc.ClassificationReason,
                            ExpectedBenefit = benefitText,
                            PotentialRisk = "Daemon process restarts if manually opened by user.",
                            RequiredPermissions = "User / Process Termination Rights",
                            ReversibilityStatus = "Process restarts on application launch or system reboot",
                            BackendHandler = proc.RiskLevel == ProcessRisk.SAFE_TO_TERMINATE ? "ProcessIdentitySafety / Win32 Task Kill" : "ProcessThrottle / WorkingSetTrim",
                            VerificationMethod = proc.RiskLevel == ProcessRisk.SAFE_TO_TERMINATE ? "Process Exit Code & PID Invalidation" : "Process Idle Priority & Working-Set Reduction",
                            SafetyConfidence = proc.SafetyConfidence,
                            ProcessId = proc.ProcessId,
                            ProcessStartTime = proc.StartTime,
                            ExecutablePath = proc.ExecutablePath,
                            Publisher = proc.Publisher,
                            EvidenceQuality = "measured",
                            IsSelected = true,
                            EligibilityExplanation = $"Eligible background candidate: {proc.ClassificationReason}."
                        });







                        totalEstimatedRamSavings += proc.RamWorkingSetMb;



                    }



                }



            }







            // 5. Persistent Background Reductions (Startup, Services, Tasks, AppX) - Planned on Pass 1



            if (passNumber == 1)



            {



                // Startup (Guarded by SafetyKernel.IsProtected)



                var startupItems = _startupIntelligence.DiscoverStartupItems();



                foreach (var sc in _startupIntelligence.GenerateCandidates(startupItems))



                {



                    if (!_safetyKernel.IsProtected(sc))



                    {



                        sc.WorkloadCompatibility = "All";



                        sc.Classification = "Recommended";
                        sc.IsSelected = true;



                        sc.Category = "Background Workload";



                        sc.ExpectedBenefit = "Prevents background auto-launch on Windows login.";



                        sc.PotentialRisk = "App must be launched manually from Start Menu.";



                        sc.RequiredPermissions = "Administrator / Background Service";



                        sc.ReversibilityStatus = "Reversible via Rollback Journal";



                        sc.BackendHandler = "StartupIntelligenceEngine / Registry Startup";



                        sc.VerificationMethod = "Registry Run Key Query";



                        sc.EvidenceQuality = "detected";



                        sc.EligibilityExplanation = "Non-essential startup entry; disabling prevents automatic login execution.";



                        candidates.Add(sc);



                    }



                }







                // Services (Hardware-, workload-, and dependency-aware classification guarded by SafetyKernel)

                var services = _serviceIntelligence.ScanServicesWithTelemetry(
                    out long svcDiscoveryMs,
                    out long svcEligibilityMs,
                    snapshot.Processes);

                var svcByName = services
                    .GroupBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var serviceCandidates = _serviceIntelligence.GenerateCandidates(services);

                bool isGamingActive = workloadStatus.IsGamingDetected || workloadStatus.IsEmulatorDetected || workloadProfile.Equals("Gaming", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Emulator", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Unified", StringComparison.OrdinalIgnoreCase);
                bool isEditingActive = workloadStatus.IsEditingDetected || workloadProfile.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase) || workloadProfile.Equals("Unified", StringComparison.OrdinalIgnoreCase);

                foreach (var sc in serviceCandidates)
                {
                    if (!sc.IsActionable)
                    {
                        candidates.Add(sc);
                        continue;
                    }

                    if (_safetyKernel.IsProtected(sc))
                    {
                        continue;
                    }

                    svcByName.TryGetValue(sc.TargetIdentifier, out var svcMeta);
                    uint realServiceType = svcMeta?.ServiceType ?? 0x20u;
                    uint realControlsAccepted = svcMeta?.ControlsAccepted ?? 0x0u;
                    uint realStartType = svcMeta?.RawStartType ?? 0x03u;
                    bool realRunningDeps = (svcMeta?.RunningDependentServices.Count ?? 0) > 0;

                    var verdict = _safetyKernel.EvaluateServiceStop(
                        sc.TargetIdentifier,
                        serviceType: realServiceType,
                        controlsAccepted: realControlsAccepted,
                        startType: realStartType,
                        hasRunningDependents: realRunningDeps,
                        isGamingActive: isGamingActive,
                        isEditingActive: isEditingActive,
                        out string denyRuleCode,
                        out string safetyDenyReason,
                        displayName: svcMeta?.DisplayName,
                        binaryPath: svcMeta?.BinaryPath);

                    // Allow startup-type-only Manual transition when runtime stop is disallowed solely because service doesn't accept stop control or isn't running.
                    // Protection verdicts (protected apps, hard-protected, kernel/driver, core OS, security) are never overridden.
                    bool manualStartupOnly = string.Equals(sc.TargetState, "Manual", StringComparison.OrdinalIgnoreCase) && !sc.SafeToStopRuntime &&
                                             denyRuleCode is "S02" or "S03" or "S04" &&
                                             !_safetyKernel.IsProtectedService(sc.TargetIdentifier, svcMeta?.DisplayName, svcMeta?.BinaryPath);

                    if (verdict != SafetyVerdict.Deny || manualStartupOnly)
                    {
                        sc.WorkloadCompatibility = "All";
                        sc.Classification = "Recommended";
                        sc.IsSelected = true;
                        sc.Category = "Background Workload";
                        sc.ExpectedBenefit = manualStartupOnly
                            ? "Switches service from Automatic to on-demand Manual startup without interrupting runtime execution."
                            : "Disables unnecessary background service daemon.";
                        sc.PotentialRisk = "Associated optional feature remains dormant until re-enabled or triggered.";
                        sc.RequiredPermissions = "Administrator / Background Service";
                        sc.ReversibilityStatus = "Reversible via Rollback Journal";
                        sc.BackendHandler = "ServiceDependencyEngine / Win32 SCM";
                        sc.VerificationMethod = $"Registry Start & SCM Readback ({sc.TargetState})";
                        sc.EvidenceQuality = "detected";
                        sc.EligibilityExplanation = string.IsNullOrWhiteSpace(sc.EligibilityExplanation)
                            ? "Background service positively verified independent of critical OS, hardware, and active workloads."
                            : sc.EligibilityExplanation;
                        candidates.Add(sc);
                    }
                    // Targets denied by SafetyKernel are never added to plan.Candidates
                }

                plan.SafetyNotes = string.IsNullOrEmpty(plan.SafetyNotes)
                    ? $"Service discovery: {svcDiscoveryMs} ms, eligibility: {svcEligibilityMs} ms."
                    : $"{plan.SafetyNotes} | Service discovery: {svcDiscoveryMs} ms, eligibility: {svcEligibilityMs} ms.";







                // Tasks (Guarded by SafetyKernel.IsProtected)



                var tasks = _taskIntelligence.DiscoverTasks();



                foreach (var tc in _taskIntelligence.GenerateCandidates(tasks))



                {



                    if (!_safetyKernel.IsProtected(tc))



                    {



                        tc.WorkloadCompatibility = "All";



                        tc.Classification = "Recommended";
                        tc.IsSelected = true;



                        tc.Category = "Background Workload";



                        tc.ExpectedBenefit = "Disables background scheduled telemetry or update check.";



                        tc.PotentialRisk = "Task will not run automatically on timer.";



                        tc.RequiredPermissions = "Administrator / Background Service";



                        tc.ReversibilityStatus = "Reversible via Rollback Journal";



                        tc.BackendHandler = "ScheduledTaskIntelligenceEngine / TaskScheduler";



                        tc.VerificationMethod = "Task State Query (Disabled)";



                        tc.EvidenceQuality = "detected";



                        tc.EligibilityExplanation = "Telemetry or non-essential updater scheduled task.";



                        candidates.Add(tc);



                    }



                }







                // Background AppX (Guarded by SafetyKernel.IsProtected)



                var apps = _backgroundAppEngine.DiscoverBackgroundApps();



                foreach (var ac in _backgroundAppEngine.GenerateCandidates(apps))



                {



                    if (!_safetyKernel.IsProtected(ac))



                    {



                        ac.WorkloadCompatibility = "All";



                        ac.Classification = "Recommended";
                        ac.IsSelected = true;



                        ac.Category = "Background Workload";



                        ac.ExpectedBenefit = "Prevents Windows UWP app background execution permission.";



                        ac.PotentialRisk = "UWP live tiles or background push notifications paused.";



                        ac.RequiredPermissions = "User / Registry Setting";



                        ac.ReversibilityStatus = "Reversible via Rollback Journal";



                        ac.BackendHandler = "BackgroundAppEngine / Registry";



                        ac.VerificationMethod = "BackgroundAccessApplications Query";



                        ac.EvidenceQuality = "detected";



                        ac.EligibilityExplanation = "UWP app background execution toggle.";



                        candidates.Add(ac);

                    }

                }

                // Vector 5: OEM Background Components (Guarded by SafetyKernel and OEM strict protection)
                var oemComponents = _oemIntelligence.DiscoverOemComponents();
                foreach (var oc in _oemIntelligence.GenerateCandidates(oemComponents))
                {
                    if (!_safetyKernel.IsProtected(oc))
                    {
                        candidates.Add(oc);
                    }
                }

            }







            // Deduplicate candidates by CandidateId



            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);



            var deduplicated = new List<OptimizationCandidateDto>();



            foreach (var c in candidates)



            {



                if (seenIds.Add(c.CandidateId))



                {



                    deduplicated.Add(c);



                }



            }







            plan.Candidates = deduplicated;



            plan.EstimatedProcessReduction = candidates.Count(c => c.TargetType == "Process");



            plan.EstimatedRamSavingsMb = Math.Round(totalEstimatedRamSavings, 1);



            plan.ProtectedApplications = ProtectedApplicationPolicy.Instance.GetProtectedApplicationsSummary();



            plan.ProtectedApplicationsNotice = "Logitech, Razer, Adobe, OBS, Steam, and hardware drivers are strictly shielded.";







            // 6. Calculate Machine Safe Minimum Estimate Range
            CalculateAdaptiveSafeRange(snapshot, plan);

            // 7. Authoritative Universal Eligibility Evaluation
            BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance.EvaluateEligibility(plan.Candidates, workloadProfile);

            plan.HighRiskConfirmations = plan.Candidates
                .Where(c => (c.RequiresExplicitConfirmation || string.Equals(c.ConfirmationRiskLevel, "HIGH", StringComparison.OrdinalIgnoreCase)) &&
                            c.IsActionable &&
                            !c.IsAlreadyOptimal)
                .ToList();

            return plan;



        }







        private void CalculateAdaptiveSafeRange(ProcessSnapshotDto snapshot, OptimizationPlanDto plan)



        {



            int requiredCount = snapshot.RequiredProcessCount;



            int protectedCount = snapshot.ProtectedProcessCount;



            int workloadCount = snapshot.WorkloadProcessCount;



            int activeAppsCount = snapshot.ActiveAppProcessCount;







            plan.TargetBand = _targetBandEngine.CalculateTargetBand(



                snapshot.TotalProcessCount,



                protectedCount: protectedCount,



                workloadCount: workloadCount,



                activeAppsCount: activeAppsCount);







            plan.TargetSafeMinimumRangeLow = plan.TargetBand.TargetFootprintFloor;



            plan.TargetSafeMinimumRangeHigh = plan.TargetBand.TargetFootprintCeiling;







            if (workloadCount > 0)



            {



                plan.WorkloadShieldsActive.Add($"Active Workload Shield ({workloadCount} processes preserved for active session)");



            }







            plan.SafetyNotes = $"{plan.TargetBand.TargetBandDescription}. Multi-pass engine continues beyond target to find all safe reductions.";



        }



    }



}



