#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.Core.V4.Architecture
{
    // ─────────────────────────────────────────────────────────────────────────────
    // Phase 1 — Universal Adaptive Hardware Intelligence: read-only contracts.
    //
    // Four concepts are kept strictly apart:
    //   1. Hardware capabilities  → UniversalHardwareProfile (static facts, fingerprinted)
    //   2. Runtime conditions     → RuntimeConditionsProfile (sampled, short-lived)
    //   3. Workload requirements  → WorkloadHardwareRequirement (declarative, no thresholds baked in)
    //   4. Eligibility / safety   → UniversalEligibilityEngine, SafetyKernel, HardProtectRegistry (unchanged)
    //
    // Nothing in these contracts executes, plans or authorizes an optimization.
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Per-field detection status. Consumers must treat anything other than Detected as "no evidence".</summary>
    public enum HardwareFieldStatus
    {
        /// <summary>No authoritative evidence (detection did not run, the snapshot is unattributed, or the value is only a model-name inference).</summary>
        Unknown = 0,
        /// <summary>Value was read from an authoritative OS, firmware or driver source.</summary>
        Detected = 1,
        /// <summary>The source exists but did not report a usable value (missing driver, permission or API error, invalid value).</summary>
        Unavailable = 2,
        /// <summary>This device, OS build or probe cannot provide the value at all.</summary>
        Unsupported = 3
    }

    /// <summary>
    /// A single normalized profile value with its status, provenance and an explanation when it is not Detected.
    /// <see cref="Value"/> is only meaningful when <see cref="Status"/> is <see cref="HardwareFieldStatus.Detected"/>.
    /// </summary>
    public sealed class ProfileField<T>
    {
        public HardwareFieldStatus Status { get; }
        public T? Value { get; }
        public string Source { get; }
        public string Note { get; }

        private ProfileField(HardwareFieldStatus status, T? value, string source, string note)
        {
            Status = status;
            Value = value;
            Source = source ?? string.Empty;
            Note = note ?? string.Empty;
        }

        public bool IsDetected => Status == HardwareFieldStatus.Detected;

        public bool TryGetValue(out T value)
        {
            if (Status == HardwareFieldStatus.Detected && Value is not null)
            {
                value = Value;
                return true;
            }
            value = default!;
            return false;
        }

        public static ProfileField<T> Detected(T value, string source, string note = "") =>
            new(HardwareFieldStatus.Detected, value, source, note);

        public static ProfileField<T> Unavailable(string note, string source = "") =>
            new(HardwareFieldStatus.Unavailable, default, source, note);

        public static ProfileField<T> Unsupported(string note, string source = "") =>
            new(HardwareFieldStatus.Unsupported, default, source, note);

        public static ProfileField<T> Unknown(string note, string source = "") =>
            new(HardwareFieldStatus.Unknown, default, source, note);

        public override string ToString() => Status == HardwareFieldStatus.Detected
            ? $"{Value} ({Source})"
            : $"{Status}: {Note}";
    }

    public enum CpuVendorKind { Unknown = 0, Intel, Amd, Qualcomm, Other }
    public enum CpuArchitectureKind { Unknown = 0, X86, X64, Arm, Arm64, Other }
    public enum GpuVendorKind { Unknown = 0, Nvidia, Amd, Intel, Qualcomm, Microsoft, Other }
    public enum GpuPlacementKind { Unknown = 0, Integrated, Discrete }
    public enum MemoryGenerationKind { Unknown = 0, Ddr, Ddr2, Ddr3, Ddr4, Ddr5, Lpddr, Lpddr2, Lpddr3, Lpddr4, Lpddr5, Hbm, Hbm2, Hbm3, LogicalNonVolatile, Other }
    public enum StorageTechnologyKind { Unknown = 0, Nvme, SataSsd, Hdd, UsbAttached }
    public enum StorageHealthKind { Unknown = 0, Healthy, Warning, PredictedFailure }
    public enum FirmwareKind { Unknown = 0, LegacyBios, Uefi }
    public enum PowerSourceKind { Unknown = 0, Ac, Battery }
    public enum DeviceClassificationKind { Unknown = 0, Desktop, Laptop, Workstation, Hybrid, VirtualMachine }

    public sealed class NetworkCapabilityProfile
    {
        public ProfileField<int> ActiveAdapterCount { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<bool> HasPhysicalNic { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> HasWifi { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<double> MaxLinkSpeedMbps { get; init; } = ProfileField<double>.Unknown("Not evaluated.");
        public IReadOnlyList<string> AdapterNames { get; init; } = Array.Empty<string>();
    }

    public sealed class PeripheralCapabilityProfile
    {
        public ProfileField<bool> HasTouchOrDigitizer { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> HasAudioDevice { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
    }

    public sealed class CpuCapabilityProfile
    {
        public ProfileField<string> Model { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<CpuVendorKind> Vendor { get; init; } = ProfileField<CpuVendorKind>.Unknown("Not evaluated.");
        /// <summary>Raw vendor string as reported (useful for unknown/future vendors).</summary>
        public ProfileField<string> VendorIdentifier { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<CpuArchitectureKind> Architecture { get; init; } = ProfileField<CpuArchitectureKind>.Unknown("Not evaluated.");
        public ProfileField<int> PhysicalCores { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> LogicalProcessors { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<bool> SimultaneousMultithreading { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> IsHybrid { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<int> PerformanceCores { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> EfficiencyCores { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> L3CacheDomains { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        /// <summary>True when L3 cache domains report different sizes (capability-based; no model names).</summary>
        public ProfileField<bool> HasAsymmetricL3Cache { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<double> BaseFrequencyGhz { get; init; } = ProfileField<double>.Unknown("Not evaluated.");
        public ProfileField<IReadOnlyList<string>> InstructionSetExtensions { get; init; } = ProfileField<IReadOnlyList<string>>.Unknown("Not evaluated.");
    }

    public sealed class GpuCapabilityProfile
    {
        public int Index { get; init; }
        public ProfileField<string> Name { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<GpuVendorKind> Vendor { get; init; } = ProfileField<GpuVendorKind>.Unknown("Not evaluated.");
        public ProfileField<int> PciVendorId { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> PciDeviceId { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<GpuPlacementKind> Placement { get; init; } = ProfileField<GpuPlacementKind>.Unknown("Not evaluated.");
        public ProfileField<long> DedicatedVideoMemoryBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<long> SharedSystemMemoryBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<string> DriverVersion { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<string> DriverDate { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        /// <summary>WDDM version decoded from the Windows driver-version numbering scheme (e.g. 31.x → 3.1).</summary>
        public ProfileField<Version> WddmVersion { get; init; } = ProfileField<Version>.Unknown("Not evaluated.");
        public ProfileField<string> Architecture { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        /// <summary>
        /// Whether the OS/driver prerequisites for hardware-accelerated GPU scheduling are met. Only ever Detected as
        /// <c>false</c> (prerequisite provably missing); a met prerequisite alone is not proof of support, so it stays Unknown.
        /// </summary>
        public ProfileField<bool> HardwareSchedulingPrerequisitesMet { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public bool IsPrimary { get; init; }
        public bool HasVendorDriver => DriverVersion.IsDetected;
    }

    public sealed class MemoryModuleProfile
    {
        public string Locator { get; init; } = string.Empty;
        public ProfileField<long> CapacityBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<int> RatedSpeedMts { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> ConfiguredSpeedMts { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<MemoryGenerationKind> Generation { get; init; } = ProfileField<MemoryGenerationKind>.Unknown("Not evaluated.");
    }

    public sealed class MemoryCapabilityProfile
    {
        public ProfileField<long> InstalledBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<long> UsableBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<int> SpeedMts { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<MemoryGenerationKind> Generation { get; init; } = ProfileField<MemoryGenerationKind>.Unknown("Not evaluated.");
        /// <summary>Raw SMBIOS Type 17 memory-type code (kept for unknown/future generations).</summary>
        public ProfileField<int> SmbiosMemoryTypeCode { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> PopulatedModules { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> TotalSlots { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> ActiveChannels { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public IReadOnlyList<MemoryModuleProfile> Modules { get; init; } = Array.Empty<MemoryModuleProfile>();
    }

    public sealed class StorageDeviceProfile
    {
        public string Volume { get; init; } = string.Empty;
        public bool IsSystemVolume { get; init; }
        public ProfileField<string> Model { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<StorageTechnologyKind> Technology { get; init; } = ProfileField<StorageTechnologyKind>.Unknown("Not evaluated.");
        public ProfileField<bool> IsSolidState { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<long> DiskCapacityBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<long> VolumeCapacityBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        /// <summary>Free space at detection time (point-in-time; excluded from the fingerprint).</summary>
        public ProfileField<long> VolumeFreeBytes { get; init; } = ProfileField<long>.Unknown("Not evaluated.");
        public ProfileField<StorageHealthKind> Health { get; init; } = ProfileField<StorageHealthKind>.Unknown("Not evaluated.");
    }

    public sealed class PlatformFirmwareProfile
    {
        public ProfileField<string> Manufacturer { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<string> Model { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<string> BiosVersion { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<FirmwareKind> Firmware { get; init; } = ProfileField<FirmwareKind>.Unknown("Not evaluated.");
        public ProfileField<bool> SecureBootEnabled { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> TpmPresent { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> VirtualizationFirmwareEnabled { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> ResizableBarEnabled { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> HasSystemBattery { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> IsLaptop { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> IsModernStandby { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<bool> HasThermalSensors { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
    }

    public sealed class OperatingSystemProfile
    {
        public ProfileField<string> ProductName { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<string> DisplayVersion { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<int> Build { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<int> Revision { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public ProfileField<string> Edition { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<string> Architecture { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public ProfileField<bool> IsSupported { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        public ProfileField<string> SupportTier { get; init; } = ProfileField<string>.Unknown("Not evaluated.");
        public string CompatibilityReason { get; init; } = string.Empty;
        public ProfileField<bool> IsFutureBuild { get; init; } = ProfileField<bool>.Unknown("Not evaluated.");
        /// <summary>OS feature availability evaluated from the canonical build/edition capability matrix.</summary>
        public IReadOnlyDictionary<string, ProfileField<bool>> Features { get; init; } =
            new Dictionary<string, ProfileField<bool>>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Static (fingerprinted) hardware and OS capabilities. Never contains runtime state.</summary>
    public sealed class UniversalHardwareProfile
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public DateTime DetectedAtUtc { get; init; }
        /// <summary>Stable hash of hardware/OS identity. Changes when hardware, drivers or the OS build change.</summary>
        public string Fingerprint { get; init; } = string.Empty;
        /// <summary>True when the source snapshot carried detection provenance (live detection).</summary>
        public bool IsAttributed { get; init; }
        /// <summary>True when any section failed or was unattributed; Phase 2 must degrade gracefully.</summary>
        public bool IsPartial { get; init; }
        public IReadOnlyList<string> DetectionIssues { get; init; } = Array.Empty<string>();

        public CpuCapabilityProfile Cpu { get; init; } = new();
        public ProfileField<int> GpuCount { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public IReadOnlyList<GpuCapabilityProfile> Gpus { get; init; } = Array.Empty<GpuCapabilityProfile>();
        public MemoryCapabilityProfile Memory { get; init; } = new();
        public ProfileField<int> StorageDeviceCount { get; init; } = ProfileField<int>.Unknown("Not evaluated.");
        public IReadOnlyList<StorageDeviceProfile> Storage { get; init; } = Array.Empty<StorageDeviceProfile>();
        public PlatformFirmwareProfile Platform { get; init; } = new();
        public OperatingSystemProfile OperatingSystem { get; init; } = new();
        public ProfileField<DeviceClassificationKind> DeviceClassification { get; init; } = ProfileField<DeviceClassificationKind>.Unknown("Not evaluated.");
        public NetworkCapabilityProfile Network { get; init; } = new();
        public PeripheralCapabilityProfile Peripherals { get; init; } = new();
    }

    /// <summary>Volatile runtime conditions. Sampled separately from hardware and never part of the fingerprint.</summary>
    public sealed class RuntimeConditionsProfile
    {
        public DateTime SampledAtUtc { get; init; }
        public ProfileField<PowerSourceKind> PowerSource { get; init; } = ProfileField<PowerSourceKind>.Unknown("Not sampled.");
        public ProfileField<int> BatteryPercent { get; init; } = ProfileField<int>.Unknown("Not sampled.");
        public ProfileField<string> ActivePowerSchemeId { get; init; } = ProfileField<string>.Unknown("Not sampled.");
        public ProfileField<string> ActivePowerModeOverlayId { get; init; } = ProfileField<string>.Unknown("Not sampled.");
        public ProfileField<long> AvailableMemoryBytes { get; init; } = ProfileField<long>.Unknown("Not sampled.");
        public ProfileField<int> MemoryLoadPercent { get; init; } = ProfileField<int>.Unknown("Not sampled.");
        /// <summary>True when the OS reports a processor frequency limit below the maximum (thermal or power throttling indicator).</summary>
        public ProfileField<bool> ProcessorFrequencyLimited { get; init; } = ProfileField<bool>.Unknown("Not sampled.");
        public ProfileField<bool> IsElevated { get; init; } = ProfileField<bool>.Unknown("Not sampled.");
        public ProfileField<bool> IsRunningAsSystem { get; init; } = ProfileField<bool>.Unknown("Not sampled.");
        public ProfileField<bool> HasActiveUserSession { get; init; } = ProfileField<bool>.Unknown("Not sampled.");
        public ProfileField<bool> HasPendingServicingReboot { get; init; } = ProfileField<bool>.Unknown("Not sampled.");
    }

    /// <summary>
    /// The read-only view Phase 2 (Adaptive Strategy Engine) consumes. It describes the device only:
    /// it is never an authorization. Every optimization still passes UniversalEligibilityEngine, SafetyKernel,
    /// HardProtectRegistry, SharedExecutionContract and the existing OS/hardware validation before execution.
    /// </summary>
    public sealed class AdaptiveDeviceProfile
    {
        public long Revision { get; init; }
        public UniversalHardwareProfile Hardware { get; init; } = new();
        public RuntimeConditionsProfile Runtime { get; init; } = new();
        /// <summary>
        /// The exact hardware snapshot this profile was normalized from. Gates that read the legacy snapshot must use this
        /// instance so hardware eligibility and the adaptive strategy decide on the same evidence. Internal: not part of
        /// the Phase 2 read-only contract.
        /// </summary>
        internal HardwareSnapshot? SourceSnapshot { get; init; }
    }

    /// <summary>Read-only Phase 2 entry point for the adaptive device profile.</summary>
    public interface IAdaptiveHardwareProfileSource
    {
        AdaptiveDeviceProfile GetCurrent(bool forceRefresh = false);
        System.Threading.Tasks.Task<AdaptiveDeviceProfile> GetCurrentAsync(bool forceRefresh = false, System.Threading.CancellationToken ct = default);
        void Invalidate();
        event Action<AdaptiveDeviceProfile>? HardwareProfileChanged;
    }

    // ── Workload requirements: a separate, declarative concept ───────────────────

    public enum AdaptiveWorkloadClass { General = 0, Gaming, Editing, Rendering }

    public enum RequirementOutcome { Met, NotMet, Indeterminate }

    /// <summary>
    /// Declarative hardware requirement for a workload class. Values are supplied by Phase 2; none are baked in here.
    /// Null members are "no requirement".
    /// </summary>
    public sealed class WorkloadHardwareRequirement
    {
        public AdaptiveWorkloadClass Workload { get; init; } = AdaptiveWorkloadClass.General;
        public int? MinimumLogicalProcessors { get; init; }
        public long? MinimumInstalledMemoryBytes { get; init; }
        public long? MinimumDedicatedVideoMemoryBytes { get; init; }
        public bool RequiresDiscreteGpu { get; init; }
        public bool RequiresSolidStateSystemVolume { get; init; }
    }

    public sealed class RequirementCheck
    {
        public string Requirement { get; init; } = string.Empty;
        public RequirementOutcome Outcome { get; init; }
        public string Explanation { get; init; } = string.Empty;
    }

    public sealed class WorkloadRequirementAssessment
    {
        public AdaptiveWorkloadClass Workload { get; init; }
        public IReadOnlyList<RequirementCheck> Checks { get; init; } = Array.Empty<RequirementCheck>();
        /// <summary>NotMet if any check is NotMet; Indeterminate if any lacks evidence; otherwise Met. Never an execution decision.</summary>
        public RequirementOutcome Overall { get; init; }
    }
}
