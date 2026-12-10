#nullable enable



using System;



using System.Collections.Generic;



using System.Diagnostics;



using System.IO;



using System.Linq;



using System.Runtime.InteropServices;



using System.ServiceProcess;



using System.Threading;



using System.Threading.Tasks;



using BiosOptimizer.Core.V4.Diagnostics;



using BiosOptimizer.Core.V4.Environments;



using BiosOptimizer.Core.V4.Intelligence;



using BiosOptimizer.Core.V4.Metrics;



using BiosOptimizer.Core.V4.Persistent;



using BiosOptimizer.Core.V4.Planning;



using BiosOptimizer.Core.V4.Rollback;



using BiosOptimizer.Core.V4.Safety;



using BiosOptimizer.Core.V4.Tuning;



using BiosOptimizer.Core.V4.Verification;
using BiosOptimizer.Core.V4.Architecture;



using BiosOptimizer.Core.V4.Workloads;



using BiosOptimizer.IPC.Contracts;



using Microsoft.Win32;



using ActiveWorkload = BiosOptimizer.Core.V4.Workload.ActiveWorkload;



using WorkloadDetector = BiosOptimizer.Core.V4.Workload.WorkloadDetector;



using BenchmarkGate = BiosOptimizer.Core.V4.Workload.BenchmarkGate;







namespace BiosOptimizer.Core.V4.Execution



{



    /// <summary>



    /// Coordinates the multi-pass iterative optimization execution loop:



    /// SCAN → CLASSIFY → PLAN → RESTORE POINT → APPLY (TWO-PHASE) → RE-SCAN → VERIFY → MEASURE.



    /// Operates with non-bypassable SafetyKernel gating and strict zero-bugcheck guarantees.



    /// </summary>



    public class MaximumPerformanceExecutor



    {



        private readonly MaximumPerformancePlanner _planner;



        private readonly ProcessIntelligenceEngine _processIntelligence;



        private readonly ProcessIdentitySafety _identitySafety;



        private readonly SafetyKernel _safetyKernel;



        private readonly OptimizationVerificationEngine _verifier;



        private readonly OptimizationBenchmarkEngine _benchmarkEngine;



        private readonly V4RollbackEngine _rollbackEngine;



        private readonly WorkloadDetectionEngine _workloadEngine;



        private readonly SystemPerformanceOptimizer _systemPerformanceOptimizer;



        private readonly ProcessTargetBandEngine _targetBandEngine;



        private readonly WorkloadProcessGuardEngine _workloadGuardEngine;



        private readonly OptimizedBaselineStore _baselineStore;



        private bool _restorePointCreated;







        public bool HasRestorePointCreated



        {



            get => _restorePointCreated;



            set => _restorePointCreated = value;



        }







        public Func<string, RestorePointHandle?>? CustomRestorePointHandler { get; set; }

        internal Func<BiosOptimizer.Core.Interfaces.HardwareSnapshot>? HardwareSnapshotProvider { get; set; }

        internal Func<double>? CpuUtilizationSampler { get; set; }

        internal Func<OptimizationCandidateDto, bool>? TestCandidateApplyHandler { get; set; }
        internal Func<string, BiosOptimizer.Core.Interfaces.ServiceStartupType, (bool Success, int Win32Error)>? ServiceStartupSetterForTests { get; set; }
        internal Func<string, bool>? ServiceStopperForTests { get; set; }
        internal Func<OptimizationCandidateDto, (bool Ok, string Message)>? VerifierOverrideForTests { get; set; }
        internal Func<int, string?, ProcessThrottleOutcome>? ProcessThrottleHookForTests { get; set; }

        internal enum ProcessThrottleStatus
        {
            ModifiedVerified,
            AlreadyOptimalUnchanged,
            SkippedSession0Protected,
            SkippedAccessDenied,
            SkippedElevatedPriority,
            SkippedIdentityOrExited,
            VerificationFailed
        }

        internal sealed class ProcessThrottleOutcome
        {
            public ProcessThrottleStatus Status { get; set; }
            public long WorkingSetTrimmedBytes { get; set; }
            public string Message { get; set; } = string.Empty;
            public string NativeErrorCode { get; set; } = string.Empty;
            public ProcessPriorityClass? OriginalPriority { get; set; }
            public ProcessPriorityClass? VerifiedPriority { get; set; }

            public bool IsSuccess => Status == ProcessThrottleStatus.ModifiedVerified;
        }

        private string _lastServiceErrorCode = string.Empty;
        private string _lastServiceErrorMessage = string.Empty;
        private string _lastServiceTxId = string.Empty;
        private string _lastServicePrevRunningState = string.Empty;
        private string _lastServiceFinalRunningState = string.Empty;

        private BiosOptimizer.Core.Interfaces.HardwareSnapshot CaptureHardwareSnapshot() =>
            HardwareSnapshotProvider != null
                ? HardwareSnapshotProvider()
                : BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot(false);

        private double SampleCpuUtilization() =>
            CpuUtilizationSampler != null
                ? CpuUtilizationSampler()
                : OptimizationBenchmarkEngine.SampleSystemCpuPercent();







        public MaximumPerformanceExecutor(



            MaximumPerformancePlanner? planner = null,



            ProcessIntelligenceEngine? processIntelligence = null,



            ProcessIdentitySafety? identitySafety = null,



            SafetyKernel? safetyKernel = null,



            OptimizationVerificationEngine? verifier = null,



            OptimizationBenchmarkEngine? benchmarkEngine = null,



            V4RollbackEngine? rollbackEngine = null,



            WorkloadDetectionEngine? workloadEngine = null,



            SystemPerformanceOptimizer? systemPerformanceOptimizer = null,



            ProcessTargetBandEngine? targetBandEngine = null,



            WorkloadProcessGuardEngine? workloadGuardEngine = null,



            OptimizedBaselineStore? baselineStore = null)



        {



            _safetyKernel = safetyKernel ?? SafetyKernel.Instance;



            _identitySafety = identitySafety ?? new ProcessIdentitySafety();



            _verifier = verifier ?? new OptimizationVerificationEngine();



            _benchmarkEngine = benchmarkEngine ?? new OptimizationBenchmarkEngine();



            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();



            _workloadEngine = workloadEngine ?? new WorkloadDetectionEngine();



            _systemPerformanceOptimizer = systemPerformanceOptimizer ?? new SystemPerformanceOptimizer(_rollbackEngine);



            _targetBandEngine = targetBandEngine ?? new ProcessTargetBandEngine();



            _processIntelligence = processIntelligence ?? new ProcessIntelligenceEngine(null, _workloadEngine);



            _workloadGuardEngine = workloadGuardEngine ?? new WorkloadProcessGuardEngine(_workloadEngine, _processIntelligence);



            _baselineStore = baselineStore ?? new OptimizedBaselineStore();







            _planner = planner ?? new MaximumPerformancePlanner(



                _processIntelligence,



                null, null, null, null,



                _workloadEngine, null, _targetBandEngine, _safetyKernel);



        }







        public async Task<OptimizationResultDto> ExecuteAdaptiveOptimizationAsync(
            int maxPasses = 4,
            string workloadProfile = "Unified",
            bool isCustomSelection = false,
            List<string>? selectedCandidateIds = null,
            CancellationToken ct = default,
            bool callerIsElevated = true,
            List<string>? approvedHighRiskCandidateIds = null)
        {
            RepairProtectedServiceConfigurations();


            if (!InvariantChecks.AssertAll(out string invCode))



            {



                return new OptimizationResultDto



                {



                    ResultState = "ABORTED",



                    StopReason = $"Safety invariant check failed at preflight: {invCode}. Refusing live actions.",



                    Success = false



                };



            }







            _safetyKernel.StartWatchdog();



            string batchId = $"V4-BATCH-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";



            var watchdog = new LiveWatchdog(BugcheckBlacklist.Instance, () =>



            {



                try { _rollbackEngine.RollbackBatch(batchId, out _, out _, out _); } catch { }



            });



            watchdog.Start();







            var crashDetector = new CrashDetector();
            int recentBugchecks = crashDetector.CheckForRecentBugchecks();
            if (recentBugchecks > 0)
            {
                // Execute deferred recovery to revert any mutations from the session that experienced a crash/bugcheck
                crashDetector.ExecuteDeferredRecovery(_rollbackEngine, out _);
            }



            var lastSessionLog = new LastSessionLog



            {



                SessionId = batchId,



                LastActionTimestampUtc = DateTimeOffset.UtcNow



            };



            var benchmarkGate = new BenchmarkGate();







            try



            {



                var result = new OptimizationResultDto



                {



                    TransactionBatchId = batchId



                };







                // 1. Initial Snapshot & Candidate Accounting



                var initialSnapshot = await _processIntelligence.CaptureSnapshotAsync();



                var lastDump = _processIntelligence.LastDump;



                if (lastDump != null)



                {



                    lastDump.Executor.Invoked = true;



                    lastDump.Executor.CandidatesHandedIn = initialSnapshot.ReducibleProcessCount;



                }







                result.TotalProcesses = initialSnapshot.TotalProcessCount;
                result.ProvenanceDiagnostics = initialSnapshot.ProvenanceDiagnostics;



                result.ProtectedProcesses = initialSnapshot.ProtectedProcessCount;



                result.RequiredProcesses = initialSnapshot.RequiredProcessCount;



                result.WorkloadProcesses = initialSnapshot.WorkloadProcessCount;



                result.ActiveAppProcesses = initialSnapshot.ActiveAppProcessCount;



                result.OptionalProcesses = initialSnapshot.OptionalProcessCount;



                result.BackgroundProcesses = initialSnapshot.BackgroundProcessCount;



                result.ReducibleProcesses = initialSnapshot.ReducibleProcessCount;



                result.UnknownProcesses = initialSnapshot.UnknownProcessCount;



                result.CandidateAccountingSummary = initialSnapshot.CandidateAccountingSummary;







            // Detect Active Workload Status (Gaming, Creative, Emulator)



            var workloadStatus = _workloadEngine.DetectActiveWorkloads(initialSnapshot.Processes.Select(p => p.ProcessName));



            if (workloadStatus.ActiveShieldDescriptions.Count > 0)



            {



                result.ActiveShields.AddRange(workloadStatus.ActiveShieldDescriptions);



            }







            result.ProtectedApplications = ProtectedApplicationPolicy.Instance.GetProtectedApplicationsSummary();



            result.ProtectedApplicationsNotice = "Protected applications were left untouched.";







            var initialProcessTree = initialSnapshot.Processes



                .Where(p => p.ProcessId > 0)



                .GroupBy(p => p.ProcessId)



                .ToDictionary(g => g.Key, g => g.First());







            int protectedAppProcessesSkipped = 0;







            // Build Candidate Audit List from Initial Snapshot



            foreach (var proc in initialSnapshot.Processes)



            {



                var protectedAppMatch = ProtectedApplicationPolicy.Instance.EvaluateProcess(proc, initialProcessTree);



                if (protectedAppMatch.IsProtected)



                {



                    protectedAppProcessesSkipped++;



                }







                result.CandidateAudit.Add(new ProcessAuditEntryDto



                {



                    ProcessId = proc.ProcessId,



                    ProcessName = proc.ProcessName,



                    DisplayName = proc.DisplayName,



                    ExecutablePath = proc.ExecutablePath,



                    Publisher = proc.Publisher,



                    IsDigitallySigned = proc.IsDigitallySigned,



                    ParentProcessId = proc.ParentProcessId,



                    ParentProcessName = proc.ParentProcessName,



                    ServiceAssociation = proc.ServiceAssociation,



                    StartupOrigin = proc.StartupOrigin,



                    ScheduledTaskAssociation = proc.ScheduledTaskAssociation,



                    AppxPackageFamily = proc.AppxPackageFamily,



                    RamWorkingSetMb = proc.RamWorkingSetMb,



                    CpuUsagePercent = proc.CpuUsagePercent,



                    HasVisibleWindow = proc.HasVisibleWindow,



                    IsForeground = proc.IsForeground,



                    WorkloadRelevance = proc.WorkloadAssociation,



                    Classification = proc.Classification,



                    RiskLevel = proc.RiskLevel,



                    ClassificationReason = proc.ClassificationReason,



                    RejectionReason = protectedAppMatch.IsProtected



                        ? $"Skipped — Protected Application ({protectedAppMatch.VendorDisplayName}): Protected applications were left untouched."



                        : proc.Classification switch



                        {



                            ProcessClassification.IMMEDIATE_REDUCIBLE => string.Empty,



                            ProcessClassification.REQUIRED => "Core Windows OS component (cannot be modified or terminated).",



                            ProcessClassification.PROTECTED => "Protected Windows security, hardware driver, audio, or input subsystem.",



                            ProcessClassification.WORKLOAD_REQUIRED => "Active gaming, creative editing, or emulator workload component preserved.",



                            ProcessClassification.ACTIVE_APPLICATION => "Active desktop application or user application component preserved.",



                            ProcessClassification.OPTIONAL => "Optional utility retained by default (can be toggled in advanced settings).",



                            ProcessClassification.BACKGROUND => "Generic session 0 service with no verified safe reduction profile.",



                            _ => "Unrecognized background entity (safe protected retention applied)."



                        },



                    WasReduced = false



                });



            }







            result.ActionsProtectedSkippedCount = protectedAppProcessesSkipped;







            // Compute Machine-Specific Aggressive Target Band



            result.TargetBand = _targetBandEngine.CalculateTargetBand(



                initialSnapshot.TotalProcessCount,



                protectedCount: initialSnapshot.ProtectedProcessCount,



                workloadCount: initialSnapshot.WorkloadProcessCount,



                activeAppsCount: initialSnapshot.ActiveAppProcessCount);



            int targetBandUpper = result.TargetBand?.TargetFootprintCeiling > 0 ? result.TargetBand.TargetFootprintCeiling : 85;







            // Baseline Benchmark Measurement (single authoritative enumeration from initialSnapshot)



            var initialPids = initialSnapshot.Processes.Select(p => p.ProcessId).ToHashSet();



            var initialMetrics = _benchmarkEngine.SampleCurrentMetrics();



            result.InitialProcessCount = initialSnapshot.TotalProcessCount > 0 ? initialSnapshot.TotalProcessCount : initialMetrics.CurrentProcessCount;
            result.TotalProcesses = result.InitialProcessCount;



            result.InitialRamUsageMb = initialMetrics.RamUsedMb;



            result.InitialCpuPercent = initialMetrics.CpuUtilizationPercent;







            // System Restore Checkpoint before any persistent changes



            var rpHandle = CustomRestorePointHandler != null



                ? CustomRestorePointHandler("Error Optimizer V4 Optimization Checkpoint")



                : (RestorePointHook != null



                    ? RestorePointHook("Error Optimizer V4 Optimization Checkpoint")



                    : CreateVerifiedApplicationBackupHandle("Error Optimizer V4 Optimization Checkpoint"));







            if (rpHandle == null || !rpHandle.IsCreated)



            {



                throw new RestorePointCreationException(



                    rpHandle?.ErrorMessage ?? "unknown");



            }



            _restorePointCreated = true;







            int currentProcessCount = initialMetrics.CurrentProcessCount;



            int pass = 1;



            bool continueOptimizing = true;
            string convergenceTerminationReason = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;



            var terminatedPids = new HashSet<int>();
            var terminatedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);



            var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenProcessKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);







            // 2. Coordinated System Performance Tuning is candidate-driven in the convergence loop below,



            // respecting user selection, workload profile, and verified baseline state.



            result.SystemTuning = new SystemTuningMetricsDto();







            // 3. Dynamic Multi-Pass Convergence Loop



            while (continueOptimizing && pass <= maxPasses && !ct.IsCancellationRequested)



            {



                _safetyKernel.RecordHeartbeat();
                var startHw = CaptureHardwareSnapshot();
                double passStartRam = startHw.Memory.UsedPhysicalGb * 1024.0;

                var passSw = Stopwatch.StartNew();
                int passActionStartIdx = result.Actions.Count;
                var startProcSnap = await _processIntelligence.CaptureSnapshotAsync();
                var passRecord = new PassProgressionDto
                {
                    PassNumber = pass,
                    StartProcessCount = currentProcessCount,
                    Timestamp = DateTime.UtcNow,
                    UserProcessesCount = startProcSnap.ActiveAppProcessCount + startProcSnap.WorkloadProcessCount,
                    ClassifiedBackgroundCount = startProcSnap.ReducibleProcessCount + startProcSnap.OptionalProcessCount,
                    ProtectedProcessesCount = startProcSnap.ProtectedProcessCount + startProcSnap.RequiredProcessCount,
                    CpuUsagePercent = SampleCpuUtilization(),
                    RamUsageMb = Math.Round(startHw.Memory.UsedPhysicalGb * 1024.0, 1),
                    CommitUsageMb = Math.Round(startHw.Memory.CommitUsedGb * 1024.0, 1)
                };







                // Generate plan for current pass tailored to active workload profile



                var plan = string.IsNullOrWhiteSpace(workloadProfile) || workloadProfile == "Unified"
                    ? await _planner.GeneratePlanAsync(pass)
                    : await _planner.GeneratePlanAsync(pass, workloadProfile);
                







                // Filter out candidates already processed in previous passes, and if custom selection is enabled, filter by selectedCandidateIds



                var newCandidates = plan.Candidates



                    .Where(c => !seenCandidates.Contains(c.CandidateId))



                    .Where(c => !isCustomSelection || selectedCandidateIds == null || MatchesSelectionScope(c, selectedCandidateIds))



                    .OrderBy(GetCandidateExecutionPhase)



                    .ToList();

                foreach (var c in newCandidates)
                {
                    seenCandidates.Add(c.CandidateId);
                    if (c.TargetType == "Process" && c.ProcessId > 0)
                    {
                        string startSuffix = c.ProcessStartTime != default
                            ? c.ProcessStartTime.ToUniversalTime().ToString("yyyyMMddHHmmss")
                            : "00000000000000";
                        seenProcessKeys.Add($"{c.ProcessId}_{startSuffix}_{c.TargetIdentifier.ToLowerInvariant()}");
                    }
                }







                result.ActionsPlannedCount += newCandidates.Count;







                foreach (var candidate in newCandidates)



                {



                    switch (candidate.TargetType)



                    {



                        case "Process": result.ProcessActionsPlanned++; break;



                        case "Service": result.ServiceActionsPlanned++; break;



                        case "StartupEntry": result.StartupActionsPlanned++; break;



                        case "ScheduledTask": result.TaskActionsPlanned++; break;



                        case "AppXBackground": result.AppXActionsPlanned++; break;
                        case "OemComponent": result.OemActionsPlanned++; break;



                        case "KernelSetting":
                        case "PowerScheme":
                        case "MemoryCache":
                        case "FileSystemSetting":
                        case "InputSetting":
                        case "UserPreference":
                        case "NetworkStackSetting":
                        case "WorkloadSetting":
                        case "AudioSubsystem":
                        case "CpuSetting":
                        case "DisplayCompositor":
                        case "EmulatorSetting":
                        case "GamingSetting":
                        case "GpuSetting":
                        case "KernelTimer":
                        case "NetworkStack":
                        case "ProcessManagement":
                        case "StorageEngine":
                        case "SystemSetting":
                            result.SystemTuningActionsPlanned++; break;



                    }



                }







                if (newCandidates.Count == 0)
                {
                    passRecord.EndProcessCount = currentProcessCount;
                    passRecord.RemainingSafeOpportunitiesCount = 0;
                    passRecord.DurationMs = passSw.ElapsedMilliseconds;
                    passRecord.PassStatus = SharedAggregateStates.NoEligibleOperations;
                    result.PassHistory.Add(passRecord);

                    // Tier Escalation: If system has not reached target band and more passes remain, escalate to next tier
                    if (currentProcessCount > targetBandUpper && pass < maxPasses)
                    {
                        passRecord.ConvergenceReason = $"Tier {pass} returned 0 reducible candidates; escalating to Tier {pass + 1}.";
                        passRecord.PassSummary = $"Pass {pass}: Tier {pass} yielded 0 candidates; escalating to Tier {pass + 1}.";
                        pass++;
                        continue;
                    }

                    if (result.TargetBand != null && _targetBandEngine.IsWithinTargetBand(currentProcessCount, result.TargetBand))
                    {
                        convergenceTerminationReason = OptimizationResultStates.TARGET_REACHED;
                    }
                    else if (pass >= maxPasses)
                    {
                        convergenceTerminationReason = OptimizationResultStates.PASS_LIMIT_REACHED;
                    }
                    else
                    {
                        convergenceTerminationReason = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                    }

                    passRecord.ConvergenceReason = "No further safe opportunities remain in system footprint.";
                    passRecord.PassSummary = $"Pass {pass}: Footprint converged — 0 reducible candidates remaining.";
                    break;
                }







                int actionsVerifiedInPass = 0;







                // Authoritative Universal Eligibility Evaluation immediately before execution
                if (TestCandidateApplyHandler == null)
                {
                    BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance.EvaluateEligibility(newCandidates, workloadProfile, isCustomSelection);
                }
                string execIdentity = TestCandidateApplyHandler != null ? "TEST_HARNESS" : Session0RegistryHelper.CaptureExecutionIdentity();
                string activeSid = TestCandidateApplyHandler != null ? "S-1-5-21-TEST" : (UniversalDeviceEligibilityProbe.Current.ResolveActiveUserSid(out _) ?? string.Empty);

                // Apply Candidates with real execution & verification checkpoints
                foreach (var candidate in newCandidates)
                {
                    if (!candidate.IsActionable)
                    {
                        string mappedStatus = candidate.EligibilityStatus switch
                        {
                            OptimizationEligibilityStatus.ALREADY_OPTIMAL => "ALREADY_OPTIMAL",
                            OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE => "UNSUPPORTED",
                            OptimizationEligibilityStatus.PROTECTED_BY_POLICY => "PROTECTED",
                            OptimizationEligibilityStatus.DEPENDENCY_NOT_MET => "DEPENDENCY_NOT_MET",
                            OptimizationEligibilityStatus.CONFLICT_DETECTED => "CONFLICT_DETECTED",
                            _ => "INELIGIBLE"
                        };
                        var skippedResult = new OptimizationActionDtoResult
                        {
                            CandidateId = candidate.CandidateId,
                            ActionType = candidate.TargetType,
                            TargetIdentifier = candidate.TargetIdentifier,
                            PreviousState = candidate.InitialState ?? string.Empty,
                            NewState = candidate.TargetState ?? string.Empty,
                            Category = candidate.Category,
                            IsPersistent = candidate.IsPersistent,
                            Status = mappedStatus,
                            Reason = candidate.ExclusionExplanation ?? $"Ineligible ({candidate.EligibilityStatus})",
                            VerificationMessage = candidate.ExclusionExplanation ?? $"Ineligible ({candidate.EligibilityStatus})",
                            Verified = candidate.EligibilityStatus == OptimizationEligibilityStatus.ALREADY_OPTIMAL
                        };
                        PopulateActionContractFields(skippedResult, candidate, pass, execIdentity, activeSid);
                        result.Actions.Add(skippedResult);
                        if (candidate.EligibilityStatus == OptimizationEligibilityStatus.ALREADY_OPTIMAL)
                        {
                            result.ActionsAlreadyOptimalCount++;
                        }
                        else if (candidate.TargetType == "Service")
                        {
                            if (candidate.ServiceClassification == ServiceClassificationStates.CONDITIONAL)
                                result.ServicesConditionalCount++;
                            if (mappedStatus is "PROTECTED" or "DEPENDENCY_NOT_MET" ||
                                candidate.ServiceClassification == ServiceClassificationStates.BLOCKED)
                                result.ServicesBlockedCount++;
                        }
                        continue;
                    }

                    if (candidate.IsAlreadyOptimal)
                    {
                        var optimalResult = new OptimizationActionDtoResult
                        {
                            CandidateId = candidate.CandidateId,
                            ActionType = candidate.TargetType,
                            TargetIdentifier = candidate.TargetIdentifier,
                            PreviousState = candidate.InitialState,
                            NewState = candidate.TargetState,
                            Reason = $"{candidate.Reason} (Already optimal)",
                            IsPersistent = candidate.IsPersistent,
                            Category = candidate.Category,
                            Status = OptimizationActionStates.ALREADY_OPTIMAL,
                            VerificationMessage = "Verified already optimal (no modification required)",
                            Verified = true,
                            ActualEffectVerified = false
                        };
                        PopulateActionContractFields(optimalResult, candidate, pass, execIdentity, activeSid);

                        result.ActionsAlreadyOptimalCount++;
                        result.Actions.Add(optimalResult);

                        if (candidate.CandidateId == "TUNE_MMCSS_RESPONSIVENESS") result.SystemTuning.MmcssPriorityBoostEnabled = true;
                        else if (candidate.CandidateId == "TUNE_WIN32_PRIORITY") result.SystemTuning.Win32PrioritySeparationConfigured = true;
                        else if (candidate.CandidateId == "TUNE_NETWORK_THROTTLING") result.SystemTuning.NetworkThrottlingIndexDisabled = true;
                        else if (candidate.CandidateId == "TUNE_GPU_HAGS") result.SystemTuning.HagsConfigured = true;
                        else if (candidate.CandidateId == "TUNE_POWER_PLAN_HIGH_PERFORMANCE") result.SystemTuning.HighPerformancePowerPlanActive = true;

                        continue;
                    }







                    if (!candidate.IsSelected)



                    {



                        var skippedResult = new OptimizationActionDtoResult



                        {



                            CandidateId = candidate.CandidateId,



                            ActionType = candidate.TargetType,



                            TargetIdentifier = candidate.TargetIdentifier,



                            PreviousState = candidate.InitialState,



                            NewState = candidate.TargetState,



                            Reason = "Excluded by user selection",



                            IsPersistent = candidate.IsPersistent,



                            Category = candidate.Category,



                            Status = OptimizationActionStates.SKIPPED_FOR_SAFETY,



                            VerificationMessage = "Deselected in custom plan",



                            Verified = false



                        };



                        result.ActionsSkippedCount++;



                        result.Actions.Add(skippedResult);



                        continue;



                    }







                    var actionResult = new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        ActionType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.TargetState,
                        Reason = candidate.Reason,
                        IsPersistent = candidate.IsPersistent,
                        Category = candidate.Category,
                        Status = OptimizationActionStates.PLANNED
                    };
                    PopulateActionContractFields(actionResult, candidate, pass, execIdentity, activeSid);

                    // Authoritative High-Risk Confirmation Enforcement:
                    // High-risk operations (e.g. Windows Update persistent disable) MUST NEVER execute silently or automatically
                    // unless explicitly present in approvedHighRiskCandidateIds. Declining them NEVER blocks normal-risk optimizations.
                    bool requiresHighRiskConfirmation =
                        candidate.RequiresExplicitConfirmation ||
                        string.Equals(candidate.ConfirmationRiskLevel, "HIGH", StringComparison.OrdinalIgnoreCase);
                    bool highRiskExplicitlyApproved =
                        approvedHighRiskCandidateIds != null &&
                        approvedHighRiskCandidateIds.Contains(candidate.CandidateId, StringComparer.OrdinalIgnoreCase);
                    if (requiresHighRiskConfirmation && !highRiskExplicitlyApproved)
                    {
                        actionResult.Status = OptimizationActionStates.REQUIRES_CONFIRMATION;
                        actionResult.Reason = "Explicit user high-risk confirmation required before modifying Windows Update control settings. Normal-risk Core Optimizations continue unaffected.";
                        actionResult.VerificationMessage = actionResult.Reason;
                        actionResult.Verified = false;
                        result.RequiresConfirmationCount++;
                        result.ActionsSkippedCount++;
                        result.Actions.Add(actionResult);
                        continue;
                    }

                    if (TestCandidateApplyHandler != null &&
                        !string.Equals(candidate.TargetType, "Process", StringComparison.OrdinalIgnoreCase) &&
                        !(string.Equals(candidate.TargetType, "Service", StringComparison.OrdinalIgnoreCase) && ServiceStartupSetterForTests != null))
                    {
                        bool simOk = TestCandidateApplyHandler(candidate);
                        actionResult.Status = simOk ? OptimizationActionStates.VERIFIED : OptimizationActionStates.FAILED;
                        actionResult.Verified = simOk;
                        actionResult.VerificationMessage = simOk ? "Controlled test candidate applied & verified." : "Controlled test candidate rejected.";
                        result.ActionsExecutedCount++;
                        if (simOk)
                        {
                            result.ActionsVerifiedCount++;
                            actionsVerifiedInPass++;
                        }
                        else
                        {
                            result.ActionsFailedCount++;
                        }
                        result.Actions.Add(actionResult);
                        continue;
                    }

                    // Per-operation elevation check (allows Standard Users to run HKCU/user actions without blanket rejection)
                    if (!callerIsElevated && !IsStandardUserCandidate(candidate))
                    {
                        actionResult.Status = "REQUIRES_ADMIN";
                        actionResult.NativeErrorCode = "ERROR_ELEVATION_REQUIRED";
                        actionResult.Reason = $"Administrator elevation required to execute {candidate.TargetType} on '{candidate.TargetIdentifier}'.";
                        actionResult.VerificationMessage = actionResult.Reason;
                        actionResult.Verified = false;
                        result.ActionsFailedCount++;
                        result.Actions.Add(actionResult);
                        continue;
                    }

                    // Ownership & live-state duplicate check prior to acquiring target lock / mutating state
                    if (!string.IsNullOrEmpty(actionResult.CanonicalTarget))
                    {
                        if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(actionResult.CanonicalTarget, candidate.Category))
                        {
                            actionResult.Status = "INELIGIBLE";
                            actionResult.Reason = $"Target is authoritatively owned by '{actionResult.AuthoritativeOwner}'. Cross-engine execution rejected.";
                            actionResult.VerificationMessage = actionResult.Reason;
                            actionResult.Verified = false;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        if (!GlobalSystemSettingRegistry.Instance.ValidateExecution(
                                candidate.Category,
                                actionResult.CanonicalTarget,
                                candidate.TargetState ?? string.Empty,
                                out string policyReject))
                        {
                            actionResult.Status = "INELIGIBLE";
                            actionResult.Reason = policyReject;
                            actionResult.VerificationMessage = policyReject;
                            actionResult.Verified = false;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        if (candidate.TargetType != "Process")
                        {
                            var liveApplied = GlobalAppliedStateManager.Instance.EvaluateTargetState(
                                actionResult.CanonicalTarget,
                                candidate.TargetState ?? string.Empty,
                                out string observedLive);
                            if (liveApplied is GlobalAppliedStatus.ALREADY_APPLIED or GlobalAppliedStatus.ALREADY_OPTIMAL or GlobalAppliedStatus.ACTIVE_PROFILE)
                            {
                                actionResult.Status = OptimizationActionStates.ALREADY_OPTIMAL;
                                actionResult.Verified = true;
                                actionResult.PreviousState = observedLive;
                                actionResult.VerificationMessage = "Already verified optimal in live state; duplicate re-execution suppressed.";
                                result.ActionsAlreadyOptimalCount++;
                                result.Actions.Add(actionResult);
                                continue;
                            }
                        }
                    }

                    var actionSw = Stopwatch.StartNew();
                    TargetExecutionCoordinator.TargetExecutionLease? targetLock = null;
                    try
                    {
                        if (candidate.TargetType != "Process" && !string.IsNullOrEmpty(actionResult.CanonicalTarget))
                        {
                            targetLock = TargetExecutionCoordinator.Instance.TryAcquire(actionResult.CanonicalTarget, TimeSpan.FromSeconds(10));
                            if (targetLock == null)
                            {
                                actionResult.Status = OptimizationActionStates.FAILED;
                                actionResult.NativeErrorCode = "ERROR_LOCK_TIMEOUT";
                                actionResult.Reason = $"Concurrent execution lock timeout for target '{actionResult.CanonicalTarget}'. Retry after active optimization completes.";
                                actionResult.VerificationMessage = actionResult.Reason;
                                result.ActionsFailedCount++;
                                result.Actions.Add(actionResult);
                                continue;
                            }
                        }

                        // Pre-execution SafetyKernel Protected Application / Service check (Monitor = Yes, Optimize = No)



                    var protectedCandidateMatch = ProtectedApplicationPolicy.Instance.EvaluateCandidate(candidate);



                    if (protectedCandidateMatch.IsProtected)



                    {



                        actionResult.Status = OptimizationActionStates.SKIPPED_PROTECTED;



                        actionResult.Reason = $"Skipped — Protected application/service ({protectedCandidateMatch.VendorDisplayName}): {protectedCandidateMatch.Reason}";



                        actionResult.VerificationMessage = "Protected applications were left untouched.";



                        result.ActionsProtectedSkippedCount++;



                        result.ActionsSkippedCount++;



                        result.Actions.Add(actionResult);



                        continue;



                    }







                    bool executionAttempted = false;



                    bool executionSuccess = false;







                    if (candidate.TargetType == "Process")



                    {



                        // 1. PID Reuse & Identity Check



                        if (!_identitySafety.ValidateIdentity(candidate, out string abortReason))



                        {



                            actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;



                            actionResult.Reason = $"Aborted for safety: {abortReason}";



                            result.ActionsBlockedCount++;



                            result.ActionsSkippedCount++;



                            result.Actions.Add(actionResult);



                            continue;



                        }







                        // 2. Non-Bypassable SafetyKernel Evaluation



                        var candidateProc = initialSnapshot.Processes.FirstOrDefault(p => p.ProcessId == candidate.ProcessId) ??



                            new ProcessIdentityDto



                            {



                                ProcessId = candidate.ProcessId,



                                ProcessName = candidate.TargetIdentifier,



                                DisplayName = candidate.DisplayName,



                                ExecutablePath = candidate.ExecutablePath,



                                Publisher = candidate.Publisher



                            };







                        var procProtectedMatch = ProtectedApplicationPolicy.Instance.EvaluateProcess(candidateProc, initialProcessTree);



                        if (procProtectedMatch.IsProtected)



                        {



                            actionResult.Status = OptimizationActionStates.SKIPPED_PROTECTED;



                            actionResult.Reason = $"Skipped — Protected application ({procProtectedMatch.VendorDisplayName}): {procProtectedMatch.Reason}";



                            actionResult.VerificationMessage = "Protected applications were left untouched.";



                            result.ActionsProtectedSkippedCount++;



                            result.ActionsSkippedCount++;



                            result.Actions.Add(actionResult);



                            continue;



                        }







                        _safetyKernel.RecordHeartbeat();
                        var verdict = _safetyKernel.EvaluateProcessKill(



                            candidateProc,



                            workloadStatus.IsGamingDetected,



                            workloadStatus.IsEditingDetected,



                            out string ruleCode,



                            out string safetyReason);







                        if (verdict == SafetyVerdict.Deny)



                        {



                            if (ruleCode == "R28_PROTECTED_APP")



                            {



                                actionResult.Status = OptimizationActionStates.SKIPPED_PROTECTED;



                                actionResult.Reason = $"Skipped — Protected application: {safetyReason}";



                                actionResult.VerificationMessage = "Protected applications were left untouched.";



                                result.ActionsProtectedSkippedCount++;



                            }



                            else



                            {



                                actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;



                                actionResult.Reason = $"Blocked by SafetyKernel [{ruleCode}]: {safetyReason}";



                                result.ActionsBlockedCount++;



                            }



                            result.ActionsSkippedCount++;



                            result.Actions.Add(actionResult);



                            continue;



                        }







                        // Terminate process safely via Two-Phase Stop



                        executionAttempted = true;



                        result.ActionsExecutedCount++;



                        result.ProcessActionsExecuted++;



                        watchdog.RecordAction($"Process:{candidate.TargetIdentifier}");



                        lastSessionLog.Actions.Add(new LastSessionAction



                        {



                            ActionSignature = $"Process:{candidate.TargetIdentifier}",



                            Description = candidate.Reason,



                            TimestampUtc = DateTimeOffset.UtcNow



                        });



                        lastSessionLog.LastActionTimestampUtc = DateTimeOffset.UtcNow;



                        crashDetector.SaveLastSession(lastSessionLog);



                        // Stable candidate identity validation immediately before execution
                        int candPid = candidate.ProcessId;
                        if (candPid <= 4)
                        {
                            actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                            actionResult.Reason = "Aborted: Invalid or system process PID; targeting forbidden.";
                            result.ActionsSkippedCount++;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        // Revalidate exact process identity (PID, start time, executable path, process name) immediately before execution
                        if (!_identitySafety.ValidateIdentity(candidate, out string preExecAbort))
                        {
                            actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                            actionResult.Reason = $"Pre-execution identity check aborted: {preExecAbort}";
                            result.ActionsBlockedCount++;
                            result.ActionsSkippedCount++;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled)
                        {
                            executionSuccess = true;
                            actionResult.Status = OptimizationActionStates.VERIFIED;
                            actionResult.VerificationMessage = $"[Simulation] Verified safe background reduction for '{candidate.DisplayName}' (PID {candPid})";
                            if (candidate.RiskLevel == ProcessRisk.SAFE_TO_TERMINATE)
                            {
                                terminatedPids.Add(candPid);
                                terminatedNames.Add(candidate.TargetIdentifier);
                            }
                            else
                            {
                                result.VerifiedProcessesThrottled++;
                            }
                        }
                        else
                        {
                            bool isRespawned = terminatedNames.Contains(candidate.TargetIdentifier);
                            if (candidate.RiskLevel == ProcessRisk.SAFE_TO_TERMINATE && !isRespawned)
                        {
                            try
                            {
                                using var pKill = Process.GetProcessById(candPid);
                                if (pKill.Id > 4 && pKill.Id != Process.GetCurrentProcess().Id)
                                {
                                    bool closedGracefully = false;
                                    try
                                    {
                                        if (pKill.MainWindowHandle != IntPtr.Zero)
                                        {
                                            pKill.CloseMainWindow();
                                            if (pKill.WaitForExit(750))
                                            {
                                                closedGracefully = true;
                                            }
                                        }
                                    }
                                    catch { }

                                    if (!closedGracefully && !pKill.HasExited)
                                    {
                                        pKill.Kill();
                                        pKill.WaitForExit(1000);
                                    }

                                    pKill.Refresh();
                                    if (pKill.HasExited)
                                    {
                                        executionSuccess = true;
                                        actionResult.Status = OptimizationActionStates.VERIFIED;
                                        actionResult.VerificationMessage = closedGracefully
                                            ? $"Gracefully closed non-essential background desktop process '{candidate.DisplayName}' (PID {candPid})"
                                            : $"Successfully terminated non-essential background daemon '{candidate.DisplayName}' (PID {candPid})";
                                        terminatedPids.Add(candPid);
                                        terminatedNames.Add(candidate.TargetIdentifier);
                                    }
                                    else
                                    {
                                        if (ApplyProcessThrottleOutcome(candidate, candPid, batchId, false, actionResult, result, out executionSuccess))
                                        {
                                            continue;
                                        }
                                    }
                                }
                            }
                            catch
                            {
                                if (ApplyProcessThrottleOutcome(candidate, candPid, batchId, false, actionResult, result, out executionSuccess))
                                {
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            if (isRespawned)
                            {
                                // Only reconfigure a Windows service if this PID is actually hosted by a non-protected service.
                                try
                                {
                                    string? svcCandidate = null;
                                    using (var svcSearcher = new System.Management.ManagementObjectSearcher($"SELECT Name FROM Win32_Service WHERE ProcessId = {candPid}"))
                                    {
                                        foreach (System.Management.ManagementObject svcObj in svcSearcher.Get())
                                        {
                                            svcCandidate = svcObj["Name"]?.ToString();
                                            break;
                                        }
                                    }

                                    if (!string.IsNullOrWhiteSpace(svcCandidate) && !_safetyKernel.IsProtectedService(svcCandidate))
                                    {
                                        BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"service startup type {svcCandidate}");
                                        using var scPsi = Process.Start(new ProcessStartInfo("sc.exe", $"config \"{svcCandidate}\" start= demand")
                                        {
                                            CreateNoWindow = true,
                                            UseShellExecute = false
                                        });
                                        scPsi?.WaitForExit(1000);
                                    }
                                }
                                catch { }
                            }

                            if (ApplyProcessThrottleOutcome(candidate, candPid, batchId, isRespawned, actionResult, result, out executionSuccess))
                            {
                                continue;
                            }
                        }
                        }



                        if (watchdog.IsAborted) break;



                    }



                    else if (candidate.TargetType == "Service")
                    {
                        var svcExecSw = Stopwatch.StartNew();
                        if (!TryQueryServiceParameters(
                            candidate.TargetIdentifier,
                            out uint realServiceType,
                            out uint realControlsAccepted,
                            out uint realStartType,
                            out bool realHasRunningDependents,
                            out string scmError))
                        {
                            svcExecSw.Stop();
                            result.ServiceExecutionMs += svcExecSw.ElapsedMilliseconds;
                            actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                            actionResult.Reason = $"Aborted service optimization for safety: SCM query failed for '{candidate.TargetIdentifier}': {scmError}";
                            result.ActionsBlockedCount++;
                            result.ServicesBlockedCount++;
                            result.ActionsSkippedCount++;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        // Pre-mutation live idempotency check (guards against state changes between planning and execution)
                        bool targetManualSvc = string.Equals(candidate.TargetState, "Manual", StringComparison.OrdinalIgnoreCase);
                        bool liveAlreadyOptimal = targetManualSvc
                            ? (realStartType is 3 or 4)
                            : (realStartType == 4 && (!candidate.SafeToStopRuntime || string.Equals(candidate.CurrentRunningState, "Stopped", StringComparison.OrdinalIgnoreCase)));
                        if (liveAlreadyOptimal && ServiceScmQueryHook == null)
                        {
                            try
                            {
                                using var scLive = new ServiceController(candidate.TargetIdentifier);
                                liveAlreadyOptimal = targetManualSvc
                                    ? (realStartType is 3 or 4)
                                    : (realStartType == 4 && (scLive.Status == ServiceControllerStatus.Stopped || scLive.Status == ServiceControllerStatus.StopPending));
                            }
                            catch { }
                        }

                        if (liveAlreadyOptimal && candidate.TargetState != "Disabled" && realStartType is 3 or 4 ||
                            liveAlreadyOptimal && candidate.TargetState == "Disabled" && realStartType == 4)
                        {
                            svcExecSw.Stop();
                            result.ServiceExecutionMs += svcExecSw.ElapsedMilliseconds;
                            actionResult.Status = OptimizationActionStates.ALREADY_OPTIMAL;
                            actionResult.Verified = true;
                            actionResult.VerificationMessage = "Verified already configured in live SCM state (no duplicate mutation).";
                            result.ActionsAlreadyOptimalCount++;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        ReadServiceIdentity(candidate.TargetIdentifier, out string execSvcDisplay, out string execSvcPath);
                        var sVerdict = _safetyKernel.EvaluateServiceStop(
                            candidate.TargetIdentifier,
                            serviceType: realServiceType,
                            controlsAccepted: realControlsAccepted,
                            startType: realStartType,
                            hasRunningDependents: realHasRunningDependents,
                            isGamingActive: workloadStatus.IsGamingDetected,
                            isEditingActive: workloadStatus.IsEditingDetected,
                            out string sCode,
                            out string sReason,
                            displayName: execSvcDisplay,
                            binaryPath: execSvcPath);

                        bool allowManualStartupOnly = targetManualSvc && !candidate.SafeToStopRuntime &&
                            sCode == "S02" && !realHasRunningDependents;

                        if (sVerdict == SafetyVerdict.Deny && !allowManualStartupOnly)
                        {
                            svcExecSw.Stop();
                            result.ServiceExecutionMs += svcExecSw.ElapsedMilliseconds;
                            if (sCode == "S07_PROTECTED_SERVICE")
                            {
                                actionResult.Status = OptimizationActionStates.SKIPPED_PROTECTED;
                                actionResult.Reason = $"Skipped — Protected service: {sReason}";
                                actionResult.VerificationMessage = "Protected applications were left untouched.";
                                result.ActionsProtectedSkippedCount++;
                            }
                            else
                            {
                                actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                                actionResult.Reason = $"Blocked by SafetyKernel [{sCode}]: {sReason}";
                                result.ActionsBlockedCount++;
                                result.ServicesBlockedCount++;
                            }
                            result.ActionsSkippedCount++;
                            result.Actions.Add(actionResult);
                            continue;
                        }

                        executionAttempted = true;
                        result.ActionsExecutedCount++;
                        result.ServiceActionsExecuted++;
                        watchdog.RecordAction($"Service:{candidate.TargetIdentifier}");
                        lastSessionLog.Actions.Add(new LastSessionAction
                        {
                            ActionSignature = $"Service:{candidate.TargetIdentifier}",
                            Description = candidate.Reason,
                            TimestampUtc = DateTimeOffset.UtcNow
                        });
                        lastSessionLog.LastActionTimestampUtc = DateTimeOffset.UtcNow;
                        crashDetector.SaveLastSession(lastSessionLog);

                        executionSuccess = ModifyServiceTarget(candidate, batchId);
                        svcExecSw.Stop();
                        result.ServiceExecutionMs += svcExecSw.ElapsedMilliseconds;

                        if (!string.IsNullOrEmpty(_lastServiceTxId))
                        {
                            actionResult.BackupTransactionId = _lastServiceTxId;
                            actionResult.RollbackAvailable = executionSuccess;
                        }
                        if (!string.IsNullOrEmpty(_lastServicePrevRunningState))
                            actionResult.PreviousRunningState = _lastServicePrevRunningState;
                        if (!string.IsNullOrEmpty(_lastServiceFinalRunningState))
                            actionResult.FinalRunningState = _lastServiceFinalRunningState;

                        if (watchdog.IsAborted) break;
                    }



                    else if (candidate.TargetType == "ScheduledTask")



                    {



                        executionAttempted = true;



                        result.ActionsExecutedCount++;



                        result.TaskActionsExecuted++;



                        executionSuccess = ModifyScheduledTaskTarget(candidate, batchId);



                    }



                    else if (candidate.TargetType == "StartupEntry")



                    {



                        executionAttempted = true;



                        result.ActionsExecutedCount++;



                        result.StartupActionsExecuted++;



                        executionSuccess = ModifyStartupTarget(candidate, batchId);



                    }



                    else if (candidate.TargetType == "AppXBackground")



                    {



                        executionAttempted = true;



                        result.ActionsExecutedCount++;



                        result.AppXActionsExecuted++;



                        executionSuccess = ModifyAppXTarget(candidate, batchId);



                    }

                    else if (candidate.TargetType == "OemComponent")
                    {
                        executionAttempted = true;
                        result.ActionsExecutedCount++;
                        result.OemActionsExecuted++;
                        executionSuccess = ModifyOemTarget(candidate, batchId);
                    }



                    else if (candidate.TargetType is "KernelSetting" or "PowerScheme" or "MemoryCache" or
                             "FileSystemSetting" or "InputSetting" or "UserPreference" or
                             "NetworkStackSetting" or "WorkloadSetting" or "AudioSubsystem" or
                             "CpuSetting" or "DisplayCompositor" or "EmulatorSetting" or
                             "GamingSetting" or "GpuSetting" or "KernelTimer" or "NetworkStack" or
                             "ProcessManagement" or "StorageEngine" or "SystemSetting")



                    {



                        executionAttempted = true;



                        result.ActionsExecutedCount++;



                        result.SystemTuningActionsExecuted++;



                        watchdog.RecordAction($"SystemTuning:{candidate.CandidateId}");



                        lastSessionLog.Actions.Add(new LastSessionAction



                        {



                            ActionSignature = $"SystemTuning:{candidate.CandidateId}",



                            Description = candidate.Reason,



                            TimestampUtc = DateTimeOffset.UtcNow



                        });



                        lastSessionLog.LastActionTimestampUtc = DateTimeOffset.UtcNow;



                        crashDetector.SaveLastSession(lastSessionLog);



                        executionSuccess = _systemPerformanceOptimizer.ApplySingleCandidate(

                            candidate.CandidateId,

                            batchId,

                            workloadStatus.IsEmulatorDetected,

                            workloadProfile,

                            acquireCoordinatorLock: targetLock == null);



                    }



                    else



                    {



                        executionAttempted = false;



                        executionSuccess = false;



                        actionResult.Status = OptimizationActionStates.FAILED;



                        actionResult.Reason = $"Unsupported optimization target type '{candidate.TargetType}'";



                        actionResult.VerificationMessage = "No execution handler implemented for target type";



                        result.ActionsFailedCount++;



                        result.Actions.Add(actionResult);



                        continue;



                    }







                    // Verify Post-Action State against Real Host State



                    if (executionAttempted && executionSuccess)
                    {
                        var verSw = Stopwatch.StartNew();
                        bool verified;
                        string verMsg;
                        if (VerifierOverrideForTests != null)
                        {
                            var vo = VerifierOverrideForTests(candidate);
                            verified = vo.Ok;
                            verMsg = vo.Message;
                        }
                        else
                        {
                            verified = _verifier.VerifyAction(candidate, out verMsg);
                        }
                        verSw.Stop();
                        if (candidate.TargetType == "Service")
                            result.ServiceVerificationMs += verSw.ElapsedMilliseconds;

                        actionResult.Verified = verified;
                        actionResult.VerificationMessage = verMsg;







                        if (verified)



                        {



                            if (CoreOptimizationAccounting.IsDiagnosticCandidate(candidate))
                            {
                                actionResult.Status = OptimizationActionStates.DIAGNOSTIC_AUDIT;
                                actionResult.ActualEffectVerified = false;
                                result.DiagnosticChecksCount++;
                                result.Actions.Add(actionResult);
                                continue;
                            }



                            actionResult.Status = OptimizationActionStates.VERIFIED;



                            actionResult.ActualEffectVerified = true;



                            result.ActionsVerifiedCount++;



                            actionsVerifiedInPass++;

                            try
                            {
                                string canTarget = GlobalOptimizationRegistry.NormalizeTarget(candidate.TargetType, candidate.TargetIdentifier);
                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    candidate.CandidateId,
                                    "MaximumPerformance",
                                    "MaximumPerformance",
                                    candidate.InitialState ?? string.Empty,
                                    candidate.TargetState ?? string.Empty,
                                    verified: true,
                                    rollbackAvailable: true,
                                    batchId,
                                    candidate.TargetType);
                            }
                            catch { }







                            switch (candidate.TargetType)



                            {



                                case "Process":



                                    result.ProcessActionsVerified++;



                                    actionResult.ProcessImpact = 1;



                                    terminatedPids.Add(candidate.ProcessId);



                                    var auditEntry = result.CandidateAudit.FirstOrDefault(a => a.ProcessId == candidate.ProcessId);



                                    if (auditEntry != null)



                                    {



                                        auditEntry.WasReduced = true;



                                    }



                                    break;



                                case "Service":



                                    result.ServiceActionsVerified++;



                                    break;



                                case "StartupEntry":



                                    result.StartupActionsVerified++;



                                    break;



                                case "ScheduledTask":



                                    result.TaskActionsVerified++;



                                    break;



                                case "AppXBackground":



                                    result.AppXActionsVerified++;



                                    break;

                                case "OemComponent":

                                    result.OemActionsVerified++;

                                    break;



                                case "KernelSetting":
                                case "PowerScheme":
                                case "MemoryCache":
                                case "FileSystemSetting":
                                case "InputSetting":
                                case "UserPreference":
                                case "NetworkStackSetting":
                                case "WorkloadSetting":
                                case "AudioSubsystem":
                                case "CpuSetting":
                                case "DisplayCompositor":
                                case "EmulatorSetting":
                                case "GamingSetting":
                                case "GpuSetting":
                                case "KernelTimer":
                                case "NetworkStack":
                                case "ProcessManagement":
                                case "StorageEngine":
                                case "SystemSetting":
                                    result.SystemTuningActionsVerified++;



                                    if (candidate.CandidateId == "TUNE_MMCSS_RESPONSIVENESS") result.SystemTuning.MmcssPriorityBoostEnabled = true;



                                    else if (candidate.CandidateId == "TUNE_WIN32_PRIORITY") result.SystemTuning.Win32PrioritySeparationConfigured = true;



                                    else if (candidate.CandidateId == "TUNE_NETWORK_THROTTLING") result.SystemTuning.NetworkThrottlingIndexDisabled = true;



                                    else if (candidate.CandidateId == "TUNE_GPU_HAGS") result.SystemTuning.HagsConfigured = true;



                                    else if (candidate.CandidateId == "TUNE_POWER_PLAN_HIGH_PERFORMANCE") result.SystemTuning.HighPerformancePowerPlanActive = true;



                                    break;



                            }







                            if (candidate.IsPersistent)



                            {



                                result.PersistentOptimizationsCount++;



                            }



                        }



                        else



                        {



                            actionResult.Status = OptimizationActionStates.NO_EFFECT;



                            result.ActionsNoEffectCount++;







                            switch (candidate.TargetType)



                            {



                                case "Process": result.ProcessActionsFailed++; break;



                                case "Service": result.ServiceActionsFailed++; break;



                                case "StartupEntry": result.StartupActionsFailed++; break;



                                case "ScheduledTask": result.TaskActionsFailed++; break;



                                case "AppXBackground": result.AppXActionsFailed++; break;
case "OemComponent": result.OemActionsFailed++; break;



                                case "KernelSetting":
                                case "PowerScheme":
                                case "MemoryCache":
                                case "FileSystemSetting":
                                case "InputSetting":
                                case "UserPreference":
                                case "NetworkStackSetting":
                                case "WorkloadSetting":
                                case "AudioSubsystem":
                                case "CpuSetting":
                                case "DisplayCompositor":
                                case "EmulatorSetting":
                                case "GamingSetting":
                                case "GpuSetting":
                                case "KernelTimer":
                                case "NetworkStack":
                                case "ProcessManagement":
                                case "StorageEngine":
                                case "SystemSetting":
                                default:
                                    result.SystemTuningActionsFailed++;
                                    break;



                            }



                        }



                    }



                    else
                    {
                        var (sysErrCode, sysErrMsg) = _systemPerformanceOptimizer.GetLastExecutionError();
                        if (candidate.TargetType != "Service" &&
                            string.Equals(sysErrCode, "NO_ACTIVE_WORKLOAD_TARGET", StringComparison.OrdinalIgnoreCase))
                        {
                            actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                            actionResult.NativeErrorCode = sysErrCode;
                            actionResult.Reason = sysErrMsg;
                            actionResult.VerificationMessage = sysErrMsg;
                            if (result.ActionsExecutedCount > 0) result.ActionsExecutedCount--;
                            result.ActionsSkippedCount++;
                        }
                        else
                        {
                            actionResult.Status = OptimizationActionStates.FAILED;
                            if (candidate.TargetType == "Service" && !string.IsNullOrWhiteSpace(_lastServiceErrorMessage))
                            {
                                actionResult.NativeErrorCode = _lastServiceErrorCode;
                                actionResult.Reason = _lastServiceErrorMessage;
                                actionResult.VerificationMessage = $"Service execution failed: {_lastServiceErrorMessage}";
                            }
                            else
                            {
                                if (!string.IsNullOrWhiteSpace(sysErrCode))
                                    actionResult.NativeErrorCode = sysErrCode;
                                actionResult.VerificationMessage = !string.IsNullOrWhiteSpace(sysErrMsg)
                                    ? $"Execution failed: {sysErrMsg}"
                                    : "Execution command failed or threw an error";
                                if (!string.IsNullOrWhiteSpace(sysErrMsg))
                                    actionResult.Reason = sysErrMsg;
                            }
                            result.ActionsFailedCount++;
                        }







                        switch (candidate.TargetType)



                        {



                            case "Process": result.ProcessActionsFailed++; break;



                            case "Service": result.ServiceActionsFailed++; break;



                            case "StartupEntry": result.StartupActionsFailed++; break;



                            case "ScheduledTask": result.TaskActionsFailed++; break;



                            case "AppXBackground": result.AppXActionsFailed++; break;
case "OemComponent": result.OemActionsFailed++; break;



                            case "KernelSetting":
                            case "PowerScheme":
                            case "MemoryCache":
                            case "FileSystemSetting":
                            case "InputSetting":
                            case "UserPreference":
                            case "NetworkStackSetting":
                            case "WorkloadSetting":
                            case "AudioSubsystem":
                            case "CpuSetting":
                            case "DisplayCompositor":
                            case "EmulatorSetting":
                            case "GamingSetting":
                            case "GpuSetting":
                            case "KernelTimer":
                            case "NetworkStack":
                            case "ProcessManagement":
                            case "StorageEngine":
                            case "SystemSetting":
                            default:
                                result.SystemTuningActionsFailed++;
                                break;



                        }



                    }







                        result.Actions.Add(actionResult);
                    }
                    finally
                    {
                        actionResult.DurationMs = actionSw.ElapsedMilliseconds;
                        targetLock?.Dispose();
                    }

                }







                // Stabilization delay between passes



                await Task.Delay(300, ct);







                // Re-scan and measure actual current state



                var currentMetrics = _benchmarkEngine.SampleCurrentMetrics();



                int newProcessCount = currentMetrics.CurrentProcessCount;







                passRecord.EndProcessCount = newProcessCount;



                passRecord.ActionsAppliedCount = actionsVerifiedInPass;



                var endHwSnap = CaptureHardwareSnapshot();
                double passEndRam = endHwSnap.Memory.UsedPhysicalGb * 1024.0;
                passRecord.RamFreedMb = Math.Max(0.0, Math.Round(passStartRam - passEndRam, 1));

                var endProcSnap = await _processIntelligence.CaptureSnapshotAsync();

                passRecord.UserProcessesCount = endProcSnap.ActiveAppProcessCount + endProcSnap.WorkloadProcessCount;
                passRecord.ClassifiedBackgroundCount = endProcSnap.ReducibleProcessCount + endProcSnap.OptionalProcessCount;
                passRecord.ProtectedProcessesCount = endProcSnap.ProtectedProcessCount + endProcSnap.RequiredProcessCount;
                passRecord.CpuUsagePercent = SampleCpuUtilization();
                passRecord.RamUsageMb = Math.Round(endHwSnap.Memory.UsedPhysicalGb * 1024.0, 1);
                passRecord.CommitUsageMb = Math.Round(endHwSnap.Memory.CommitUsedGb * 1024.0, 1);
                passRecord.ConvergenceReason = actionsVerifiedInPass > 0
                    ? $"Converged with {actionsVerifiedInPass} action(s) verified in pass."
                    : "Footprint stable; system operating at verified optimal baseline.";

                // Adaptive safe-opportunity convergence: progress only if previous pass verified actions AND next tier has eligible processes
                bool canEscalate = false;
                if (actionsVerifiedInPass > 0 && pass < maxPasses && pass < 3)
                {
                    if (pass == 1 && endProcSnap.Processes.Any(p => p.Classification == ProcessClassification.BACKGROUND && !seenProcessKeys.Contains($"{p.ProcessId}_{(p.StartTime != default ? p.StartTime.ToUniversalTime().ToString("yyyyMMddHHmmss") : "00000000000000")}_{p.ProcessName.ToLowerInvariant()}")))
                    {
                        canEscalate = true;
                    }
                    else if (pass == 2 && endProcSnap.Processes.Any(p => p.Classification == ProcessClassification.OPTIONAL && !seenProcessKeys.Contains($"{p.ProcessId}_{(p.StartTime != default ? p.StartTime.ToUniversalTime().ToString("yyyyMMddHHmmss") : "00000000000000")}_{p.ProcessName.ToLowerInvariant()}")))
                    {
                        canEscalate = true;
                    }
                }

                passRecord.RemainingSafeOpportunitiesCount = canEscalate
                    ? endProcSnap.Processes.Count(p => (pass == 1 ? p.Classification == ProcessClassification.BACKGROUND : p.Classification == ProcessClassification.OPTIONAL) && !seenProcessKeys.Contains($"{p.ProcessId}_{(p.StartTime != default ? p.StartTime.ToUniversalTime().ToString("yyyyMMddHHmmss") : "00000000000000")}_{p.ProcessName.ToLowerInvariant()}"))
                    : 0;

                var passActionsSlice = result.Actions.Skip(passActionStartIdx).ToList();
                passRecord.PassActions = passActionsSlice;
                passRecord.ActionsVerifiedCount = actionsVerifiedInPass;
                passRecord.ActionsFailedCount = passActionsSlice.Count(a => a.Status == OptimizationActionStates.FAILED || a.Status == OptimizationActionStates.NO_EFFECT);
                passRecord.ActionsAlreadyOptimalCount = passActionsSlice.Count(a => a.Status == OptimizationActionStates.ALREADY_OPTIMAL);
                passRecord.ActionsSkippedCount = passActionsSlice.Count(a => a.Status is OptimizationActionStates.SKIPPED_FOR_SAFETY or OptimizationActionStates.SKIPPED_PROTECTED or "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED" or "REQUIRES_ADMIN");
                passRecord.DurationMs = passSw.ElapsedMilliseconds;
                passRecord.PassStatus = SharedAggregateStates.ComputeAggregateState(
                    passRecord.ActionsVerifiedCount,
                    passRecord.ActionsAlreadyOptimalCount,
                    passActionsSlice.Count(a => a.Status == OptimizationActionStates.FAILED),
                    passActionsSlice.Count(a => a.RequiresReboot && a.Verified),
                    passActionsSlice.Count(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED" or "REQUIRES_ADMIN"),
                    passActionsSlice.Count(a => a.Status == OptimizationActionStates.NO_EFFECT));

                passRecord.ReachedTargetBand = result.TargetBand != null && _targetBandEngine.IsWithinTargetBand(newProcessCount, result.TargetBand);
                passRecord.PassSummary = $"Pass {pass} [{passRecord.PassStatus}]: {passRecord.StartProcessCount} → {passRecord.EndProcessCount} processes ({actionsVerifiedInPass} verified, {passRecord.ActionsFailedCount} failed, {passRecord.DurationMs} ms)";
                result.PassHistory.Add(passRecord);

                if (watchdog.IsAborted)
                {
                    convergenceTerminationReason = watchdog.AbortReason?.Contains("Timeout", StringComparison.OrdinalIgnoreCase) == true
                        ? OptimizationResultStates.TIMEOUT
                        : OptimizationResultStates.CANCELLED;
                    continueOptimizing = false;
                    break;
                }

                if (ct.IsCancellationRequested)
                {
                    convergenceTerminationReason = OptimizationResultStates.CANCELLED;
                    continueOptimizing = false;
                    break;
                }

                currentProcessCount = newProcessCount;

                if (result.TargetBand != null && _targetBandEngine.IsWithinTargetBand(newProcessCount, result.TargetBand))
                {
                    convergenceTerminationReason = OptimizationResultStates.TARGET_REACHED;
                    continueOptimizing = false;
                    break;
                }

                if (pass >= maxPasses)
                {
                    convergenceTerminationReason = OptimizationResultStates.PASS_LIMIT_REACHED;
                    continueOptimizing = false;
                    break;
                }

                // Check diminishing returns: reduction in this pass plateaued (< 2 processes)
                int passDelta = passRecord.StartProcessCount - passRecord.EndProcessCount;
                if (pass > 1 && (actionsVerifiedInPass == 0 || passDelta < 2))
                {
                    convergenceTerminationReason = OptimizationResultStates.DIMINISHING_RETURNS;
                    continueOptimizing = false;
                    break;
                }

                if (canEscalate)
                {
                    pass++;
                }
                else
                {
                    convergenceTerminationReason = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                    continueOptimizing = false;
                }



            }







            result.TotalPassesRun = result.PassHistory.Count;



            result.SystemTuning.SystemTuningActionsApplied = result.SystemTuningActionsVerified;







            // 4. Final Benchmark Measurement & Single-Source PID Difference Accounting



            var finalMetrics = _benchmarkEngine.SampleCurrentMetrics();



            var finalProcSnap = await _processIntelligence.CaptureSnapshotAsync();



            var procDelta = CoreOptimizationAccounting.ComputeProcessDelta(initialSnapshot, finalProcSnap, terminatedPids);

            result.InitialProcessCount = procDelta.InitialProcessCount > 0 ? procDelta.InitialProcessCount : result.InitialProcessCount;
            result.FinalProcessCount = procDelta.FinalProcessCount > 0 ? procDelta.FinalProcessCount : result.InitialProcessCount;
            result.FinalRamUsageMb = finalMetrics.RamUsedMb;
            result.FinalCpuPercent = finalMetrics.CpuUtilizationPercent;

            // Authoritative PID delta metrics with PID-reuse protection on BOTH targeted and untargeted PIDs
            result.GrossTerminatedCount = procDelta.GrossTargetedTerminations;
            result.VerifiedProcessesTerminated = procDelta.VerifiedTerminations;
            result.RestartedProcessesCount = procDelta.RestartedProcesses;
            result.NewProcessesObserved = procDelta.TotalNewProcesses;
            result.NewlyStartedProcessesCount = procDelta.NewlyStartedProcesses;

            result.ProtectedProcessesCount = initialSnapshot.ProtectedProcessCount + initialSnapshot.RequiredProcessCount;
            result.UnclassifiedProcessesCount = initialSnapshot.UnknownProcessCount;

            // Strict Process Attribution Invariants:
            // 1. Optimizer process reduction MUST EQUAL verified terminated count.
            // 2. Disappearing untargeted processes are strictly recorded as NaturalProcessExitsCount (ambient).
            // 3. New external processes are strictly recorded as ExternalProcessesStartedCount.
            result.NaturalProcessExitsCount = procDelta.NaturalExits;
            result.ExternalProcessesStartedCount = procDelta.TotalNewProcesses;
            result.AmbientProcessDelta = procDelta.AmbientProcessDelta;

            result.ActualProcessReduction = procDelta.OptimizerProcessReduction;
            result.NetProcessReductionCount = procDelta.OptimizerProcessReduction; // NEVER credit natural exits to optimizer!
            result.NetProcessDelta = procDelta.AmbientProcessDelta;

            // Measured CPU change: consistent measurement window + ±1.5% ambient variance noise-floor gating
            var (cpuDelta, cpuStatus) = CoreOptimizationAccounting.ComputeCpuChange(
                result.InitialCpuPercent,
                result.FinalCpuPercent,
                result.VerifiedProcessesTerminated,
                result.VerifiedProcessesThrottled);
            result.MeasuredCpuChangePercent = cpuDelta;
            result.CpuMeasurementStatus = cpuStatus;
            result.RamMeasurementStatus = (result.VerifiedProcessesTerminated > 0 || result.VerifiedProcessesThrottled > 0)
                ? "VERIFIED_RECOVERY"
                : "BASELINE_OPTIMAL";

            // Genuine RAM recovery accounting: sum of working set trimmed from throttled processes
            // plus working set / private memory from verified terminated processes.
            // Do NOT overwrite with ambient host system RAM difference.
            result.RamRecoveredMb = Math.Round(result.WorkingSetTrimmedMb + procDelta.TerminatedRamMb, 1);
            result.ActionsAppliedCount = result.ActionsVerifiedCount;
            result.Success = true;







            // Populate split summary counters (A4)



            result.CandidatesDiscovered = initialSnapshot.TotalProcessCount;



            result.ClassifiedReducible = initialSnapshot.ReducibleProcessCount;



            result.ClassifierRejections = Math.Max(0, initialSnapshot.TotalProcessCount - initialSnapshot.ReducibleProcessCount);



            result.SafetyKernelRejections = result.Actions.Count(a => a.Status == OptimizationActionStates.SKIPPED_FOR_SAFETY);



            result.ExecutionAttempts = result.ActionsExecutedCount;



            result.VerifiedTerminations = result.VerifiedProcessesTerminated;



            result.PersistentActionsVerified = result.SystemTuningActionsVerified + result.ServiceActionsVerified + result.StartupActionsVerified + result.TaskActionsVerified + result.AppXActionsVerified + result.OemActionsVerified;

            // Authoritative, mutually exclusive Hardware & System Tuning Parameter Accounting (zero hardcoded fallbacks)
            var hwAccounting = CoreOptimizationAccounting.ComputeHardwareParameterAccounting(result.Actions);
            result.HardwareParametersEvaluatedCount = hwAccounting.EvaluatedCount;
            result.HardwareParametersModifiedCount = hwAccounting.AppliedCount;
            result.HardwareParametersAlreadyOptimalCount = hwAccounting.AlreadyOptimalCount;
            result.HardwareParametersVerifiedCount = hwAccounting.AppliedCount;
            result.HardwareParametersConvergedCount = hwAccounting.ConvergedCount;
            result.HardwareParametersRemainingCount = hwAccounting.RemainingCount;
            result.DiagnosticChecksCount = Math.Max(result.DiagnosticChecksCount, hwAccounting.DiagnosticChecksCount);







            // Register baseline with workload guard



            if (result.FinalProcessCount > 0)



            {



                _workloadGuardEngine.OptimizedBaselineCount = result.FinalProcessCount;



            }







            if (result.TargetBand != null)



            {



                result.TargetBand.IsWithinTargetBand = _targetBandEngine.IsWithinTargetBand(result.FinalProcessCount, result.TargetBand);



            }







            // 5. Honest Verdict & Stopping Reason Assignment (Strict Error Fidelity & Truthful Semantics)
            // Section 3: Safe-Opportunity Convergence Outcomes
            bool properConvergence = result.ActionsFailedCount == 0 && (result.ActionsVerifiedCount > 0 || result.ActionsAlreadyOptimalCount > 0);

            // Populate Section 3 multi-resource distinct accounting
            result.DiscoveredSafeOpportunitiesCount = result.CandidatesDiscovered;
            result.AppliedSafeOpportunitiesCount = result.ActionsVerifiedCount;
            result.RemainingSafeOpportunitiesCount = Math.Max(0, result.ClassifiedReducible - result.ActionsVerifiedCount);

            // 5. Distinct Final States and Truthful Convergence Semantics
            if (watchdog.IsAborted)
            {
                if (watchdog.AbortReason?.Contains("Timeout", StringComparison.OrdinalIgnoreCase) == true)
                {
                    result.ResultState = OptimizationResultStates.TIMEOUT;
                    result.ConvergenceStatus = OptimizationResultStates.TIMEOUT;
                    result.StopReason = $"Optimization execution timed out: {watchdog.AbortReason}";
                }
                else
                {
                    result.ResultState = OptimizationResultStates.CANCELLED;
                    result.ConvergenceStatus = OptimizationResultStates.CANCELLED;
                    result.StopReason = $"Optimization cancelled or aborted: {watchdog.AbortReason}";
                }
                result.Success = false;
            }
            else if (ct.IsCancellationRequested || result.ResultState == OptimizationResultStates.ABORTED)
            {
                result.ResultState = OptimizationResultStates.CANCELLED;
                result.ConvergenceStatus = OptimizationResultStates.CANCELLED;
                result.StopReason = "Optimization cancelled by user request.";
                result.Success = false;
            }
            else if (result.ActionsFailedCount > 0 || (result.ActionsNoEffectCount > 0 && result.ActionsVerifiedCount == 0))
            {
                if (result.ActionsVerifiedCount > 0)
                {
                    result.ResultState = OptimizationResultStates.PARTIAL_FAILURE;
                    result.ConvergenceStatus = OptimizationResultStates.PARTIALLY_CONVERGED;
                    result.StopReason = $"Partial failure: {result.ActionsVerifiedCount} action(s) verified, {result.ActionsFailedCount} failed, {result.ActionsNoEffectCount} unverified.";
                    result.Success = false;
                }
                else
                {
                    result.ResultState = OptimizationResultStates.EXECUTION_FAILURE;
                    result.ConvergenceStatus = OptimizationResultStates.EXECUTION_FAILURE;
                    result.StopReason = $"Execution failed: {result.ActionsFailedCount} action(s) failed execution and {result.ActionsNoEffectCount} had no verified effect.";
                    result.Success = false;
                }
            }
            else if (result.FinalProcessCount > targetBandUpper && (result.ClassifiedReducible == 0 || result.ActionsPlannedCount == 0) && result.ActionsVerifiedCount == 0)
            {
                result.ResultState = OptimizationResultStates.DISCOVERY_STARVED;
                result.ConvergenceStatus = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                result.StopReason = $"No reducible candidates at {result.FinalProcessCount} processes. All {result.InitialProcessCount} rejected during classification.";
                result.Success = true;
            }
            else if (convergenceTerminationReason == OptimizationResultStates.TARGET_REACHED ||
                     (result.TargetBand != null && _targetBandEngine.IsWithinTargetBand(result.FinalProcessCount, result.TargetBand)))
            {
                result.ResultState = OptimizationResultStates.TARGET_REACHED;
                result.ConvergenceStatus = OptimizationResultStates.TARGET_REACHED;
                result.StopReason = $"Target reached: System process footprint ({result.FinalProcessCount}) converged within target band [{result.TargetBand?.TargetFootprintFloor}..{result.TargetBand?.TargetFootprintCeiling}] across {result.TotalPassesRun} pass(es) with {result.ActionsVerifiedCount} verified actions.";
                result.Success = true;
            }
            else if (convergenceTerminationReason == OptimizationResultStates.DIMINISHING_RETURNS)
            {
                result.ResultState = OptimizationResultStates.DIMINISHING_RETURNS;
                result.ConvergenceStatus = OptimizationResultStates.DIMINISHING_RETURNS;
                result.StopReason = $"Diminishing returns: Process reduction rate plateaued (< 2 processes reduced); stopping multi-pass escalation ({result.ActionsVerifiedCount} actions verified).";
                result.Success = true;
            }
            else if (convergenceTerminationReason == OptimizationResultStates.PASS_LIMIT_REACHED || result.TotalPassesRun >= maxPasses)
            {
                result.ResultState = OptimizationResultStates.PASS_LIMIT_REACHED;
                result.ConvergenceStatus = OptimizationResultStates.PASS_LIMIT_REACHED;
                result.StopReason = $"Pass limit reached: Multi-pass convergence stopped at the maximum limit of {maxPasses} passes ({result.ActionsVerifiedCount} actions verified, {result.ActionsAlreadyOptimalCount} already optimal).";
                result.Success = true;
            }
            else
            {
                result.ResultState = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                result.ConvergenceStatus = OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                result.IsOptimalBaselineConfirmed = true;
                result.StopReason = "No safe candidates remaining: System is operating at verified optimal baseline. All tuning parameters are optimal and running processes are protected or required.";
                result.Success = true;
            }

            result.AggregateState = (watchdog.IsAborted || ct.IsCancellationRequested)
                ? (result.ActionsVerifiedCount > 0 ? SharedAggregateStates.PartiallyCompleted : SharedAggregateStates.Failed)
                : SharedAggregateStates.ComputeAggregateState(
                    result.ActionsVerifiedCount,
                    result.ActionsAlreadyOptimalCount,
                    result.ActionsFailedCount,
                    result.Actions.Count(a => a.RequiresReboot && a.Verified),
                    result.Actions.Count(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED" or "REQUIRES_ADMIN"),
                    result.ActionsNoEffectCount);



            // Executor completion log



            if (lastDump != null)



            {



                lastDump.Executor.TerminationAttempts = result.ActionsExecutedCount;



                lastDump.Executor.VerifiedTerminations = result.VerifiedProcessesTerminated;



                lastDump.Executor.SafetyKernelDenials = result.ActionsSkippedCount;



                ClassificationDump.SaveDump(lastDump);



            }







            // Truthful Scope Item Status & Explanation Synthesis (never report ALREADY_OPTIMAL on failure/ineligible/missing actions)
            result.TotalBackgroundProcessesEvaluated = initialSnapshot.TotalProcessCount;

            // 1. Background Reduction ("background")
            if (result.VerifiedProcessesTerminated > 0 || result.VerifiedProcessesThrottled > 0)
            {
                result.ScopeItemStatuses["background"] = result.ProcessActionsFailed > 0 ? "PARTIALLY_APPLIED" : "APPLIED";
                result.ScopeItemExplanations["background"] = result.VerifiedProcessesTerminated > 0
                    ? $"Verified {result.VerifiedProcessesTerminated} background process(es) terminated ({result.InitialProcessCount} → {result.FinalProcessCount})."
                    : $"Throttled {result.VerifiedProcessesThrottled} idle background process(es) ({result.WorkingSetTrimmedMb:F0} MB RAM recovered).";
            }
            else if (result.ProcessActionsFailed > 0)
            {
                result.ScopeItemStatuses["background"] = "FAILED";
                result.ScopeItemExplanations["background"] = $"{result.ProcessActionsFailed} background process termination or throttling action(s) failed.";
            }
            else if (result.ReducibleProcesses == 0 && result.ProcessActionsPlanned == 0)
            {
                result.ScopeItemStatuses["background"] = "NO_SAFE_ACTIONS";
                result.ScopeItemExplanations["background"] = $"All {result.TotalProcesses} background processes are protected by SafetyKernel R01-R28 or required by active workloads. 0 safe termination candidates available.";
            }
            else if (result.ActionsSkippedCount > 0)
            {
                result.ScopeItemStatuses["background"] = "NO_SAFE_ACTIONS";
                result.ScopeItemExplanations["background"] = $"Background processes operating at safe baseline ({result.FinalProcessCount} processes active; {result.ActionsSkippedCount} skipped by safety policy).";
            }
            else
            {
                result.ScopeItemStatuses["background"] = "ALREADY_OPTIMAL";
                result.ScopeItemExplanations["background"] = $"Background processes are operating at verified optimal baseline ({result.FinalProcessCount} processes active).";
            }

            // 2. Priority Balancing ("priority")
            var priActs = result.Actions.Where(a =>
                a.CandidateId.Contains("PRIORITY", StringComparison.OrdinalIgnoreCase) ||
                a.CandidateId.Contains("MMCSS", StringComparison.OrdinalIgnoreCase) ||
                a.CandidateId.Contains("AUDIO", StringComparison.OrdinalIgnoreCase) ||
                a.CandidateId.Contains("THREAD_DIRECTOR", StringComparison.OrdinalIgnoreCase) ||
                a.CandidateId.Contains("AMD_3D_VCACHE", StringComparison.OrdinalIgnoreCase) ||
                a.ActionType is "WorkloadSetting" or "AudioSubsystem" or "CpuSetting").ToList();
            bool priVerified = priActs.Any(a => a.Status == OptimizationActionStates.VERIFIED);
            bool priFailed = priActs.Any(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN");
            if (priVerified && priFailed)
            {
                result.ScopeItemStatuses["priority"] = "PARTIALLY_APPLIED";
                result.ScopeItemExplanations["priority"] = $"{priActs.Count(a => a.Status == OptimizationActionStates.VERIFIED)} priority setting(s) verified; {priActs.Count(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN")} failed.";
            }
            else if (priVerified)
            {
                result.ScopeItemStatuses["priority"] = "APPLIED";
                result.ScopeItemExplanations["priority"] = "Win32PrioritySeparation quantum and MMCSS system responsiveness configured and verified.";
            }
            else if (priFailed)
            {
                result.ScopeItemStatuses["priority"] = "FAILED";
                result.ScopeItemExplanations["priority"] = priActs.First(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN").Reason;
            }
            else if (priActs.Any(a => a.Status == OptimizationActionStates.ALREADY_OPTIMAL))
            {
                result.ScopeItemStatuses["priority"] = "ALREADY_OPTIMAL";
                result.ScopeItemExplanations["priority"] = "Scheduling priority parameters verified already optimal.";
            }
            else if (priActs.Any(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED"))
            {
                result.ScopeItemStatuses["priority"] = "INELIGIBLE";
                result.ScopeItemExplanations["priority"] = priActs.First(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED").Reason;
            }
            else
            {
                result.ScopeItemStatuses["priority"] = "NO_SAFE_ACTIONS";
                result.ScopeItemExplanations["priority"] = "No eligible priority balancing operations required execution.";
            }

            // 3. Working-set Refresh ("working-set")
            var wsFailed = result.Actions.Any(a =>
                (a.TargetType is "MemoryCache" or "ProcessManagement" || a.CandidateId.Contains("STANDBY", StringComparison.OrdinalIgnoreCase) || a.CandidateId.Contains("MEMORY", StringComparison.OrdinalIgnoreCase)) &&
                a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN");
            if (result.RamRecoveredMb > 0)
            {
                result.ScopeItemStatuses["working-set"] = wsFailed ? "PARTIALLY_APPLIED" : "APPLIED";
                result.ScopeItemExplanations["working-set"] = $"{result.RamRecoveredMb:F0} MB RAM working-set recovered and yielded to available memory pool.";
            }
            else if (wsFailed)
            {
                result.ScopeItemStatuses["working-set"] = "FAILED";
                result.ScopeItemExplanations["working-set"] = "Working-set optimization failed or lacked required permissions.";
            }
            else
            {
                result.ScopeItemStatuses["working-set"] = "ALREADY_OPTIMAL";
                result.ScopeItemExplanations["working-set"] = "Memory operating at verified optimal baseline. Standby cache accelerates disk caching; purging suppressed to avoid cache churn.";
            }

            // 4. System Optimizations ("system")
            var sysActs = result.Actions.Where(a =>
                a.TargetType is "KernelSetting" or "PowerScheme" or "FileSystemSetting" or
                "InputSetting" or "UserPreference" or "NetworkStackSetting" or "DisplayCompositor" or
                "EmulatorSetting" or "GamingSetting" or "GpuSetting" or "KernelTimer" or
                "NetworkStack" or "StorageEngine" or "SystemSetting" ||
                (a.CandidateId.StartsWith("TUNE_") && !a.CandidateId.StartsWith("TUNE_CORE_") && !a.CandidateId.Contains("PRIORITY") && !a.CandidateId.Contains("MMCSS"))).ToList();
            bool sysVerified = sysActs.Any(a => a.Status == OptimizationActionStates.VERIFIED);
            bool sysFailed = sysActs.Any(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN");
            if (sysVerified && !sysFailed)
            {
                result.ScopeItemStatuses["system"] = "APPLIED";
                result.ScopeItemExplanations["system"] = $"Verified {sysActs.Count(a => a.Status == OptimizationActionStates.VERIFIED)} hardware-aware system latency parameter(s) applied.";
            }
            else if (sysVerified && sysFailed)
            {
                result.ScopeItemStatuses["system"] = "PARTIALLY_APPLIED";
                result.ScopeItemExplanations["system"] = $"{sysActs.Count(a => a.Status == OptimizationActionStates.VERIFIED)} parameter(s) applied; {sysActs.Count(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN")} failed.";
            }
            else if (sysFailed)
            {
                result.ScopeItemStatuses["system"] = "FAILED";
                result.ScopeItemExplanations["system"] = sysActs.First(a => a.Status is OptimizationActionStates.FAILED or OptimizationActionStates.NO_EFFECT or "REQUIRES_ADMIN").Reason;
            }
            else if (sysActs.Any(a => a.Status == OptimizationActionStates.ALREADY_OPTIMAL))
            {
                result.ScopeItemStatuses["system"] = "ALREADY_OPTIMAL";
                result.ScopeItemExplanations["system"] = "All eligible host system latency, GPU scheduling, and network tuning parameters are already at optimal values.";
            }
            else if (sysActs.Any(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED"))
            {
                result.ScopeItemStatuses["system"] = "INELIGIBLE";
                result.ScopeItemExplanations["system"] = sysActs.First(a => a.Status is "INELIGIBLE" or "UNSUPPORTED" or "PROTECTED" or "DEPENDENCY_NOT_MET" or "CONFLICT_DETECTED").Reason;
            }
            else
            {
                result.ScopeItemStatuses["system"] = "NO_SAFE_ACTIONS";
                result.ScopeItemExplanations["system"] = "No eligible system latency optimizations required execution.";
            }

            // 5. Core Footprint Convergence ("core")
            if (result.ActionsVerifiedCount > 0 && (result.ActionsFailedCount > 0 || result.ActionsNoEffectCount > 0))
            {
                result.ScopeItemStatuses["core"] = "PARTIALLY_APPLIED";
                result.ScopeItemExplanations["core"] = $"Core Optimization partially completed across {result.TotalPassesRun} pass(es): {result.ActionsVerifiedCount} verified, {result.ActionsFailedCount + result.ActionsNoEffectCount} failed/unverified.";
            }
            else if (result.VerifiedProcessesTerminated > 0 || result.VerifiedProcessesThrottled > 0 || result.ActionsVerifiedCount > 0)
            {
                result.ScopeItemStatuses["core"] = "APPLIED";
                result.ScopeItemExplanations["core"] = $"Core footprint converged across {result.TotalPassesRun} pass(es) with {result.ActionsVerifiedCount} verified action(s) ({result.VerifiedProcessesTerminated} terminated, {result.VerifiedProcessesThrottled} throttled).";
            }
            else if (result.ActionsFailedCount > 0 || result.ActionsNoEffectCount > 0)
            {
                result.ScopeItemStatuses["core"] = "FAILED";
                result.ScopeItemExplanations["core"] = $"Core Optimization failed: {result.ActionsFailedCount} failed action(s), {result.ActionsNoEffectCount} unverified.";
            }
            else if (result.ActionsAlreadyOptimalCount > 0 || result.HardwareParametersAlreadyOptimalCount > 0)
            {
                result.ScopeItemStatuses["core"] = "ALREADY_OPTIMAL";
                result.ScopeItemExplanations["core"] = $"Footprint operating at verified optimal baseline ({result.FinalProcessCount} processes active; {result.ActionsAlreadyOptimalCount} parameter(s) already optimal).";
            }
            else
            {
                result.ScopeItemStatuses["core"] = "NO_SAFE_ACTIONS";
                result.ScopeItemExplanations["core"] = $"No eligible Core Optimization operations ran ({result.ActionsSkippedCount} protected/skipped).";
            }

            // Save persistent baseline state



            try



            {



                await _baselineStore.SaveBaselineAsync(result);



            }



            catch { }







            return result;



            }



            catch (RestorePointCreationException)



            {



                return new OptimizationResultDto



                {



                    ResultState = OptimizationResultStates.ABORTED,



                    StopReason = "Cannot create restore point — System Protection is off. Enable it or grant the required permissions, then retry. Optimization will not run without a restore point.",



                    Success = false,



                    TransactionBatchId = batchId



                };



            }



            finally



            {



                _safetyKernel.StopWatchdog();



                watchdog.Dispose();



            }



        }







        [DllImport("psapi.dll")]
        private static extern int EmptyWorkingSet(IntPtr hwProc);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static int GetForegroundProcessId()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    return (int)pid;
                }
            }
            catch { }
            return 0;
        }

        private bool ApplyProcessThrottleOutcome(
            OptimizationCandidateDto candidate,
            int candPid,
            string batchId,
            bool isRespawned,
            OptimizationActionDtoResult actionResult,
            OptimizationResultDto result,
            out bool executionSuccess)
        {
            executionSuccess = false;
            var throttleOutcome = TryReduceProcessBackgroundFootprint(candPid, candidate.TargetIdentifier, _rollbackEngine, batchId);
            if (throttleOutcome.WorkingSetTrimmedBytes > 0)
            {
                double mb = Math.Round((double)throttleOutcome.WorkingSetTrimmedBytes / (1024.0 * 1024.0), 1);
                result.WorkingSetTrimmedMb += mb;
                result.RamRecoveredMb += mb;
            }

            if (throttleOutcome.Status == ProcessThrottleStatus.AlreadyOptimalUnchanged)
            {
                candidate.TargetState = throttleOutcome.OriginalPriority?.ToString() ?? "Already Throttled";
                actionResult.Status = OptimizationActionStates.ALREADY_OPTIMAL;
                actionResult.Verified = true;
                actionResult.VerificationMessage = throttleOutcome.Message;
                if (result.ProcessActionsExecuted > 0) result.ProcessActionsExecuted--;
                if (result.ActionsExecutedCount > 0) result.ActionsExecutedCount--;
                result.ActionsAlreadyOptimalCount++;
                result.Actions.Add(actionResult);
                return true;
            }

            if (throttleOutcome.Status is ProcessThrottleStatus.SkippedSession0Protected
                or ProcessThrottleStatus.SkippedAccessDenied
                or ProcessThrottleStatus.SkippedElevatedPriority
                or ProcessThrottleStatus.SkippedIdentityOrExited)
            {
                actionResult.Status = OptimizationActionStates.SKIPPED_FOR_SAFETY;
                actionResult.NativeErrorCode = throttleOutcome.NativeErrorCode;
                actionResult.Reason = throttleOutcome.Message;
                actionResult.VerificationMessage = throttleOutcome.Message;
                if (result.ProcessActionsExecuted > 0) result.ProcessActionsExecuted--;
                if (result.ActionsExecutedCount > 0) result.ActionsExecutedCount--;
                result.ActionsBlockedCount++;
                result.ActionsSkippedCount++;
                result.Actions.Add(actionResult);
                return true;
            }

            if (throttleOutcome.Status == ProcessThrottleStatus.VerificationFailed)
            {
                actionResult.Status = OptimizationActionStates.NO_EFFECT;
                actionResult.Verified = false;
                actionResult.NativeErrorCode = throttleOutcome.NativeErrorCode;
                actionResult.Reason = throttleOutcome.Message;
                actionResult.VerificationMessage = throttleOutcome.Message;
                result.ActionsNoEffectCount++;
                result.ProcessActionsFailed++;
                result.Actions.Add(actionResult);
                return true;
            }

            candidate.TargetState = throttleOutcome.VerifiedPriority?.ToString() ?? "Throttled & Working-Set Yielded";
            executionSuccess = throttleOutcome.IsSuccess;
            if (executionSuccess)
            {
                result.VerifiedProcessesThrottled++;
                actionResult.Status = OptimizationActionStates.VERIFIED;
                actionResult.VerificationMessage = isRespawned
                    ? $"Respawned daemon '{candidate.DisplayName}' (PID {candPid}) reconfigured to Manual demand-start and throttled: {throttleOutcome.Message}"
                    : throttleOutcome.Message;
            }
            return false;
        }

        private ProcessThrottleOutcome TryReduceProcessBackgroundFootprint(int pid, string? expectedName, V4RollbackEngine? rollbackEngine = null, string? batchId = null)
        {
            if (ProcessThrottleHookForTests != null)
            {
                return ProcessThrottleHookForTests(pid, expectedName);
            }

            return ReduceProcessBackgroundFootprintDetailed(pid, expectedName, rollbackEngine, batchId, _safetyKernel);
        }

        internal static ProcessThrottleOutcome ReduceProcessBackgroundFootprintDetailed(
            int pid,
            string? expectedName,
            V4RollbackEngine? rollbackEngine = null,
            string? batchId = null,
            SafetyKernel? safetyKernel = null)
        {
            if (pid <= 4 || pid == Environment.ProcessId)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.SkippedSession0Protected,
                    NativeErrorCode = "PROTECTED_PID",
                    Message = $"PID {pid} is a protected system/self process."
                };
            }

            // Never trim or throttle the active interactive foreground window
            int fgPid = GetForegroundProcessId();
            if (fgPid > 0 && fgPid == pid)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                    NativeErrorCode = "FOREGROUND_ACTIVE",
                    Message = $"PID {pid} owns the interactive foreground window."
                };
            }

            try
            {
                var p = Process.GetProcessById(pid);
                using (p)
                {
                    if (p.HasExited)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                            NativeErrorCode = "PROCESS_EXITED",
                            Message = $"Process PID {pid} already exited before throttling."
                        };
                    }

                    // PID reuse protection: validate clean process name and check StartTime
                    string procName = p.ProcessName;
                    string cleanExpected = (expectedName ?? "").Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (!string.IsNullOrEmpty(cleanExpected) &&
                        !procName.Equals(cleanExpected, StringComparison.OrdinalIgnoreCase) &&
                        !cleanExpected.Contains(procName, StringComparison.OrdinalIgnoreCase) &&
                        !procName.Contains(cleanExpected, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                            NativeErrorCode = "PID_IDENTITY_MISMATCH",
                            Message = $"PID {pid} identity '{procName}' no longer matches expected '{cleanExpected}'."
                        };
                    }

                    try
                    {
                        _ = p.StartTime;
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "WIN32_5",
                            Message = $"Skipped '{procName}' (PID {pid}): access denied inspecting process identity."
                        };
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "ACCESS_DENIED",
                            Message = $"Skipped '{procName}' (PID {pid}): unauthorized access inspecting process identity."
                        };
                    }
                    catch
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                            NativeErrorCode = "INACCESSIBLE_OR_EXITED",
                            Message = $"Skipped '{procName}' (PID {pid}): process identity inaccessible or terminated."
                        };
                    }

                    // Explicit driver/security/audio/OS protection + Session-0 isolation enforcement
                    string? exePath = null;
                    try { exePath = p.MainModule?.FileName; } catch { }

                    string lowerName = procName.ToLowerInvariant();
                    if (lowerName is "audiodg" or "aiscontrolservice" or "wudfhost" or "wudfcompanionhost" or "ngciso" or "bioiso" or "lsaiso" or
                        "dwm" or "explorer" or "csrss" or "smss" or "lsass" or "services" or
                        "wininit" or "winlogon" or "fontdrvhost" or
                        "startmenuexperiencehost" or "shellexperiencehost" or "searchhost" or "textinputhost" or
                        "ctfmon" or "sihost" or "runtimebroker" or "applicationframehost" or "searchindexer" or
                        "taskmgr" or "system" or "idle" or "nvcontainer" or "nvdisplay.container" or "amdfendrsr" or
                        "obs64" or "obs32" or "obs" or "discord" or "discordcanary" or "steam" or "steamwebhelper" or
                        "spotify" or "blender" or "devenv" or "code" or "photoshop" or "premiere" or "adobe premiere pro" or
                        "afterfx" or "resolve" or "capcut" or "topaz video ai" or "topaz photo ai" or
                        "antigravity" or "erroroptimizer" or "biosoptimizer" ||
                        BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance
                            .EvaluateProcessIdentity(procName, exePath, null, false).IsProtected ||
                        BiosOptimizer.Core.V4.AdaptiveProcess.AudioAndHardwareProtectionEngine.Instance
                            .EvaluateProcess(pid, procName, exePath, null).IsProtected)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedSession0Protected,
                            NativeErrorCode = "PROTECTED_SYSTEM_OR_WORKLOAD",
                            Message = $"Skipped protected OS/driver/security/audio or active workload process '{procName}' (PID {pid})."
                        };
                    }

                    int sessionId;
                    try
                    {
                        sessionId = p.SessionId;
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "WIN32_5",
                            Message = $"Skipped '{procName}' (PID {pid}): access denied querying session ID."
                        };
                    }
                    catch
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                            NativeErrorCode = "SESSION_UNAVAILABLE",
                            Message = $"Skipped '{procName}' (PID {pid}): session ID unavailable."
                        };
                    }

                    if (sessionId == 0)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedSession0Protected,
                            NativeErrorCode = "SESSION0_PROTECTED",
                            Message = $"Skipped Session 0 process '{procName}' (PID {pid}) safely: Session 0 driver/security/service hosts are protected from user-mode priority throttling."
                        };
                    }

                    if (safetyKernel != null)
                    {
                        var procDto = new ProcessIdentityDto
                        {
                            ProcessId = pid,
                            ProcessName = procName,
                            ExecutablePath = exePath ?? string.Empty
                        };
                        var skVerdict = safetyKernel.EvaluateProcessKill(procDto, false, false, out string skCode, out string skReason);
                        if (skVerdict == SafetyVerdict.Deny)
                        {
                            return new ProcessThrottleOutcome
                            {
                                Status = ProcessThrottleStatus.SkippedSession0Protected,
                                NativeErrorCode = skCode,
                                Message = $"Skipped '{procName}' (PID {pid}) per SafetyKernel [{skCode}]: {skReason}"
                            };
                        }
                    }

                    ProcessPriorityClass originalPriority;
                    try
                    {
                        originalPriority = p.PriorityClass;
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "WIN32_5",
                            Message = $"Skipped '{procName}' (PID {pid}): access denied reading priority class (Win32 error 5)."
                        };
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "ACCESS_DENIED",
                            Message = $"Skipped '{procName}' (PID {pid}): unauthorized access reading priority class."
                        };
                    }

                    if (originalPriority is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.AlreadyOptimalUnchanged,
                            OriginalPriority = originalPriority,
                            VerifiedPriority = originalPriority,
                            Message = $"Process '{procName}' (PID {pid}) is already running at low priority ({originalPriority})."
                        };
                    }

                    if (originalPriority is ProcessPriorityClass.High or ProcessPriorityClass.RealTime or ProcessPriorityClass.AboveNormal)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedElevatedPriority,
                            NativeErrorCode = "ELEVATED_PRIORITY_PROTECTED",
                            OriginalPriority = originalPriority,
                            Message = $"Skipped '{procName}' (PID {pid}): runs at elevated priority ({originalPriority}) and must not be forcibly downgraded."
                        };
                    }

                    // Hardware-Aware Throttling & Power Intelligence
                    bool onBattery = false;
                    try { onBattery = !BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower(); } catch { }

                    ProcessPriorityClass targetPriority = onBattery ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;
                    try
                    {
                        p.PriorityClass = targetPriority;
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "WIN32_5",
                            OriginalPriority = originalPriority,
                            Message = $"Skipped '{procName}' (PID {pid}): access denied updating priority class (Win32 error 5)."
                        };
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "ACCESS_DENIED",
                            OriginalPriority = originalPriority,
                            Message = $"Skipped '{procName}' (PID {pid}): unauthorized access updating priority class."
                        };
                    }

                    ProcessPriorityClass readbackPriority;
                    try
                    {
                        p.Refresh();
                        readbackPriority = p.PriorityClass;
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                    {
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.SkippedAccessDenied,
                            NativeErrorCode = "WIN32_5",
                            OriginalPriority = originalPriority,
                            Message = $"Access denied reading back priority class for '{procName}' (PID {pid})."
                        };
                    }

                    bool priorityVerified = readbackPriority == targetPriority ||
                                            readbackPriority == ProcessPriorityClass.BelowNormal ||
                                            readbackPriority == ProcessPriorityClass.Idle;
                    if (!priorityVerified)
                    {
                        try { p.PriorityClass = originalPriority; } catch { }
                        return new ProcessThrottleOutcome
                        {
                            Status = ProcessThrottleStatus.VerificationFailed,
                            NativeErrorCode = "PRIORITY_READBACK_MISMATCH",
                            OriginalPriority = originalPriority,
                            VerifiedPriority = readbackPriority,
                            Message = $"Priority modification unverified for '{procName}' (PID {pid}): expected {targetPriority}, read back {readbackPriority}."
                        };
                    }

                    // Hardware-Aware CPU Affinity Pinning (with full original mask capture for rollback)
                    IntPtr? originalAffinity = null;
                    IntPtr? appliedAffinity = null;
                    try
                    {
                        var hwSnap = BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot();
                        int totalLogical = Environment.ProcessorCount;
                        long desiredMask = 0;
                        if (hwSnap.Cpu.IsHybridCpu && totalLogical <= 64)
                        {
                            long eCoreMask = hwSnap.Cpu.EfficientCoreAffinityMask;
                            if (eCoreMask == 0 && hwSnap.Cpu.PerformanceCores > 0 && hwSnap.Cpu.EfficientCores > 0)
                            {
                                int pLogical = hwSnap.Cpu.PerformanceCores * 2;
                                if (totalLogical > pLogical)
                                {
                                    ulong fallbackMask = 0;
                                    for (int core = pLogical; core < totalLogical; core++)
                                        fallbackMask |= (1UL << core);
                                    eCoreMask = (long)fallbackMask;
                                }
                            }
                            desiredMask = eCoreMask;
                        }
                        else if (hwSnap.Cpu.IsDualCcdAmd3DVcache && totalLogical >= 16 && totalLogical <= 64)
                        {
                            ulong nonCacheCcdMask = 0;
                            for (int core = totalLogical / 2; core < totalLogical; core++)
                            {
                                nonCacheCcdMask |= (1UL << core);
                            }
                            desiredMask = (long)nonCacheCcdMask;
                        }

                        if (desiredMask != 0)
                        {
                            IntPtr beforeAff = p.ProcessorAffinity;
                            if ((long)beforeAff != desiredMask)
                            {
                                originalAffinity = beforeAff;
                                p.ProcessorAffinity = new IntPtr(desiredMask);
                                p.Refresh();
                                appliedAffinity = p.ProcessorAffinity;
                            }
                        }
                    }
                    catch { }

                    // Hardware-Aware RAM Pressure Tiering (never trim under healthy memory <80% or active workloads)
                    long wsBefore = 0;
                    try { wsBefore = p.WorkingSet64; } catch { }

                    bool shouldTrim = false;
                    try
                    {
                        var memDiag = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                        shouldTrim = !memDiag.IsActiveWorkloadProtected &&
                                     memDiag.PhysicalLoadPercent >= 80.0 &&
                                     wsBefore >= (150L * 1024 * 1024);
                    }
                    catch { }

                    if (shouldTrim)
                    {
                        try { EmptyWorkingSet(p.Handle); } catch { }
                    }

                    long wsAfter = 0;
                    try
                    {
                        p.Refresh();
                        wsAfter = p.WorkingSet64;
                    }
                    catch { }

                    long wsTrimmed = Math.Max(0, wsBefore - wsAfter);

                    if (rollbackEngine != null && !string.IsNullOrEmpty(batchId))
                    {
                        rollbackEngine.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = batchId,
                            TargetType = "ProcessPriority",
                            TargetIdentifier = $"PID:{pid}:{procName}",
                            PreviousState = originalPriority.ToString(),
                            NewState = readbackPriority.ToString(),
                            Reason = $"Background process priority adjusted from {originalPriority} to {readbackPriority} for {procName} (BatteryMode: {onBattery})"
                        });

                        if (originalAffinity.HasValue && appliedAffinity.HasValue)
                        {
                            rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "ProcessAffinity",
                                TargetIdentifier = $"PID:{pid}:{procName}",
                                PreviousState = ((long)originalAffinity.Value).ToString(),
                                NewState = ((long)appliedAffinity.Value).ToString(),
                                Reason = $"Background process affinity adjusted from 0x{(long)originalAffinity.Value:X} to 0x{(long)appliedAffinity.Value:X} for {procName}"
                            });
                        }
                    }

                    return new ProcessThrottleOutcome
                    {
                        Status = ProcessThrottleStatus.ModifiedVerified,
                        WorkingSetTrimmedBytes = wsTrimmed,
                        OriginalPriority = originalPriority,
                        VerifiedPriority = readbackPriority,
                        Message = $"Throttled '{procName}' (PID {pid}) priority from {originalPriority} to {readbackPriority}"
                    };
                }
            }
            catch (ArgumentException)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.SkippedIdentityOrExited,
                    NativeErrorCode = "PROCESS_EXITED",
                    Message = $"Process PID {pid} no longer exists."
                };
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.SkippedAccessDenied,
                    NativeErrorCode = "WIN32_5",
                    Message = $"Access denied throttling PID {pid} (Win32 error 5)."
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.SkippedAccessDenied,
                    NativeErrorCode = "ACCESS_DENIED",
                    Message = $"Unauthorized access throttling PID {pid}."
                };
            }
            catch (Exception ex)
            {
                return new ProcessThrottleOutcome
                {
                    Status = ProcessThrottleStatus.VerificationFailed,
                    NativeErrorCode = ex.HResult.ToString("X8"),
                    Message = $"Process throttling failed for PID {pid}: {ex.Message}"
                };
            }
        }

        private static bool ReduceProcessBackgroundFootprint(int pid, string? expectedName, out long wsTrimmedBytes, V4RollbackEngine? rollbackEngine = null, string? batchId = null)
        {
            var outcome = ReduceProcessBackgroundFootprintDetailed(pid, expectedName, rollbackEngine, batchId);
            wsTrimmedBytes = outcome.WorkingSetTrimmedBytes;
            return outcome.IsSuccess;
        }

        private static bool TerminateProcessTarget(int pid)
        {
            // Non-destructive Core Optimization invariant: Never terminate processes.
            // Safely redirect to background working-set reduction and return without terminating.
            return ReduceProcessBackgroundFootprint(pid, null, out _, null, null);
        }

        /// <summary>
        /// Reverts earlier optimizations of services that are now protected (e.g. UltraViewer disabled by a previous
        /// build) from their original V4 transaction records. Best effort; never starts services without a record.
        /// </summary>
        public IReadOnlyList<string> RepairProtectedServiceConfigurations()
        {
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled)
                return Array.Empty<string>();
            try
            {
                return _rollbackEngine.RestoreProtectedServiceConfigurations(name =>
                {
                    ReadServiceIdentity(name, out string d, out string p);
                    return _safetyKernel.IsProtectedService(name, d, p);
                });
            }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>Test seam replacing the registry read of a service's DisplayName / ImagePath.</summary>
        public static Func<string, (string DisplayName, string ImagePath)>? ServiceIdentityHookForTests { get; set; }

        private static void ReadServiceIdentity(string serviceName, out string displayName, out string imagePath)
        {
            displayName = string.Empty;
            imagePath = string.Empty;
            if (string.IsNullOrWhiteSpace(serviceName)) return;
            try
            {
                if (ServiceIdentityHookForTests != null)
                {
                    var t = ServiceIdentityHookForTests(serviceName);
                    displayName = t.DisplayName ?? string.Empty;
                    imagePath = t.ImagePath ?? string.Empty;
                    return;
                }
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\" + serviceName, false);
                displayName = key?.GetValue("DisplayName") as string ?? string.Empty;
                imagePath = key?.GetValue("ImagePath") as string ?? string.Empty;
            }
            catch { }
        }

        private bool ModifyServiceTarget(OptimizationCandidateDto candidate, string batchId)
        {
            _lastServiceErrorCode = string.Empty;
            _lastServiceErrorMessage = string.Empty;
            _lastServiceTxId = string.Empty;
            _lastServicePrevRunningState = candidate.CurrentRunningState;
            _lastServiceFinalRunningState = candidate.CurrentRunningState;

            if (_safetyKernel.IsProtected(candidate))
            {
                _lastServiceErrorCode = "ERROR_PROTECTED_POLICY";
                _lastServiceErrorMessage = $"Service '{candidate.TargetIdentifier}' is protected by SafetyKernel.";
                return false;
            }

            // Lowest-level chokepoint: re-verify the live service identity (display name + binary path) so a planner
            // mistake, a manually supplied candidate, or another workflow can never configure a protected service.
            ReadServiceIdentity(candidate.TargetIdentifier, out string identDisplay, out string identPath);
            if (_safetyKernel.IsProtectedService(candidate.TargetIdentifier, identDisplay, identPath))
            {
                _lastServiceErrorCode = "ERROR_PROTECTED_POLICY";
                _lastServiceErrorMessage = $"Service '{candidate.TargetIdentifier}' is a protected application/hardware service and cannot be modified.";
                return false;
            }
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled) return true;

            string serviceName = candidate.TargetIdentifier;
            bool targetManual = string.Equals(candidate.TargetState, "Manual", StringComparison.OrdinalIgnoreCase);
            var targetStartupEnum = targetManual ? BiosOptimizer.Core.Interfaces.ServiceStartupType.Manual : BiosOptimizer.Core.Interfaces.ServiceStartupType.Disabled;
            string targetStartLabel = targetManual ? "Manual" : "Disabled";

            V4TransactionRecord? pendingTx = null;
            try
            {
                string previousStartType = candidate.InitialState;
                bool previousDelayed = candidate.DelayedAutoStart;
                bool previousTrigger = candidate.TriggerStart;
                bool wasRunning = string.Equals(candidate.CurrentRunningState, "Running", StringComparison.OrdinalIgnoreCase);
                string prevRunningLabel = string.IsNullOrWhiteSpace(candidate.CurrentRunningState) ? "Unknown" : candidate.CurrentRunningState;

                if (ServiceScmQueryHook == null &&
                    BiosOptimizer.Core.V4.AdaptiveProcess.UnifiedDiscoveryAndIdentityEngine.TryQuerySingleServiceStartupDetails(
                    serviceName,
                    out var liveStartup,
                    out bool liveDelayed,
                    out bool liveTrigger,
                    out var liveRunningState,
                    out _,
                    out _,
                    out _,
                    out _,
                    out var liveRunningDeps))
                {
                    if (liveRunningDeps.Count > 0)
                    {
                        _lastServiceErrorCode = "ERROR_DEPENDENT_SERVICES_RUNNING";
                        _lastServiceErrorMessage = $"Service '{serviceName}' cannot be modified while dependent services run: {string.Join(", ", liveRunningDeps)}";
                        return false;
                    }
                    previousStartType = liveStartup != BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType.Unknown
                        ? liveStartup.ToString()
                        : previousStartType;
                    previousDelayed = liveDelayed;
                    previousTrigger = liveTrigger;
                    wasRunning = liveRunningState is BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState.Running
                        or BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState.StartPending;
                    prevRunningLabel = liveRunningState.ToString();
                }

                _lastServicePrevRunningState = prevRunningLabel;
                _lastServiceFinalRunningState = prevRunningLabel;

                // Record backup transaction BEFORE applying configuration mutation (with Applied=false until mutation succeeds)
                pendingTx = new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Service",
                    TargetIdentifier = serviceName,
                    PreviousState = previousStartType,
                    NewState = targetStartLabel,
                    PreviousRunningState = prevRunningLabel,
                    PreviousDelayedAutoStart = previousDelayed,
                    PreviousTriggerStart = previousTrigger,
                    Applied = false,
                    Reason = candidate.Reason
                };
                _rollbackEngine.RecordTransaction(pendingTx);

                bool configured;
                int win32Err = 0;
                if (ServiceStartupSetterForTests != null)
                {
                    var testRes = ServiceStartupSetterForTests(serviceName, targetStartupEnum);
                    configured = testRes.Success;
                    win32Err = testRes.Win32Error;
                }
                else
                {
                    var svcMgr = new BiosOptimizer.Core.Implementations.Services.WindowsServiceManager();
                    configured = svcMgr.SetStartupTypeDetailed(serviceName, targetStartupEnum, out win32Err);
                }

                if (!configured)
                {
                    // Clean up unapplied transaction so failed mutations never pollute rollback state
                    _rollbackEngine.DiscardUnappliedTransaction(pendingTx);
                    _lastServiceErrorCode = win32Err == 5 ? "ERROR_ACCESS_DENIED"
                                          : win32Err == 1060 ? "ERROR_SERVICE_DOES_NOT_EXIST"
                                          : win32Err != 0 ? $"WIN32_{win32Err}" : "ERROR_SCM_CONFIG_FAILED";
                    _lastServiceErrorMessage = win32Err == 5
                        ? $"Access denied changing startup configuration for service '{serviceName}'."
                        : win32Err == 1060
                            ? $"Service '{serviceName}' does not exist."
                            : $"Failed to change startup type of '{serviceName}' to {targetStartLabel} (Win32={win32Err}).";
                    return false;
                }

                // Mark transaction applied once SCM startup change succeeded
                pendingTx.Applied = true;
                _rollbackEngine.RecordTransaction(pendingTx);
                _lastServiceTxId = pendingTx.TransactionId;

                // Controlled runtime stop ONLY when Disabled and explicitly safe to stop; NEVER kill processes/svchost
                if (wasRunning && !targetManual && candidate.SafeToStopRuntime)
                {
                    if (ServiceStopperForTests != null)
                    {
                        bool stopped = ServiceStopperForTests(serviceName);
                        _lastServiceFinalRunningState = stopped ? "Stopped" : prevRunningLabel;
                    }
                    else
                    {
                        try
                        {
                            using var sc = new ServiceController(serviceName);
                            if (sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending)
                            {
                                BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"stop service {serviceName}");
                                sc.Stop();
                                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(3));
                            }
                            sc.Refresh();
                            _lastServiceFinalRunningState = sc.Status.ToString();
                        }
                        catch
                        {
                            // Startup config is Disabled (verified); runtime stop failure due to timeout leaves restart clean for next boot
                            _lastServiceFinalRunningState = prevRunningLabel;
                        }
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                if (pendingTx != null && !pendingTx.Applied)
                {
                    _rollbackEngine.DiscardUnappliedTransaction(pendingTx);
                }
                _lastServiceErrorCode = "ERROR_SERVICE_EXCEPTION";
                _lastServiceErrorMessage = ex.Message;
                return false;
            }
        }







        private bool ModifyScheduledTaskTarget(OptimizationCandidateDto candidate, string batchId)



        {



            if (_safetyKernel.IsProtected(candidate)) return false;
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled) return true;







            string taskPath = candidate.TargetIdentifier;







            try



            {



                _rollbackEngine.RecordTransaction(new V4TransactionRecord



                {



                    BatchId = batchId,



                    TargetType = "ScheduledTask",



                    TargetIdentifier = taskPath,



                    PreviousState = "Enabled",



                    NewState = "Disabled",



                    Reason = candidate.Reason



                });







                BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"disable task {taskPath}");
                var psi = new ProcessStartInfo("schtasks.exe", $"/Change /TN \"{taskPath}\" /Disable")



                {



                    CreateNoWindow = true,



                    UseShellExecute = false



                };



                using var proc = Process.Start(psi);



                proc?.WaitForExit(3000);



                return proc?.ExitCode == 0;



            }



            catch



            {



                return false;



            }



        }







        private bool ModifyStartupTarget(OptimizationCandidateDto candidate, string batchId)



        {



            if (_safetyKernel.IsProtected(candidate)) return false;
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled) return true;







            string identifier = candidate.TargetIdentifier;



            var parts = identifier.Split('|', 2);



            string location = parts.Length > 1 ? parts[0] : "HKCU:Run";



            string valueName = parts.Length > 1 ? parts[1] : parts[0];







            try



            {



                if (location.StartsWith("HKCU:Run", StringComparison.OrdinalIgnoreCase))

                {

                    const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

                    using var key = Session0RegistryHelper.OpenCurrentUserSubKey(runKeyPath, writable: true, out _, out _);



                    if (key != null)



                    {



                        var val = key.GetValue(valueName);



                        if (val != null)



                        {



                            _rollbackEngine.RecordTransaction(new V4TransactionRecord



                            {



                                BatchId = batchId,



                                TargetType = "StartupEntry",



                                TargetIdentifier = identifier,



                                PreviousState = val.ToString() ?? string.Empty,



                                NewState = "Removed",



                                Reason = candidate.Reason



                            });







                            key.DeleteValue(valueName, throwOnMissingValue: false);



                            return true;



                        }



                    }



                }



                else if (location.StartsWith("HKLM:Run", StringComparison.OrdinalIgnoreCase))



                {



                    string runKeyPath = location.Contains("32-bit", StringComparison.OrdinalIgnoreCase)



                        ? @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"



                        : @"Software\Microsoft\Windows\CurrentVersion\Run";







                    using var key = Registry.LocalMachine.OpenSubKey(runKeyPath, writable: true);



                    if (key != null)



                    {



                        var val = key.GetValue(valueName);



                        if (val != null)



                        {



                            _rollbackEngine.RecordTransaction(new V4TransactionRecord



                            {



                                BatchId = batchId,



                                TargetType = "StartupEntry",



                                TargetIdentifier = identifier,



                                PreviousState = val.ToString() ?? string.Empty,



                                NewState = "Removed",



                                Reason = candidate.Reason



                            });







                            key.DeleteValue(valueName, throwOnMissingValue: false);



                            return true;



                        }



                    }



                }



                else if (location.StartsWith("Folder:", StringComparison.OrdinalIgnoreCase))



                {



                    string folder = location.Contains("User", StringComparison.OrdinalIgnoreCase)



                        ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)



                        : Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);







                    string filePath = Path.Combine(folder, valueName);



                    if (File.Exists(filePath))



                    {



                        string disabledPath = filePath + ".disabled";



                        if (File.Exists(disabledPath)) File.Delete(disabledPath);



                        File.Move(filePath, disabledPath);







                        _rollbackEngine.RecordTransaction(new V4TransactionRecord



                        {



                            BatchId = batchId,



                            TargetType = "StartupEntry",



                            TargetIdentifier = identifier,



                            PreviousState = "Enabled",



                            NewState = "Disabled",



                            Reason = candidate.Reason



                        });



                        return true;



                    }



                }



                return false;



            }



            catch



            {



                return false;



            }



        }







        private bool ModifyOemTarget(OptimizationCandidateDto candidate, string batchId)
        {
            if (_safetyKernel.IsProtected(candidate)) return false;
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled) return true;

            if (candidate.TargetIdentifier.StartsWith(@"\") || candidate.TargetIdentifier.Contains(@"\"))
            {
                return ModifyScheduledTaskTarget(candidate, batchId);
            }
            else if (candidate.TargetIdentifier.Contains("|"))
            {
                return ModifyStartupTarget(candidate, batchId);
            }
            else
            {
                return ModifyServiceTarget(candidate, batchId);
            }
        }

        private bool ModifyAppXTarget(OptimizationCandidateDto candidate, string batchId)



        {



            if (_safetyKernel.IsProtected(candidate)) return false;
            if (BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.TestExecutionSimulationEnabled) return true;







            string packageFamily = candidate.TargetIdentifier;







            try



            {



                string regPath = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{packageFamily}\BackgroundAccessApplications";

                using var key = Session0RegistryHelper.CreateCurrentUserSubKey(regPath, out _, out _);



                if (key != null)



                {



                    _rollbackEngine.RecordTransaction(new V4TransactionRecord



                    {



                        BatchId = batchId,



                        TargetType = "AppXBackground",



                        TargetIdentifier = packageFamily,



                        PreviousState = key.GetValue("Disabled")?.ToString() ?? "0",



                        NewState = "1",



                        Reason = candidate.Reason



                    });







                    key.SetValue("Disabled", 1, RegistryValueKind.DWord);



                    return true;



                }



                return false;



            }



            catch



            {



                return false;



            }



        }







        #region Service SCM Query Helpers







        public delegate bool ServiceScmQueryDelegate(



            string serviceName,



            out uint serviceType,



            out uint controlsAccepted,



            out uint startType,



            out bool hasRunningDependents,



            out string errorMessage);







        public ServiceScmQueryDelegate? ServiceScmQueryHook { get; set; }







        private bool TryQueryServiceParameters(



            string serviceName,



            out uint serviceType,



            out uint controlsAccepted,



            out uint startType,



            out bool hasRunningDependents,



            out string errorMessage)



        {



            if (ServiceScmQueryHook != null)



            {



                return ServiceScmQueryHook(serviceName, out serviceType, out controlsAccepted, out startType, out hasRunningDependents, out errorMessage);



            }







            return QueryServiceScmParameters(serviceName, out serviceType, out controlsAccepted, out startType, out hasRunningDependents, out errorMessage);



        }







        public static bool QueryServiceScmParameters(



            string serviceName,



            out uint serviceType,



            out uint controlsAccepted,



            out uint startType,



            out bool hasRunningDependents,



            out string errorMessage)



        {



            serviceType = 0;



            controlsAccepted = 0;



            startType = 0;



            hasRunningDependents = false;



            errorMessage = string.Empty;







            if (string.IsNullOrWhiteSpace(serviceName))



            {



                errorMessage = "Service name is null or empty";



                return false;



            }







            if (!OperatingSystem.IsWindows())



            {



                errorMessage = "SCM query is only supported on Windows";



                return false;



            }







            try



            {



                // 1. Obtain ServiceController and verify service presence



                using (var sc = new ServiceController(serviceName))



                {



                    _ = sc.Status;



                }







                // 2. Open SCM and Service for detailed Win32 Query



                IntPtr hScm = OpenSCManager(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);



                if (hScm == IntPtr.Zero)



                {



                    int err = Marshal.GetLastWin32Error();



                    errorMessage = $"OpenSCManager failed with error {err}";



                    return false;



                }







                try



                {



                    IntPtr hService = OpenService(hScm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | SERVICE_ENUMERATE_DEPENDENTS);



                    if (hService == IntPtr.Zero)



                    {



                        int err = Marshal.GetLastWin32Error();



                        errorMessage = $"OpenService for '{serviceName}' failed with error {err}";



                        return false;



                    }







                    try



                    {



                        // A. QueryServiceConfig for dwServiceType and dwStartType



                        if (!QueryServiceConfig(hService, IntPtr.Zero, 0, out uint configBytesNeeded))



                        {



                            int err = Marshal.GetLastWin32Error();



                            if (err != ERROR_INSUFFICIENT_BUFFER)



                            {



                                errorMessage = $"QueryServiceConfig buffer sizing failed with error {err}";



                                return false;



                            }



                        }







                        IntPtr pConfig = Marshal.AllocHGlobal((int)configBytesNeeded);



                        try



                        {



                            if (!QueryServiceConfig(hService, pConfig, configBytesNeeded, out _))



                            {



                                int err = Marshal.GetLastWin32Error();



                                errorMessage = $"QueryServiceConfig failed with error {err}";



                                return false;



                            }







                            var config = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(pConfig);



                            serviceType = config.dwServiceType;



                            startType = config.dwStartType;



                        }



                        finally



                        {



                            Marshal.FreeHGlobal(pConfig);



                        }







                        // B. QueryServiceStatusEx for dwControlsAccepted



                        int statusSize = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();



                        IntPtr pStatus = Marshal.AllocHGlobal(statusSize);



                        try



                        {



                            if (!QueryServiceStatusEx(hService, SC_STATUS_PROCESS_INFO, pStatus, (uint)statusSize, out _))



                            {



                                int err = Marshal.GetLastWin32Error();



                                errorMessage = $"QueryServiceStatusEx failed with error {err}";



                                return false;



                            }







                            var status = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(pStatus);



                            controlsAccepted = status.dwControlsAccepted;



                        }



                        finally



                        {



                            Marshal.FreeHGlobal(pStatus);



                        }







                        // C. EnumDependentServices(SERVICE_ACTIVE) for hasRunningDependents



                        uint depBytesNeeded = 0;



                        uint depReturned = 0;



                        if (!EnumDependentServices(hService, SERVICE_ACTIVE, IntPtr.Zero, 0, out depBytesNeeded, out depReturned))



                        {



                            int err = Marshal.GetLastWin32Error();



                            if (err == ERROR_MORE_DATA || err == ERROR_INSUFFICIENT_BUFFER)



                            {



                                hasRunningDependents = true;



                            }



                        }







                        if (depReturned > 0 || depBytesNeeded > 0)



                        {



                            hasRunningDependents = true;



                        }







                        return true;



                    }



                    finally



                    {



                        CloseServiceHandle(hService);



                    }



                }



                finally



                {



                    CloseServiceHandle(hScm);



                }



            }



            catch (Exception ex)



            {



                errorMessage = ex.Message;



                return false;



            }



        }







        #region Win32 SCM P/Invoke & Structures







        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]



        private struct QUERY_SERVICE_CONFIG



        {



            public uint dwServiceType;



            public uint dwStartType;



            public uint dwErrorControl;



            public IntPtr lpBinaryPathName;



            public IntPtr lpLoadOrderGroup;



            public uint dwTagId;



            public IntPtr lpDependencies;



            public IntPtr lpServiceStartName;



            public IntPtr lpDisplayName;



        }







        [StructLayout(LayoutKind.Sequential)]



        private struct SERVICE_STATUS_PROCESS



        {



            public uint dwServiceType;



            public uint dwCurrentState;



            public uint dwControlsAccepted;



            public uint dwWin32ExitCode;



            public uint dwServiceSpecificExitCode;



            public uint dwCheckPoint;



            public uint dwWaitHint;



            public uint dwProcessId;



            public uint dwServiceFlags;



        }







        private const uint SC_MANAGER_CONNECT = 0x0001;



        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;







        private const uint SERVICE_QUERY_CONFIG = 0x0001;



        private const uint SERVICE_QUERY_STATUS = 0x0004;



        private const uint SERVICE_ENUMERATE_DEPENDENTS = 0x0008;







        private const int SC_STATUS_PROCESS_INFO = 0;



        private const uint SERVICE_ACTIVE = 0x00000001;



        private const int ERROR_INSUFFICIENT_BUFFER = 122;



        private const int ERROR_MORE_DATA = 234;







        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]



        private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);







        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]



        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);







        [DllImport("advapi32.dll", SetLastError = true)]



        private static extern bool CloseServiceHandle(IntPtr hSCObject);







        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]



        private static extern bool QueryServiceConfig(



            IntPtr hService,



            IntPtr lpServiceConfig,



            uint cbBufSize,



            out uint pcbBytesNeeded);







        [DllImport("advapi32.dll", SetLastError = true)]



        private static extern bool QueryServiceStatusEx(



            IntPtr hService,



            int InfoLevel,



            IntPtr lpBuffer,



            uint cbBufSize,



            out uint pcbBytesNeeded);







        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]



        private static extern bool EnumDependentServices(



            IntPtr hService,



            uint dwServiceState,



            IntPtr lpServices,



            uint cbBufSize,



            out uint pcbBytesNeeded,



            out uint lpServicesReturned);







        #endregion







        #region Registry Start Write & Driver Guard Helpers







        private RestorePointHandle CreateVerifiedApplicationBackupHandle(string description)
        {
            if (_safetyKernel.IsSimulatedMode)
            {
                return new RestorePointHandle
                {
                    Label = description,
                    IsCreated = true,
                    SequenceNumber = DateTime.UtcNow.Ticks
                };
            }

            try
            {
                var snapshot = BiosOptimizer.Core.Implementations.BackupManager.Instance.CreateApplicationSnapshot(
                    description,
                    "Verified pre-optimization baseline created before V4 Maximum Performance execution");

                if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(snapshot, out string err))
                {
                    return new RestorePointHandle
                    {
                        Label = description,
                        IsCreated = false,
                        ErrorMessage = err
                    };
                }

                return new RestorePointHandle
                {
                    Label = description,
                    IsCreated = true,
                    SequenceNumber = DateTime.UtcNow.Ticks
                };
            }
            catch (Exception ex)
            {
                return new RestorePointHandle
                {
                    Label = description,
                    IsCreated = false,
                    ErrorMessage = $"Application backup checkpoint failed: {ex.Message}"
                };
            }
        }

        public static Func<string, RestorePointHandle?>? RestorePointHook { get; set; }



        public static Func<string, bool>? KernelDriverServiceHook { get; set; }







        public static bool IsKernelDriverService(string serviceName)



        {



            if (KernelDriverServiceHook != null)



            {



                return KernelDriverServiceHook(serviceName);



            }







            if (string.IsNullOrWhiteSpace(serviceName)) return false;







            try



            {



                using var sc = new ServiceController(serviceName);



                uint type = 0;



                if (QueryServiceScmParameters(serviceName, out uint scmType, out _, out _, out _, out _))



                {



                    type = scmType;



                }



                else



                {



                    type = (uint)sc.ServiceType;



                }







                // SERVICE_KERNEL_DRIVER = 0x00000001



                // SERVICE_FILE_SYSTEM_DRIVER = 0x00000002



                // SERVICE_RECOGNIZER_DRIVER = 0x00000004 or 0x00000008



                return (type & 0x00000001) != 0



                    || (type & 0x00000002) != 0



                    || (type & 0x00000004) != 0



                    || (type & 0x00000008) != 0;



            }



            catch



            {



                return false;



            }



        }







        public static bool TrySetServiceStartRegistry(



            string serviceName,



            int requestedStart,



            bool restorePointCreated,



            out string failureReason)



        {



            failureReason = string.Empty;







            if (string.IsNullOrWhiteSpace(serviceName))



            {



                failureReason = "Service name is empty";



                return false;



            }







            // 1. Kernel driver guard



            if (IsKernelDriverService(serviceName))



            {



                failureReason = $"Skipping Start write for driver service {serviceName}";



                return false;



            }







            // 2. Invariant Check I5



            string regPath = $@"SYSTEM\CurrentControlSet\Services\{serviceName}\Start";



            bool isDriver = IsKernelDriverService(serviceName);



            if (!InvariantChecks.CheckI5(regPath, !isDriver) && !InvariantChecks.CheckI5(regPath, isDriver))



            {



                failureReason = $"Invariant I5 check failed for {serviceName}: unauthorized Start modification";



                return false;



            }







            // 3. Invariant Check I6 (No Driver/Device write without restore point)



            if (!InvariantChecks.CheckI6(regPath, restorePointCreated))



            {



                failureReason = $"Invariant I6 check failed: Refusing write to {regPath} without restore point";



                return false;



            }







            try



            {



                using var sKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true);



                if (sKey != null)



                {



                    sKey.SetValue("Start", requestedStart, RegistryValueKind.DWord);



                    return true;



                }







                failureReason = $"Failed to open registry key HKLM\\SYSTEM\\CurrentControlSet\\Services\\{serviceName}";



                return false;



            }



            catch (Exception ex)



            {



                failureReason = ex.Message;



                return false;



            }



        }







        #endregion







        #endregion



    

        private static int GetCandidateExecutionPhase(OptimizationCandidateDto c)

        {

            if (c.TargetType == "PowerScheme" || c.CandidateId.StartsWith("TUNE_POWER_")) return 1;

            if (c.CandidateId == "TUNE_MMCSS_RESPONSIVENESS" ||

                c.CandidateId == "TUNE_WIN32_PRIORITY" ||

                c.CandidateId == "TUNE_REG_DISABLE_PAGING_EXEC" ||

                c.CandidateId == "TUNE_REG_LARGE_SYSTEM_CACHE" ||

                c.CandidateId == "TUNE_MEMORY_COMPRESSION_TUNING" ||

                c.CandidateId == "TUNE_SHELL_MENU_SHOW_DELAY" ||

                c.CandidateId == "TUNE_VISUAL_EFFECTS_PERFORMANCE") return 2;

            if (c.CandidateId.StartsWith("TUNE_GPU_")) return 3;

            if (c.CandidateId.StartsWith("TUNE_NET_") || c.CandidateId == "TUNE_NETWORK_THROTTLING") return 4;

            if (c.CandidateId.StartsWith("TUNE_STORAGE_")) return 5;

            if (c.CandidateId.StartsWith("TUNE_INPUT_")) return 6;

            if (c.CandidateId.StartsWith("TUNE_WORKLOAD_")) return 7;

            if (c.TargetType == "Service") return 8;

            if (c.TargetType == "ScheduledTask") return 9;

            if (c.TargetType == "StartupEntry") return 10;

            if (c.TargetType == "AppXBackground") return 11;

            if (c.TargetType == "Process") return 12;

            if (c.CandidateId == "TUNE_STANDBY_CACHE_PURGE" || c.TargetType == "MemoryCache") return 13;

            return 14;
        }

        private static bool MatchesSelectionScope(OptimizationCandidateDto candidate, List<string> selectedIds)
        {
            if (selectedIds == null || selectedIds.Count == 0) return true;
            if (selectedIds.Contains(candidate.CandidateId, StringComparer.OrdinalIgnoreCase)) return true;

            bool wantsCore = selectedIds.Contains("core", StringComparer.OrdinalIgnoreCase);
            bool wantsBg = selectedIds.Contains("background", StringComparer.OrdinalIgnoreCase) || wantsCore;
            bool wantsPri = selectedIds.Contains("priority", StringComparer.OrdinalIgnoreCase);
            bool wantsWs = selectedIds.Contains("working-set", StringComparer.OrdinalIgnoreCase);
            bool wantsSys = selectedIds.Contains("system", StringComparer.OrdinalIgnoreCase);

            if (!(wantsBg || wantsPri || wantsWs || wantsSys || wantsCore)) return false;

            if (wantsCore && candidate.CandidateId.StartsWith("TUNE_CORE_", StringComparison.OrdinalIgnoreCase))
                return true;

            if (wantsBg && candidate.TargetType is "Process" or "Service" or "StartupEntry" or "ScheduledTask" or "AppXBackground" or "ProcessManagement")
                return true;

            if (wantsPri && (candidate.TargetType is "WorkloadSetting" or "AudioSubsystem" or "CpuSetting" ||
                candidate.CandidateId.Contains("PRIORITY", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("MMCSS", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("AUDIO", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("SHIELD", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("THREAD_DIRECTOR", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("AMD_3D_VCACHE", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("CPU_HETERO", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("AMD_X3D", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (wantsWs && (candidate.TargetType is "MemoryCache" or "ProcessManagement" ||
                candidate.CandidateId.Contains("STANDBY", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("MEMORY", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("CACHE", StringComparison.OrdinalIgnoreCase) ||
                candidate.CandidateId.Contains("DUPLICATE", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (wantsSys && candidate.TargetType is "KernelSetting" or "PowerScheme" or "FileSystemSetting" or
                "InputSetting" or "UserPreference" or "NetworkStackSetting" or "CpuSetting" or
                "DisplayCompositor" or "EmulatorSetting" or "GamingSetting" or "GpuSetting" or
                "KernelTimer" or "NetworkStack" or "StorageEngine" or "SystemSetting")
                return true;

            if (wantsCore)
                return true;

            return false;
        }

        private static bool IsStandardUserCandidate(OptimizationCandidateDto candidate)
        {
            if (candidate.TargetType is "UserPreference" or "AppXBackground")
                return true;
            if (!string.IsNullOrWhiteSpace(candidate.TargetIdentifier) &&
                candidate.TargetIdentifier.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase) &&
                !candidate.CandidateId.Equals("TUNE_GAMING_GAME_DVR_FULL", StringComparison.OrdinalIgnoreCase))
                return true;
            if (candidate.TargetType == "StartupEntry" &&
                (candidate.TargetIdentifier.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ||
                 candidate.TargetIdentifier.Contains("Folder:User", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        private static void PopulateActionContractFields(
            OptimizationActionDtoResult dto,
            OptimizationCandidateDto candidate,
            int pass,
            string execIdentity,
            string activeSid)
        {
            string canTarget = GlobalOptimizationRegistry.NormalizeTarget(candidate.TargetType, candidate.TargetIdentifier);
            string owner = GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canTarget);
            dto.CanonicalTarget = canTarget;
            dto.AuthoritativeOwner = string.IsNullOrEmpty(owner) ? "CoreOptimization" : owner;
            dto.RequiredPermissions = IsStandardUserCandidate(candidate) ? "StandardUser" : "Administrator";
            dto.EligibilityState = candidate.EligibilityStatus.ToString();
            dto.EligibilityReason = candidate.ExclusionExplanation ?? candidate.EligibilityExplanation ?? candidate.Reason ?? string.Empty;
            dto.ExecutionMethod = candidate.TargetType;
            dto.ExecutionIdentity = execIdentity;
            dto.TargetSid = activeSid;
            dto.PassNumber = pass;
            dto.DisplayName = candidate.DisplayName;
            dto.ServiceClassification = candidate.ServiceClassification;
            dto.DelayedAutoStart = candidate.DelayedAutoStart;
            dto.TriggerStart = candidate.TriggerStart;
            dto.PreviousRunningState = candidate.CurrentRunningState;
            dto.FinalRunningState = candidate.CurrentRunningState;
        }

    }



public class RestorePointCreationException : Exception



    {



        public RestorePointCreationException(string message) : base(message) { }



        public RestorePointCreationException(string message, Exception innerException) : base(message, innerException) { }



    



        







    }



}



