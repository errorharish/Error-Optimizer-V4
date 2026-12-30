#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Architecture
{
    public enum AdaptiveScanEngineKind
    {
        InputOptimizer = 1,
        RegistryIntelligence = 2,
        GpuValues = 3,
        ApexOptimization = 4,
        Debloater = 5,
        BiosSafe = 6,
        CoreOptimization = 7
    }

    public enum AdaptiveValueStatus
    {
        Validated = 1,
        PreservedDefault = 2,
        RejectedUnsupported = 3
    }

    public sealed class AdaptiveValueSelection
    {
        public string SelectedValue { get; init; } = string.Empty;
        public string Rationale { get; init; } = string.Empty;
        public string EvidenceSource { get; init; } = string.Empty;
        public AdaptiveValueStatus ValidationStatus { get; init; } = AdaptiveValueStatus.Validated;
        public bool IsValidForExecution => ValidationStatus == AdaptiveValueStatus.Validated || ValidationStatus == AdaptiveValueStatus.PreservedDefault;
    }

    public sealed class PreflightCheckResult
    {
        public bool TargetAccessible { get; init; }
        public bool PermissionsSatisfied { get; init; }
        public bool ApiOrOperationSupported { get; init; }
        public bool DependenciesMet { get; init; }
        public bool SafetyApproved { get; init; }
        public bool BackupReady { get; init; }
        public bool PostStateVerifiable { get; init; }
        public string FailureReason { get; init; } = string.Empty;

        public bool AllPassed =>
            TargetAccessible &&
            PermissionsSatisfied &&
            ApiOrOperationSupported &&
            DependenciesMet &&
            SafetyApproved &&
            BackupReady &&
            PostStateVerifiable;
    }

    /// <summary>
    /// Explicit 11-gate validation trace required before an optimization can enter the Final Eligible Catalog.
    /// </summary>
    public sealed class ElevenGateTrace
    {
        public bool HardwareOsCompatible { get; init; }
        public bool TargetAvailable { get; init; }
        public bool Applicable { get; init; }
        public bool NotAlreadyOptimized { get; init; }
        public bool ExecutionPreflightPassed { get; init; }
        public bool AdaptiveValueValidated { get; init; }
        public bool DependenciesVerified { get; init; }
        public bool ConflictsResolved { get; init; }
        public bool SafetyKernelApproved { get; init; }
        public bool BackupRecoveryReady { get; init; }
        public bool PostStateVerificationSupported { get; init; }
        public string FirstBlockingGate { get; init; } = string.Empty;
        public string BlockingReason { get; init; } = string.Empty;

        public bool AllGatesPassed =>
            HardwareOsCompatible &&
            TargetAvailable &&
            Applicable &&
            NotAlreadyOptimized &&
            ExecutionPreflightPassed &&
            AdaptiveValueValidated &&
            DependenciesVerified &&
            ConflictsResolved &&
            SafetyKernelApproved &&
            BackupRecoveryReady &&
            PostStateVerificationSupported;
    }

    public sealed class AdaptiveCandidateInput
    {
        public AdaptiveScanEngineKind Engine { get; init; }
        public string CandidateId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ActionType { get; init; } = "SetRegistryValue";
        public string RawTarget { get; init; } = string.Empty;
        public string ProposedValue { get; init; } = string.Empty;
        public string CurrentValue { get; init; } = string.Empty;
        public string CatalogVersion { get; init; } = "4.0.0";
        public string WorkloadProfile { get; init; } = "Unified";
        public bool RequiresAdmin { get; init; }
        public bool HardwareOsCompatible { get; init; } = true;
        public bool TargetAvailable { get; init; } = true;
        public bool Applicable { get; init; } = true;
        public bool ApiSupported { get; init; } = true;
        public bool DependenciesMet { get; init; } = true;
        public bool SupportsBackup { get; init; } = true;
        public bool SupportsPostStateVerification { get; init; } = true;
        public bool IsReadOnlyAudit { get; init; }
        public string? CompatibilityReason { get; init; }
        public string? AvailabilityReason { get; init; }
        public string? DependencyReason { get; init; }
    }

    public sealed class AdaptiveScannedCandidate
    {
        public AdaptiveScanEngineKind Engine { get; init; }
        public string CandidateId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ActionType { get; init; } = string.Empty;
        public string RawTarget { get; init; } = string.Empty;
        public string CanonicalTarget { get; init; } = string.Empty;
        public string CatalogVersion { get; init; } = "4.0.0";
        public string DefinitionHash { get; init; } = string.Empty;
        public string CurrentValue { get; init; } = string.Empty;
        public AdaptiveValueSelection AdaptiveValue { get; init; } = new();
        public PreflightCheckResult Preflight { get; init; } = new();
        public ElevenGateTrace Gates { get; init; } = new();
        public GlobalAppliedStatus AppliedState { get; init; } = GlobalAppliedStatus.NOT_APPLIED;
        public string DriftOrRevalidationReason { get; init; } = string.Empty;
        public string BlockingReason { get; init; } = string.Empty;
        public bool IsExecutable => Gates.AllGatesPassed;
    }

    public sealed class AdaptiveScanReport
    {
        public string ScanId { get; init; } = Guid.NewGuid().ToString("N");
        public AdaptiveScanEngineKind Engine { get; init; }
        public bool IsFreshPreExecutionScan { get; init; }
        public bool IsPostExecutionRescan { get; init; }
        public bool IsReadOnlyScan { get; init; } = true;
        public DateTime ScannedAtUtc { get; init; } = DateTime.UtcNow;
        public string CatalogVersion { get; init; } = "4.0.0";
        public string HardwareFingerprint { get; init; } = string.Empty;
        public DeviceClassificationKind DeviceClassification { get; init; } = DeviceClassificationKind.Unknown;
        public bool IsOnAcPower { get; init; } = true;
        public int WindowsBuild { get; init; }
        public int TotalCatalogCount { get; init; }
        public int EligibleCount { get; init; }
        public int AlreadyOptimizedCount { get; init; }
        public int BlockedCount { get; init; }
        public int RequiresAdminCount { get; init; }
        public int UnsupportedCount { get; init; }
        public int IneligibleCount { get; init; }
        public int PartialFailureCount { get; init; }
        public int IncompleteRollbackCount { get; init; }
        public IReadOnlyList<AdaptiveScannedCandidate> Candidates { get; init; } = Array.Empty<AdaptiveScannedCandidate>();
        public IReadOnlyList<AdaptiveScannedCandidate> FinalEligibleCatalog { get; init; } = Array.Empty<AdaptiveScannedCandidate>();
    }

    /// <summary>
    /// Single authoritative 8-phase Adaptive Optimization Scanning System for ERROR OPTIMIZER V4.
    /// Shared across all 7 optimization engines (Input Optimizer, Registry Intelligence, GPU Values,
    /// Apex Optimization, Debloater, BIOS Safe, and Core Optimization) without duplicating catalogs or execution pipelines.
    /// Strictly read-only during scanning, performs fresh pre-execution validation, selects evidence-based adaptive values,
    /// enforces the 11-gate eligibility pipeline, reconciles persistent applied state across restarts, and detects partial failures.
    /// </summary>
    public sealed class AdaptiveOptimizationScanner
    {
        private static readonly Lazy<AdaptiveOptimizationScanner> _instance = new(() => new AdaptiveOptimizationScanner());
        public static AdaptiveOptimizationScanner Instance => _instance.Value;

        private readonly IAdaptiveHardwareProfileSource _profileSource;
        private readonly IEligibilityDeviceAdapter _deviceAdapter;
        private readonly GlobalAppliedStateManager _stateManager;

        public AdaptiveOptimizationScanner()
            : this(UniversalHardwareProfileProvider.Instance, WindowsEligibilityDeviceAdapter.Default, GlobalAppliedStateManager.Instance)
        {
        }

        public AdaptiveOptimizationScanner(
            IAdaptiveHardwareProfileSource profileSource,
            IEligibilityDeviceAdapter deviceAdapter,
            GlobalAppliedStateManager stateManager)
        {
            _profileSource = profileSource ?? throw new ArgumentNullException(nameof(profileSource));
            _deviceAdapter = deviceAdapter ?? throw new ArgumentNullException(nameof(deviceAdapter));
            _stateManager = stateManager ?? throw new ArgumentNullException(nameof(stateManager));
        }

        public (AdaptiveDeviceProfile Profile, DeviceOsContextSnapshot DeviceContext) CaptureNormalizedEnvironment(bool forceRefresh)
        {
            if (forceRefresh)
            {
                try { HardwareDetectionService.Instance.InvalidateCache(); } catch { }
                try { _profileSource.Invalidate(); } catch { }
            }

            AdaptiveDeviceProfile profile;
            try
            {
                profile = _profileSource.GetCurrent(forceRefresh);
            }
            catch
            {
                profile = new AdaptiveDeviceProfile();
            }

            DeviceOsContextSnapshot devCtx;
            try
            {
                devCtx = _deviceAdapter.CaptureDeviceContext();
            }
            catch
            {
                devCtx = new DeviceOsContextSnapshot();
            }

            return (profile, devCtx);
        }

        public AdaptiveScanReport Scan(
            AdaptiveScanEngineKind engine,
            IEnumerable<AdaptiveCandidateInput> inputs,
            bool forceRefresh = false,
            bool isPreExecutionScan = false,
            bool isPostExecutionRescan = false,
            string catalogVersion = "4.0.0",
            bool? callerIsElevatedOverride = null)
        {
            if (forceRefresh || isPreExecutionScan || isPostExecutionRescan)
            {
                try { _stateManager.ReloadFromDisk(); } catch { }
            }

            var (profile, devCtx) = CaptureNormalizedEnvironment(forceRefresh || isPreExecutionScan || isPostExecutionRescan);
            bool effectiveElevated = callerIsElevatedOverride ?? devCtx.IsElevated;
            if (callerIsElevatedOverride.HasValue)
            {
                devCtx = new DeviceOsContextSnapshot
                {
                    OsName = devCtx.OsName,
                    EditionId = devCtx.EditionId,
                    BuildNumber = devCtx.BuildNumber,
                    Architecture = devCtx.Architecture,
                    IsElevated = effectiveElevated,
                    IsRunningAsSystem = devCtx.IsRunningAsSystem,
                    IsOnAcPower = devCtx.IsOnAcPower,
                    IsModernStandby = devCtx.IsModernStandby,
                    HasPendingServicingReboot = devCtx.HasPendingServicingReboot,
                    ActiveUserSid = devCtx.ActiveUserSid
                };
            }

            var scanned = new List<AdaptiveScannedCandidate>();
            foreach (var input in inputs ?? Array.Empty<AdaptiveCandidateInput>())
            {
                if (input == null || string.IsNullOrWhiteSpace(input.CandidateId))
                    continue;
                scanned.Add(EvaluateCandidate(input, profile, devCtx));
            }

            var eligible = scanned.Where(c => c.IsExecutable).ToList();
            return new AdaptiveScanReport
            {
                ScanId = Guid.NewGuid().ToString("N"),
                Engine = engine,
                IsFreshPreExecutionScan = isPreExecutionScan,
                IsPostExecutionRescan = isPostExecutionRescan,
                IsReadOnlyScan = true,
                ScannedAtUtc = DateTime.UtcNow,
                CatalogVersion = catalogVersion,
                HardwareFingerprint = profile.Hardware.Fingerprint ?? string.Empty,
                DeviceClassification = profile.Hardware.DeviceClassification.IsDetected
                    ? profile.Hardware.DeviceClassification.Value
                    : DeviceClassificationKind.Unknown,
                IsOnAcPower = devCtx.IsOnAcPower,
                WindowsBuild = devCtx.BuildNumber,
                TotalCatalogCount = scanned.Count,
                EligibleCount = eligible.Count,
                AlreadyOptimizedCount = scanned.Count(c =>
                    !c.IsExecutable &&
                    c.Gates.HardwareOsCompatible &&
                    c.Gates.SafetyKernelApproved &&
                    (c.AppliedState == GlobalAppliedStatus.ALREADY_APPLIED ||
                     c.AppliedState == GlobalAppliedStatus.ALREADY_OPTIMAL ||
                     c.AppliedState == GlobalAppliedStatus.ACTIVE_PROFILE)),
                BlockedCount = scanned.Count(c => !c.IsExecutable && !c.Gates.SafetyKernelApproved),
                RequiresAdminCount = scanned.Count(c => !c.IsExecutable && c.Gates.SafetyKernelApproved && !c.Preflight.PermissionsSatisfied),
                UnsupportedCount = scanned.Count(c => !c.IsExecutable && !c.Gates.HardwareOsCompatible),
                IneligibleCount = scanned.Count(c => !c.IsExecutable),
                PartialFailureCount = scanned.Count(c => c.AppliedState == GlobalAppliedStatus.REVALIDATION_REQUIRED),
                IncompleteRollbackCount = scanned.Count(c => c.AppliedState == GlobalAppliedStatus.INCOMPLETE_ROLLBACK),
                Candidates = scanned,
                FinalEligibleCatalog = eligible
            };
        }

        public AdaptiveScanReport RunFreshPreExecutionScan(
            AdaptiveScanEngineKind engine,
            IEnumerable<AdaptiveCandidateInput> inputs,
            string catalogVersion = "4.0.0",
            bool? callerIsElevatedOverride = null)
        {
            return Scan(
                engine,
                inputs,
                forceRefresh: true,
                isPreExecutionScan: true,
                isPostExecutionRescan: false,
                catalogVersion: catalogVersion,
                callerIsElevatedOverride: callerIsElevatedOverride);
        }

        public AdaptiveScanReport RunPostExecutionRescan(
            AdaptiveScanEngineKind engine,
            IEnumerable<AdaptiveCandidateInput> inputs,
            string catalogVersion = "4.0.0",
            bool? callerIsElevatedOverride = null)
        {
            return Scan(
                engine,
                inputs,
                forceRefresh: true,
                isPreExecutionScan: false,
                isPostExecutionRescan: true,
                catalogVersion: catalogVersion,
                callerIsElevatedOverride: callerIsElevatedOverride);
        }

        public AdaptiveScannedCandidate EvaluateCandidate(
            AdaptiveCandidateInput input,
            AdaptiveDeviceProfile profile,
            DeviceOsContextSnapshot devCtx)
        {
            string canTarget = GlobalOptimizationRegistry.NormalizeTarget(input.ActionType, string.IsNullOrWhiteSpace(input.RawTarget) ? input.CandidateId : input.RawTarget);

            // Gate 6 (computed early so Adaptive Value participates cleanly in state comparison & safety)
            var adaptive = SelectAdaptiveValue(profile, devCtx, input, canTarget);
            string effectiveValue = adaptive.IsValidForExecution ? adaptive.SelectedValue : input.ProposedValue;
            string effectiveVersion = string.IsNullOrWhiteSpace(input.CatalogVersion) ? "4.0.0" : input.CatalogVersion;
            string defHash = GlobalAppliedStateManager.ComputeDefinitionHash(input.ActionType, canTarget, effectiveValue);
            string deviceFp = profile.Hardware.Fingerprint ?? string.Empty;

            // Phase 2/8 State Reconciliation & Duplicate Optimization Prevention
            var appliedStatus = _stateManager.EvaluateDuplicateAndDriftState(
                canTarget,
                effectiveValue,
                effectiveVersion,
                defHash,
                deviceFp,
                out string liveObserved,
                out string driftReason,
                string.IsNullOrWhiteSpace(input.CurrentValue) ? null : input.CurrentValue);

            string effectiveCurrent = !string.IsNullOrWhiteSpace(liveObserved) ? liveObserved : input.CurrentValue;

            // Gate 1: Hardware / OS Compatibility
            bool hwOsOk = input.HardwareOsCompatible &&
                          (!profile.Hardware.OperatingSystem.IsSupported.IsDetected || profile.Hardware.OperatingSystem.IsSupported.Value);

            // Gate 2: Target Available
            bool targetAvail = input.TargetAvailable;

            // Gate 3: Applicable (non-read-only audit & domain applicable)
            bool applicable = input.Applicable && !input.IsReadOnlyAudit;

            // Gate 4: Not Already Optimized / Duplicate Prevention
            bool notAlreadyOpt =
                appliedStatus != GlobalAppliedStatus.ALREADY_APPLIED &&
                appliedStatus != GlobalAppliedStatus.ALREADY_OPTIMAL &&
                appliedStatus != GlobalAppliedStatus.ACTIVE_PROFILE;

            // Gate 9 precondition: SafetyKernel R01–R28 & HardProtect & Defender rules
            bool safetyOk = CheckSafetyApproved(input, canTarget, effectiveValue, out string safetyReason);

            // Gate 8: Conflicts Resolved
            bool conflictsResolved = !OptimizationConflictEngine.Instance.HasConflict(
                input.CandidateId,
                string.IsNullOrWhiteSpace(input.WorkloadProfile) ? "Unified" : input.WorkloadProfile,
                devCtx.IsOnAcPower,
                out string conflictReason);

            // Gate 7: Dependencies Verified
            bool depsOk = input.DependenciesMet;

            // Gate 5: Execution Reliability Preflight
            var preflight = RunExecutionPreflight(input, canTarget, devCtx, safetyOk, safetyReason, depsOk);

            // Gate 10 & 11: Backup/Recovery & Post-State Verification
            bool backupReady = preflight.BackupReady;
            bool postVerifySupported = preflight.PostStateVerifiable;

            // Build strict 11-gate trace in canonical order
            var gates = BuildGateTrace(
                hwOsOk,
                targetAvail,
                applicable,
                notAlreadyOpt,
                preflight,
                adaptive,
                depsOk,
                conflictsResolved,
                safetyOk,
                backupReady,
                postVerifySupported,
                input,
                appliedStatus,
                driftReason,
                conflictReason,
                safetyReason,
                profile);

            return new AdaptiveScannedCandidate
            {
                Engine = input.Engine,
                CandidateId = input.CandidateId,
                DisplayName = input.DisplayName,
                ActionType = input.ActionType,
                RawTarget = input.RawTarget,
                CanonicalTarget = canTarget,
                CatalogVersion = effectiveVersion,
                DefinitionHash = defHash,
                CurrentValue = effectiveCurrent,
                AdaptiveValue = adaptive,
                Preflight = preflight,
                Gates = gates,
                AppliedState = appliedStatus,
                DriftOrRevalidationReason = driftReason,
                BlockingReason = gates.BlockingReason
            };
        }

        /// <summary>
        /// Phase 4 — Adaptive Value Intelligence: chooses evidence-based hardware/device/power-aware target values.
        /// Never blindly applies universal aggressive overrides across Laptops, Desktops, Workstations, and VMs.
        /// </summary>
        public static AdaptiveValueSelection SelectAdaptiveValue(
            AdaptiveDeviceProfile profile,
            DeviceOsContextSnapshot devCtx,
            AdaptiveCandidateInput input,
            string canonicalTarget)
        {
            var deviceClass = profile.Hardware.DeviceClassification.IsDetected
                ? profile.Hardware.DeviceClassification.Value
                : (devCtx.IsOnAcPower ? DeviceClassificationKind.Unknown : DeviceClassificationKind.Laptop);

            bool isVm = deviceClass == DeviceClassificationKind.VirtualMachine;
            bool isLaptopOrHybrid = deviceClass is DeviceClassificationKind.Laptop or DeviceClassificationKind.Hybrid ||
                                    (profile.Hardware.Platform.IsLaptop.TryGetValue(out bool lap) && lap);
            bool onBattery = !devCtx.IsOnAcPower;
            string proposed = input.ProposedValue ?? string.Empty;

            // Reject hazardous/regressive writes unconditionally
            if (HardProtectRegistry.IsRegressiveRegistryWrite(input.RawTarget, proposed, out string regressiveReason) ||
                HardProtectRegistry.IsRegressiveRegistryWrite(canonicalTarget, proposed, out regressiveReason))
            {
                return new AdaptiveValueSelection
                {
                    SelectedValue = input.CurrentValue,
                    Rationale = regressiveReason,
                    EvidenceSource = "HardProtectRegistry + Telemetry Regression Matrix",
                    ValidationStatus = AdaptiveValueStatus.RejectedUnsupported
                };
            }

            // Virtual machines: reject physical power-state / parking / vendor GPU register mutations
            if (isVm && (canonicalTarget.StartsWith("POWER:", StringComparison.OrdinalIgnoreCase) ||
                         canonicalTarget.Contains("PowerMizer", StringComparison.OrdinalIgnoreCase) ||
                         canonicalTarget.Contains("KMD_", StringComparison.OrdinalIgnoreCase) ||
                         canonicalTarget.Contains("HwSchMode", StringComparison.OrdinalIgnoreCase)))
            {
                return new AdaptiveValueSelection
                {
                    SelectedValue = input.CurrentValue,
                    Rationale = "Hypervisor/VM platform manages CPU power states and GPU scheduling externally.",
                    EvidenceSource = "DeviceClassification=VirtualMachine",
                    ValidationStatus = AdaptiveValueStatus.RejectedUnsupported
                };
            }

            // 1. Win32PrioritySeparation adaptation by Device Classification (Gaming/Desktop short variable quantum vs Workstation sustained compute)
            if (canonicalTarget.EndsWith(@"\PRIORITYCONTROL\WIN32PRIORITYSEPARATION", StringComparison.OrdinalIgnoreCase))
            {
                string adaptedPrio = deviceClass == DeviceClassificationKind.Workstation ? "24" : "38";
                return new AdaptiveValueSelection
                {
                    SelectedValue = adaptedPrio,
                    Rationale = deviceClass == DeviceClassificationKind.Workstation
                        ? "Workstation profile selects fixed quantum Win32PrioritySeparation=24 (0x18) for sustained compute/render threads."
                        : $"Interactive {deviceClass} profile selects short-variable-quantum Win32PrioritySeparation=38 (0x26) for foreground responsiveness.",
                    EvidenceSource = $"DeviceClassification={deviceClass}",
                    ValidationStatus = AdaptiveValueStatus.Validated
                };
            }

            // 2. MMCSS SystemResponsiveness (preserve valid optimal 10..20 without clobbering lower-latency 10)
            if (canonicalTarget.EndsWith(@"\SYSTEMPROFILE\SYSTEMRESPONSIVENESS", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(input.CurrentValue?.Trim(), out int curResp) && curResp >= 10 && curResp <= 20)
                {
                    return new AdaptiveValueSelection
                    {
                        SelectedValue = curResp.ToString(),
                        Rationale = $"Preserving valid MMCSS SystemResponsiveness={curResp} (optimal low-latency range 10–20).",
                        EvidenceSource = "MMCSS SystemProfile specification",
                        ValidationStatus = AdaptiveValueStatus.PreservedDefault
                    };
                }

                string adapted = deviceClass == DeviceClassificationKind.Workstation ? "20" : "10";
                return new AdaptiveValueSelection
                {
                    SelectedValue = adapted,
                    Rationale = deviceClass == DeviceClassificationKind.Workstation
                        ? "Workstation profile reserves 20% CPU quantum headroom for sustained background I/O & creative pipelines."
                        : "Interactive Gaming/Desktop profile uses validated 10% MMCSS non-realtime reserve.",
                    EvidenceSource = $"DeviceClassification={deviceClass}",
                    ValidationStatus = AdaptiveValueStatus.Validated
                };
            }

            // 3. Hardware-Accelerated GPU Scheduling (HwSchMode=2): WDDM 2.7+, >= 6 GiB VRAM, Build >= 19041
            if (canonicalTarget.EndsWith(@"\GRAPHICSDRIVERS\HWSCHMODE", StringComparison.OrdinalIgnoreCase))
            {
                bool hagsOsOk = profile.Hardware.OperatingSystem.Features.TryGetValue("HardwareAcceleratedGpuScheduling", out var feat) && feat.IsDetected && feat.Value;
                var primaryGpu = profile.Hardware.Gpus.FirstOrDefault(g => g.IsPrimary) ?? profile.Hardware.Gpus.FirstOrDefault();
                bool wddmOk = primaryGpu != null && primaryGpu.WddmVersion.IsDetected && primaryGpu.WddmVersion.Value >= new Version(2, 7);
                bool vramOk = primaryGpu != null && primaryGpu.DedicatedVideoMemoryBytes.IsDetected && primaryGpu.DedicatedVideoMemoryBytes.Value >= 6L * 1024 * 1024 * 1024;

                if (!hagsOsOk || !wddmOk || !vramOk)
                {
                    return new AdaptiveValueSelection
                    {
                        SelectedValue = input.CurrentValue,
                        Rationale = "HAGS requires Windows 10 2004+, WDDM 2.7+ driver, and >= 6 GB dedicated VRAM.",
                        EvidenceSource = "UniversalHardwareProfile GPU + WDDM + VRAM check",
                        ValidationStatus = AdaptiveValueStatus.RejectedUnsupported
                    };
                }

                return new AdaptiveValueSelection
                {
                    SelectedValue = "2",
                    Rationale = $"Validated HAGS (HwSchMode=2) for WDDM {primaryGpu!.WddmVersion.Value} with >= 6 GB VRAM.",
                    EvidenceSource = "Microsoft WDDM 2.7 HAGS specification",
                    ValidationStatus = AdaptiveValueStatus.Validated
                };
            }

            // 4. Input Queue Sizing: validate safe buffer (100), block hazardous 20 underflow
            if (canonicalTarget.EndsWith(@"\MOUCLASS\PARAMETERS\MOUSEDATAQUEUESIZE", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.EndsWith(@"\KBDCLASS\PARAMETERS\KEYBOARDDATAQUEUESIZE", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(proposed.Trim(), out int q) && q < 100)
                {
                    return new AdaptiveValueSelection
                    {
                        SelectedValue = "100",
                        Rationale = $"Upgrading underflow queue size ({q}) to safe Windows driver baseline 100 to prevent HID packet drops.",
                        EvidenceSource = "mouclass/kbdclass safety baseline",
                        ValidationStatus = AdaptiveValueStatus.Validated
                    };
                }
            }

            // 5. Power Minimum Processor State & Core Parking: preserve Turbo headroom on AC & DC
            if (canonicalTarget.Contains("PROCTHROTTLEMIN", StringComparison.OrdinalIgnoreCase) ||
                input.CandidateId.Contains("minimum_processor_state", StringComparison.OrdinalIgnoreCase))
            {
                return new AdaptiveValueSelection
                {
                    SelectedValue = "5",
                    Rationale = "Minimum Processor State 5% preserves Turbo Boost / Thermal Velocity Boost headroom on both Desktop and Laptop.",
                    EvidenceSource = "AiMaxPerformanceProfile thermal headroom policy",
                    ValidationStatus = AdaptiveValueStatus.Validated
                };
            }

            // 6. Battery gating on aggressive AC-only CPU/power optimizations
            if (onBattery && (canonicalTarget.StartsWith("POWER:", StringComparison.OrdinalIgnoreCase) ||
                              input.CandidateId.StartsWith("TUNE_POWER_", StringComparison.OrdinalIgnoreCase) ||
                              input.CandidateId.Contains("CORE_PARKING", StringComparison.OrdinalIgnoreCase)))
            {
                return new AdaptiveValueSelection
                {
                    SelectedValue = input.CurrentValue,
                    Rationale = "System is running on DC battery; aggressive AC power overrides are suppressed to protect battery life and thermals.",
                    EvidenceSource = "DevicePower=Battery",
                    ValidationStatus = AdaptiveValueStatus.RejectedUnsupported
                };
            }

            return new AdaptiveValueSelection
            {
                SelectedValue = proposed,
                Rationale = $"Validated '{proposed}' for {deviceClass} ({(onBattery ? "Battery" : "AC")} power).",
                EvidenceSource = "AdaptiveOptimizationScanner policy",
                ValidationStatus = AdaptiveValueStatus.Validated
            };
        }

        private PreflightCheckResult RunExecutionPreflight(
            AdaptiveCandidateInput input,
            string canTarget,
            DeviceOsContextSnapshot devCtx,
            bool safetyOk,
            string safetyReason,
            bool depsOk)
        {
            if (input.IsReadOnlyAudit)
            {
                return new PreflightCheckResult
                {
                    TargetAccessible = input.TargetAvailable,
                    PermissionsSatisfied = true,
                    ApiOrOperationSupported = true,
                    DependenciesMet = true,
                    SafetyApproved = true,
                    BackupReady = false,
                    PostStateVerifiable = true,
                    FailureReason = "Read-only diagnostic audit entry (not executable)."
                };
            }

            if (!safetyOk)
            {
                return new PreflightCheckResult
                {
                    TargetAccessible = input.TargetAvailable,
                    PermissionsSatisfied = !input.RequiresAdmin || devCtx.IsElevated,
                    ApiOrOperationSupported = input.ApiSupported,
                    DependenciesMet = depsOk,
                    SafetyApproved = false,
                    BackupReady = input.SupportsBackup,
                    PostStateVerifiable = input.SupportsPostStateVerification,
                    FailureReason = safetyReason
                };
            }

            bool isHklm = canTarget.StartsWith(@"REG:HKLM\", StringComparison.OrdinalIgnoreCase) ||
                          canTarget.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase) ||
                          canTarget.StartsWith("TASK:", StringComparison.OrdinalIgnoreCase) ||
                          canTarget.StartsWith("POWER:", StringComparison.OrdinalIgnoreCase);
            bool permsOk = (!input.RequiresAdmin && !isHklm) || devCtx.IsElevated;
            bool targetAccessible = input.TargetAvailable;
            string failReason = string.Empty;

            if (!permsOk)
            {
                failReason = "Administrator elevation required to modify target.";
            }
            else if (canTarget.StartsWith("REG:", StringComparison.OrdinalIgnoreCase) &&
                     TrySplitRegistryTarget(canTarget[4..], out string hive, out string subKey, out string valName))
            {
                if (hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) && devCtx.IsRunningAsSystem && string.IsNullOrWhiteSpace(devCtx.ActiveUserSid))
                {
                    targetAccessible = false;
                    failReason = "Session 0 service cannot access per-user HKCU hive without an active user session SID.";
                }
                else
                {
                    var probe = _deviceAdapter.ProbeRegistryWrite(hive, subKey, valName, allowCreateSubKey: true);
                    if (probe.PermissionDeniedByAcl)
                    {
                        permsOk = false;
                        failReason = string.IsNullOrWhiteSpace(probe.Reason) ? "Registry ACL denied write access." : probe.Reason;
                    }
                    else if (!probe.CanWrite && input.RequiresAdmin && !devCtx.IsElevated)
                    {
                        permsOk = false;
                        failReason = string.IsNullOrWhiteSpace(probe.Reason) ? "Registry write requires elevation." : probe.Reason;
                    }
                    else if (!probe.KeyExists && !probe.ParentExists && !input.TargetAvailable)
                    {
                        targetAccessible = false;
                        failReason = string.IsNullOrWhiteSpace(probe.Reason) ? "Registry parent key path does not exist." : probe.Reason;
                    }
                }
            }
            else if (canTarget.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase))
            {
                string svcName = canTarget[4..];
                var svcProbe = _deviceAdapter.ProbeServiceAccess(svcName);
                if (!svcProbe.Exists)
                {
                    targetAccessible = false;
                    failReason = string.IsNullOrWhiteSpace(svcProbe.Reason) ? $"Service '{svcName}' not installed." : svcProbe.Reason;
                }
                else if (svcProbe.PermissionDeniedByAcl || (!svcProbe.CanWriteConfig && !devCtx.IsElevated))
                {
                    permsOk = false;
                    failReason = string.IsNullOrWhiteSpace(svcProbe.Reason) ? $"Insufficient permissions for service '{svcName}'." : svcProbe.Reason;
                }
            }

            if (!input.SupportsBackup && string.IsNullOrWhiteSpace(failReason))
                failReason = "Pre-execution backup capture is unavailable for this operation.";
            if (!input.SupportsPostStateVerification && string.IsNullOrWhiteSpace(failReason))
                failReason = "Post-execution state readback verification is unsupported.";
            if (!depsOk && string.IsNullOrWhiteSpace(failReason))
                failReason = input.DependencyReason ?? "Required dependency is missing or disabled.";

            return new PreflightCheckResult
            {
                TargetAccessible = targetAccessible,
                PermissionsSatisfied = permsOk,
                ApiOrOperationSupported = input.ApiSupported,
                DependenciesMet = depsOk,
                SafetyApproved = safetyOk,
                BackupReady = input.SupportsBackup,
                PostStateVerifiable = input.SupportsPostStateVerification,
                FailureReason = failReason
            };
        }

        private static bool CheckSafetyApproved(
            AdaptiveCandidateInput input,
            string canTarget,
            string proposedValue,
            out string reason)
        {
            if (OptimizationConflictEngine.IsEliminatedRegressiveCandidate(input.CandidateId, out string elimReason))
            {
                reason = elimReason;
                return false;
            }

            var (blockedDefender, defenderReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
            if (blockedDefender)
            {
                reason = defenderReason;
                return false;
            }

            if (HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, proposedValue, out string regReason) ||
                HardProtectRegistry.IsRegressiveRegistryWrite(input.RawTarget, proposedValue, out regReason))
            {
                reason = regReason;
                return false;
            }

            if (canTarget.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase))
            {
                string svc = canTarget[4..];
                if (HardProtectRegistry.IsServiceProtected(svc))
                {
                    reason = $"Service '{svc}' is protected by SafetyKernel/HardProtectRegistry.";
                    return false;
                }
            }

            if (canTarget.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase))
            {
                string pkg = canTarget[5..];
                if (ProtectedApplicationPolicy.IsProtectedPackage(pkg) || ProtectedApplicationPolicy.IsProtectedPackage(input.DisplayName))
                {
                    reason = $"Package '{input.DisplayName}' is protected by ProtectedApplicationPolicy.";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }

        private static ElevenGateTrace BuildGateTrace(
            bool hwOsOk,
            bool targetAvail,
            bool applicable,
            bool notAlreadyOpt,
            PreflightCheckResult preflight,
            AdaptiveValueSelection adaptive,
            bool depsOk,
            bool conflictsResolved,
            bool safetyOk,
            bool backupReady,
            bool postVerifySupported,
            AdaptiveCandidateInput input,
            GlobalAppliedStatus appliedStatus,
            string driftReason,
            string conflictReason,
            string safetyReason,
            AdaptiveDeviceProfile profile)
        {
            bool preflightOk = preflight.AllPassed;
            bool adaptiveOk = adaptive.IsValidForExecution;

            string firstBlocking = string.Empty;
            string blockingReason = string.Empty;

            if (!hwOsOk)
            {
                firstBlocking = "HardwareOsCompatibility";
                blockingReason = input.CompatibilityReason ?? profile.Hardware.OperatingSystem.CompatibilityReason ?? "Incompatible hardware or OS build.";
            }
            else if (!targetAvail)
            {
                firstBlocking = "TargetAvailable";
                blockingReason = input.AvailabilityReason ?? "Optimization target does not exist on this system.";
            }
            else if (!applicable)
            {
                firstBlocking = "Applicable";
                blockingReason = input.IsReadOnlyAudit ? "Diagnostic read-only audit entry." : (input.AvailabilityReason ?? "Not applicable to current device configuration.");
            }
            else if (!notAlreadyOpt)
            {
                firstBlocking = "NotAlreadyOptimized";
                blockingReason = appliedStatus == GlobalAppliedStatus.ALREADY_APPLIED
                    ? "Already applied and verified on this device."
                    : "Target is already in its optimal state.";
            }
            else if (!safetyOk)
            {
                firstBlocking = "SafetyKernelApproval";
                blockingReason = safetyReason;
            }
            else if (!conflictsResolved)
            {
                firstBlocking = "ConflictResolution";
                blockingReason = conflictReason;
            }
            else if (!adaptiveOk)
            {
                firstBlocking = "AdaptiveValueValidation";
                blockingReason = adaptive.Rationale;
            }
            else if (!depsOk)
            {
                firstBlocking = "DependencyVerification";
                blockingReason = input.DependencyReason ?? "Required dependency is unavailable.";
            }
            else if (!preflightOk)
            {
                firstBlocking = "ExecutionPreflight";
                blockingReason = !string.IsNullOrWhiteSpace(preflight.FailureReason) ? preflight.FailureReason : "Execution reliability preflight check failed.";
            }
            else if (!backupReady)
            {
                firstBlocking = "BackupRecoveryReadiness";
                blockingReason = "Pre-execution backup/rollback support is not ready.";
            }
            else if (!postVerifySupported)
            {
                firstBlocking = "PostStateVerificationSupport";
                blockingReason = "Post-execution OS state verification is unsupported.";
            }
            else if (!string.IsNullOrWhiteSpace(driftReason))
            {
                // Eligible for re-execution because of verified external reversion or catalog/definition change.
                blockingReason = driftReason;
            }

            return new ElevenGateTrace
            {
                HardwareOsCompatible = hwOsOk,
                TargetAvailable = targetAvail,
                Applicable = applicable,
                NotAlreadyOptimized = notAlreadyOpt,
                ExecutionPreflightPassed = preflightOk,
                AdaptiveValueValidated = adaptiveOk,
                DependenciesVerified = depsOk,
                ConflictsResolved = conflictsResolved,
                SafetyKernelApproved = safetyOk,
                BackupRecoveryReady = backupReady,
                PostStateVerificationSupported = postVerifySupported,
                FirstBlockingGate = firstBlocking,
                BlockingReason = blockingReason
            };
        }

        private static bool TrySplitRegistryTarget(string path, out string hive, out string subKey, out string valName)
        {
            hive = string.Empty;
            subKey = string.Empty;
            valName = string.Empty;
            if (string.IsNullOrWhiteSpace(path)) return false;

            int first = path.IndexOf('\\');
            int last = path.LastIndexOf('\\');
            if (first <= 0 || last <= first) return false;

            hive = path[..first].ToUpperInvariant();
            subKey = path[(first + 1)..last];
            valName = path[(last + 1)..];
            return !string.IsNullOrWhiteSpace(subKey);
        }
    }
}
