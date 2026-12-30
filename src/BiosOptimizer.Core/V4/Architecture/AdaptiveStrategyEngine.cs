#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>Per-candidate strategy verdict.</summary>
    public enum StrategyVerdict
    {
        /// <summary>The candidate has no hardware/workload strategy rule; existing gates alone decide.</summary>
        NoHardwareDependency = 0,
        /// <summary>Every evidence-backed requirement is met. Existing eligibility and safety gates still decide.</summary>
        Recommend,
        /// <summary>At least one requirement is provably not met on this device/workload.</summary>
        Skip,
        /// <summary>Required evidence is missing or not reliable. Treated as Skip until evidence exists.</summary>
        Indeterminate
    }

    public sealed class StrategyRequirementResult
    {
        public string Requirement { get; init; } = string.Empty;
        public RequirementOutcome Outcome { get; init; }
        public string Evidence { get; init; } = string.Empty;
        /// <summary>Eligibility status applied when this requirement is NotMet.</summary>
        public OptimizationEligibilityStatus SkipStatus { get; init; } = OptimizationEligibilityStatus.INELIGIBLE;
    }

    public sealed class AdaptiveStrategyDecision
    {
        public const string CatalogValuePolicy =
            "Catalog value retained: no evidence-backed, hardware-specific alternative value exists for this candidate.";

        public string CandidateId { get; init; } = string.Empty;
        public StrategyVerdict Verdict { get; init; }
        /// <summary>Status the eligibility engine applies for Skip/Indeterminate; null for Recommend/NoHardwareDependency.</summary>
        public OptimizationEligibilityStatus? RestrictionStatus { get; init; }
        public string Explanation { get; init; } = string.Empty;
        public IReadOnlyList<StrategyRequirementResult> Requirements { get; init; } = Array.Empty<StrategyRequirementResult>();
        /// <summary>The strategy never invents values; it only decides whether the existing catalog value is justified.</summary>
        public string ValuePolicy { get; init; } = CatalogValuePolicy;
        public bool RestrictsExecution => Verdict is StrategyVerdict.Skip or StrategyVerdict.Indeterminate;
    }

    /// <summary>A strategy for one device profile revision and one workload selection. Read-only.</summary>
    public sealed class AdaptiveStrategyPlan
    {
        public long ProfileRevision { get; init; }
        public string HardwareFingerprint { get; init; } = string.Empty;
        /// <summary>Null means the "Unified" profile: no workload restriction beyond existing gates.</summary>
        public AdaptiveWorkloadClass? Workload { get; init; }
        /// <summary>The selected workload profile string the plan was built for (rules needing exact aliases use it).</summary>
        public string? WorkloadProfile { get; init; }
        public DateTime RuntimeSampledAtUtc { get; init; }
        /// <summary>Snapshot the decisions were derived from; null when evidence is missing (fail-closed plan).</summary>
        internal HardwareSnapshot? SourceSnapshot { get; init; }
        public IReadOnlyDictionary<string, AdaptiveStrategyDecision> Decisions { get; init; } =
            new Dictionary<string, AdaptiveStrategyDecision>(StringComparer.OrdinalIgnoreCase);

        public AdaptiveStrategyDecision Get(string candidateId) =>
            candidateId != null && Decisions.TryGetValue(candidateId, out var d)
                ? d
                : new AdaptiveStrategyDecision { CandidateId = candidateId ?? string.Empty, Verdict = StrategyVerdict.NoHardwareDependency };
    }

    public sealed class StrategyChangeSet
    {
        public long FromRevision { get; init; }
        public long ToRevision { get; init; }
        public AdaptiveWorkloadClass? Workload { get; init; }
        /// <summary>Only candidates whose verdict changed. Unchanged (already correctly applied) candidates are not re-proposed.</summary>
        public IReadOnlyList<string> AffectedCandidateIds { get; init; } = Array.Empty<string>();
        public AdaptiveStrategyPlan Plan { get; init; } = new();
    }

    /// <summary>
    /// Phase 2 hardware-aware adaptive strategy. Converts the Phase 1 device profile plus the selected workload into
    /// per-candidate verdicts using rules taken from requirements that already exist in the planner, the V4 eligibility
    /// engine and candidate metadata. It is restrict-only: it can turn an otherwise eligible candidate into Skip or
    /// Indeterminate, never the reverse, and it never produces new optimization values or touches the OS. Every candidate
    /// still passes UniversalEligibilityEngine, HardProtectRegistry, SafetyKernel, SharedExecutionContract and
    /// TargetExecutionCoordinator before anything executes.
    /// </summary>
    public sealed class AdaptiveStrategyEngine
    {
        private static readonly Lazy<AdaptiveStrategyEngine> _instance = new(() => new AdaptiveStrategyEngine(UniversalHardwareProfileProvider.Instance));
        public static AdaptiveStrategyEngine Instance => _instance.Value;

        private static readonly System.Threading.AsyncLocal<AdaptiveStrategyEngine?> _scopedOverride = new();

        /// <summary>
        /// Engine used by every V4 gate (eligibility, single-candidate apply, coordinated tuning). Tests may scope a
        /// simulated engine to their own async flow via <see cref="UseScopedForTests"/>; production always uses Instance.
        /// </summary>
        public static AdaptiveStrategyEngine Current => _scopedOverride.Value ?? Instance;

        internal static IDisposable UseScopedForTests(AdaptiveStrategyEngine engine)
        {
            var previous = _scopedOverride.Value;
            _scopedOverride.Value = engine;
            return new ScopeRestore(() => _scopedOverride.Value = previous);
        }

        private sealed class ScopeRestore : IDisposable
        {
            private Action? _restore;
            public ScopeRestore(Action restore) => _restore = restore;
            public void Dispose() { _restore?.Invoke(); _restore = null; }
        }

        /// <summary>Runtime conditions older than this are treated as unknown (fail closed for runtime-dependent rules).</summary>
        public static readonly TimeSpan MaxRuntimeAge = TimeSpan.FromMinutes(2);

        private const long GiB = 1024L * 1024 * 1024;

        private readonly IAdaptiveHardwareProfileSource _source;
        private readonly Func<DateTime> _clock;
        private readonly object _lock = new();
        private readonly Dictionary<string, AdaptiveStrategyPlan> _plans = new(StringComparer.Ordinal);

        /// <summary>Raised after a hardware change when a cached workload strategy has candidates whose verdict changed.</summary>
        public event Action<StrategyChangeSet>? StrategyInvalidated;

        public AdaptiveStrategyEngine(IAdaptiveHardwareProfileSource source, Func<DateTime>? clock = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _clock = clock ?? (() => DateTime.UtcNow);
            _source.HardwareProfileChanged += OnHardwareProfileChanged;
        }

        /// <summary>Candidate IDs governed by at least one strategy rule.</summary>
        public static IReadOnlyCollection<string> GovernedCandidateIds =>
            Rules.SelectMany(r => r.CandidateIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        public AdaptiveStrategyPlan GetPlan(string? workloadProfile) => GetPlanCore(MapWorkload(workloadProfile), workloadProfile);

        public AdaptiveStrategyPlan GetPlan(AdaptiveWorkloadClass? workload) => GetPlanCore(workload, workload?.ToString());

        private AdaptiveStrategyPlan GetPlanCore(AdaptiveWorkloadClass? workload, string? workloadProfile)
        {
            AdaptiveDeviceProfile profile;
            try { profile = _source.GetCurrent(); }
            catch (Exception ex) { return FailClosed(workload, $"Device profile unavailable ({ex.GetType().Name}: {ex.Message}).", workloadProfile); }
            if (profile?.Hardware == null || profile.Runtime == null)
                return FailClosed(workload, "Device profile is missing.", workloadProfile);

            // Stale runtime evidence (e.g. power source) must not authorize anything: treat it as unknown.
            bool runtimeStale = profile.Runtime.SampledAtUtc == default || _clock() - profile.Runtime.SampledAtUtc > MaxRuntimeAge;
            if (runtimeStale)
            {
                profile = new AdaptiveDeviceProfile
                {
                    Revision = profile.Revision,
                    Hardware = profile.Hardware,
                    Runtime = new RuntimeConditionsProfile { SampledAtUtc = profile.Runtime.SampledAtUtc },
                    SourceSnapshot = profile.SourceSnapshot
                };
            }

            string key = Key(workloadProfile);
            lock (_lock)
            {
                if (!runtimeStale &&
                    _plans.TryGetValue(key, out var cached) &&
                    cached.ProfileRevision == profile.Revision &&
                    string.Equals(cached.HardwareFingerprint, profile.Hardware.Fingerprint, StringComparison.Ordinal) &&
                    cached.RuntimeSampledAtUtc == profile.Runtime.SampledAtUtc &&
                    ReferenceEquals(cached.SourceSnapshot, profile.SourceSnapshot))
                {
                    return cached;
                }

                var plan = Evaluate(profile, workload, workloadProfile);
                if (!runtimeStale) _plans[key] = plan;
                return plan;
            }
        }

        private void OnHardwareProfileChanged(AdaptiveDeviceProfile profile)
        {
            var changes = new List<StrategyChangeSet>();
            lock (_lock)
            {
                foreach (var key in _plans.Keys.ToList())
                {
                    var old = _plans[key];
                    var fresh = Evaluate(profile, old.Workload, old.WorkloadProfile);
                    _plans[key] = fresh;
                    var affected = DiffVerdicts(old, fresh);
                    if (affected.Count > 0)
                        changes.Add(new StrategyChangeSet { FromRevision = old.ProfileRevision, ToRevision = fresh.ProfileRevision, Workload = old.Workload, AffectedCandidateIds = affected, Plan = fresh });
                }
            }

            foreach (var c in changes)
            {
                try { StrategyInvalidated?.Invoke(c); } catch { }
            }
        }

        internal static List<string> DiffVerdicts(AdaptiveStrategyPlan a, AdaptiveStrategyPlan b) =>
            a.Decisions.Keys.Union(b.Decisions.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(id => a.Get(id).Verdict != b.Get(id).Verdict || a.Get(id).RestrictionStatus != b.Get(id).RestrictionStatus)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Maps the planner's workload profile strings onto workload classes. "Unified"/empty → null (unrestricted).</summary>
        public static AdaptiveWorkloadClass? MapWorkload(string? workloadProfile)
        {
            string w = (workloadProfile ?? string.Empty).Trim();
            if (w.Length == 0 || w.Equals("Unified", StringComparison.OrdinalIgnoreCase)) return null;
            if (w.Equals("Gaming", StringComparison.OrdinalIgnoreCase) || w.Equals("Emulator", StringComparison.OrdinalIgnoreCase) ||
                w.Equals("CompetitiveEsports", StringComparison.OrdinalIgnoreCase) || w.Equals("StandardGaming", StringComparison.OrdinalIgnoreCase))
                return AdaptiveWorkloadClass.Gaming;
            if (w.Equals("Editing", StringComparison.OrdinalIgnoreCase) || w.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                w.Equals("Streaming", StringComparison.OrdinalIgnoreCase) || w.Equals("CreativeWorkflow", StringComparison.OrdinalIgnoreCase) ||
                w.Equals("StreamingAndCreation", StringComparison.OrdinalIgnoreCase))
                return AdaptiveWorkloadClass.Editing;
            if (w.Equals("Rendering", StringComparison.OrdinalIgnoreCase) || w.Equals("VideoAi", StringComparison.OrdinalIgnoreCase))
                return AdaptiveWorkloadClass.Rendering;
            return AdaptiveWorkloadClass.General;
        }

        // ── Pure evaluation ─────────────────────────────────────────────────

        public static AdaptiveStrategyPlan Evaluate(AdaptiveDeviceProfile profile, AdaptiveWorkloadClass? workload, string? workloadProfile = null)
        {
            workloadProfile ??= workload?.ToString();
            var ctx = new RuleContext(profile, workload, workloadProfile);
            var byId = new Dictionary<string, List<StrategyRequirementResult>>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in Rules)
            {
                List<StrategyRequirementResult> results;
                try { results = rule.Evaluate(ctx).ToList(); }
                catch (Exception ex)
                {
                    results = new List<StrategyRequirementResult>
                    {
                        new() { Requirement = rule.Name, Outcome = RequirementOutcome.Indeterminate, Evidence = $"Rule evaluation failed: {ex.Message}" }
                    };
                }

                foreach (var id in rule.CandidateIds)
                {
                    if (!byId.TryGetValue(id, out var list)) byId[id] = list = new List<StrategyRequirementResult>();
                    list.AddRange(results.Select(r => new StrategyRequirementResult
                    {
                        Requirement = $"{rule.Name}: {r.Requirement}",
                        Outcome = r.Outcome,
                        Evidence = r.Evidence,
                        SkipStatus = r.SkipStatus
                    }));
                }
            }

            var decisions = byId.ToDictionary(kv => kv.Key, kv => Decide(kv.Key, kv.Value), StringComparer.OrdinalIgnoreCase);

            // Source-confirmed regressive candidates and ownership-denied direct-apply candidates are never recommended.
            foreach (var id in decisions.Keys.ToList())
            {
                if (OptimizationConflictEngine.IsEliminatedRegressiveCandidate(id, out string eliminatedReason))
                {
                    decisions[id] = new AdaptiveStrategyDecision
                    {
                        CandidateId = id,
                        Verdict = StrategyVerdict.Skip,
                        RestrictionStatus = OptimizationEligibilityStatus.PROTECTED_BY_POLICY,
                        Requirements = decisions[id].Requirements,
                        Explanation = $"Adaptive strategy: skipped — {eliminatedReason}"
                    };
                    continue;
                }

                if (decisions[id].Verdict == StrategyVerdict.Recommend &&
                    V4DirectApplyOwnershipGate.IsDirectApplyCandidate(id) &&
                    !V4DirectApplyOwnershipGate.IsPermitted(id, out _, out _, out string ownershipReason))
                {
                    decisions[id] = new AdaptiveStrategyDecision
                    {
                        CandidateId = id,
                        Verdict = StrategyVerdict.Skip,
                        RestrictionStatus = OptimizationEligibilityStatus.INELIGIBLE,
                        Requirements = decisions[id].Requirements,
                        Explanation = $"Adaptive strategy: skipped — {ownershipReason}"
                    };
                }
            }
            return new AdaptiveStrategyPlan
            {
                ProfileRevision = profile.Revision,
                HardwareFingerprint = profile.Hardware.Fingerprint,
                Workload = workload,
                WorkloadProfile = workloadProfile,
                RuntimeSampledAtUtc = profile.Runtime.SampledAtUtc,
                SourceSnapshot = profile.SourceSnapshot,
                Decisions = decisions
            };
        }

        private static AdaptiveStrategyDecision Decide(string id, List<StrategyRequirementResult> reqs)
        {
            var notMet = reqs.FirstOrDefault(r => r.Outcome == RequirementOutcome.NotMet);
            if (notMet != null)
            {
                return new AdaptiveStrategyDecision
                {
                    CandidateId = id, Verdict = StrategyVerdict.Skip, RestrictionStatus = notMet.SkipStatus, Requirements = reqs,
                    Explanation = $"Adaptive strategy: skipped for this device/workload — {notMet.Requirement} ({notMet.Evidence})."
                };
            }

            var unknown = reqs.FirstOrDefault(r => r.Outcome == RequirementOutcome.Indeterminate);
            if (unknown != null)
            {
                return new AdaptiveStrategyDecision
                {
                    CandidateId = id, Verdict = StrategyVerdict.Indeterminate, RestrictionStatus = OptimizationEligibilityStatus.DEFERRED, Requirements = reqs,
                    Explanation = $"Adaptive strategy: deferred — insufficient hardware evidence for {unknown.Requirement} ({unknown.Evidence})."
                };
            }

            return new AdaptiveStrategyDecision
            {
                CandidateId = id, Verdict = StrategyVerdict.Recommend, Requirements = reqs,
                Explanation = "Adaptive strategy: all evidence-backed hardware, OS and workload requirements are met."
            };
        }

        /// <summary>A plan that defers every governed candidate (used when evidence is missing or inconsistent).</summary>
        internal static AdaptiveStrategyPlan FailClosedPlan(string? workloadProfile, string reason) => FailClosed(MapWorkload(workloadProfile), reason, workloadProfile);

        private static AdaptiveStrategyPlan FailClosed(AdaptiveWorkloadClass? workload, string reason, string? workloadProfile = null) => new()
        {
            WorkloadProfile = workloadProfile,
            ProfileRevision = -1,
            Workload = workload,
            Decisions = GovernedCandidateIds.ToDictionary(id => id, id => new AdaptiveStrategyDecision
            {
                CandidateId = id,
                Verdict = StrategyVerdict.Indeterminate,
                RestrictionStatus = OptimizationEligibilityStatus.DEFERRED,
                Explanation = $"Adaptive strategy: deferred — {reason}"
            }, StringComparer.OrdinalIgnoreCase)
        };

        private static string Key(string? workloadProfile)
        {
            string k = (workloadProfile ?? string.Empty).Trim().ToLowerInvariant();
            return k.Length == 0 ? "unified" : k;
        }

        // ── Rules (each cites the existing requirement it is derived from) ──

        private sealed class StrategyRule
        {
            public string Name { get; init; } = string.Empty;
            public string[] CandidateIds { get; init; } = Array.Empty<string>();
            public Func<RuleContext, IEnumerable<StrategyRequirementResult>> Evaluate { get; init; } = _ => Array.Empty<StrategyRequirementResult>();
        }

        private static readonly string[] PowerSensitiveIds =
        {
            // Same set the V4 eligibility engine gates on DC power (step 2).
            "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY", "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING", "TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC", "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
            "TUNE_CPU_INTEL_THREAD_DIRECTOR", "TUNE_CPU_AMD_3D_VCACHE", "TUNE_CPU_ENERGY_PERF_PREFERENCE", "TUNE_CPU_CORE_PARKING_DISABLE",
            "TUNE_POWER_PLAN_HIGH_PERFORMANCE", "TUNE_POWER_CORE_PARKING_UNPARK", "TUNE_POWER_PCIE_LINK_STATE",
            "TUNE_POWER_USB_SELECTIVE_SUSPEND", "TUNE_POWER_DISABLE_SLEEP_AC"
        };

        private static readonly StrategyRule[] Rules =
        {
            new()
            {
                Name = "HAGS prerequisites (UniversalEligibilityEngine: WDDM 2.7+, >=6 GB VRAM; OS build 19041+)",
                CandidateIds = new[] { "TUNE_GPU_HAGS" },
                Evaluate = c => new[]
                {
                    c.OsFeature("HardwareAcceleratedGpuScheduling"),
                    c.PrimaryGpuDriverPresent(),
                    c.PrimaryGpuWddmAtLeast(new Version(2, 7)),
                    c.PrimaryGpuVramAtLeast(6 * GiB)
                }
            },
            new()
            {
                Name = "Intel hybrid topology (UniversalEligibilityEngine: Intel P-core/E-core)",
                CandidateIds = new[] { "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY", "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING", "TUNE_CPU_INTEL_THREAD_DIRECTOR" },
                Evaluate = c => new[] { c.CpuVendor(CpuVendorKind.Intel), c.Bool("Hybrid core topology", c.Hw.Cpu.IsHybrid, true, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE) }
            },
            new()
            {
                Name = "AMD asymmetric L3 topology (UniversalEligibilityEngine: dual-CCD 3D V-Cache)",
                CandidateIds = new[] { "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK", "TUNE_CPU_AMD_3D_VCACHE" },
                Evaluate = c => new[] { c.CpuVendor(CpuVendorKind.Amd), c.Bool("Asymmetric L3 cache domains", c.Hw.Cpu.HasAsymmetricL3Cache, true, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE) }
            },
            new()
            {
                Name = "DC power gating (UniversalEligibilityEngine step 2)",
                CandidateIds = PowerSensitiveIds,
                Evaluate = c => new[] { c.OnAcPower() }
            },
            new()
            {
                Name = "Desktop-only sleep policy (planner: !IsLaptop)",
                CandidateIds = new[] { "TUNE_POWER_DISABLE_SLEEP_AC" },
                Evaluate = c => new[] { c.Bool("No system battery", c.Hw.Platform.HasSystemBattery, false, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE) }
            },
            new()
            {
                Name = "DirectX Agility / windowed VRR (UniversalEligibilityEngine: build 22621+)",
                CandidateIds = new[] { "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS" },
                Evaluate = c => new[] { c.BuildAtLeast(22621) }
            },
            new()
            {
                Name = "NVIDIA PowerMizer (planner: NVIDIA adapter, not laptop on battery)",
                CandidateIds = new[] { "TUNE_GPU_NVIDIA_POWERMIZER" },
                Evaluate = c => new[] { c.AnyGpuVendorWithDriver(GpuVendorKind.Nvidia), c.OnAcPower() }
            },
            new()
            {
                Name = "Hybrid/multi-GPU preference (planner: more than one adapter)",
                CandidateIds = new[] { "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE" },
                Evaluate = c => new[] { c.GpuCountAtLeast(2) }
            },
            new()
            {
                Name = "Variable refresh rate (candidate metadata: VRR-capable OS, WDDM 2.6+, Gaming/Emulator)",
                CandidateIds = new[] { "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL" },
                Evaluate = c => new[] { c.OsFeature("VariableRefreshRate"), c.PrimaryGpuWddmAtLeast(new Version(2, 6)), c.Workload(AdaptiveWorkloadClass.Gaming) }
            },
            new()
            {
                Name = "Flip-model VRR (OS VRR support)",
                CandidateIds = new[] { "TUNE_GPU_DXGI_FLIP_MODEL_VRR" },
                Evaluate = c => new[] { c.OsFeature("VariableRefreshRate") }
            },
            new()
            {
                Name = "CPU Sets isolation (candidate metadata: CPU Sets OS, Gaming/VideoEditing/Emulator)",
                CandidateIds = new[] { "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION" },
                Evaluate = c => new[] { c.OsFeature("CpuSets"), c.Workload(AdaptiveWorkloadClass.Gaming, AdaptiveWorkloadClass.Editing) }
            },
            new()
            {
                Name = "BypassIO verification (candidate metadata: Windows 11, NVMe driver, Gaming)",
                CandidateIds = new[] { "TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION" },
                Evaluate = c => new[] { c.OsFeature("BypassIo"), c.SystemVolumeTechnology(StorageTechnologyKind.Nvme), c.Workload(AdaptiveWorkloadClass.Gaming) }
            },
            new()
            {
                Name = "NVMe I/O alignment (candidate scope: NVMe storage)",
                CandidateIds = new[] { "TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT" },
                Evaluate = c => new[] { c.AnyStorageTechnology(StorageTechnologyKind.Nvme) }
            },
            new()
            {
                Name = "SSD prefetch policy (candidate scope: solid-state system volume)",
                CandidateIds = new[] { "TUNE_STORAGE_SSD_PREFETCH_DISABLE" },
                Evaluate = c => new[] { c.Bool("Solid-state system volume", c.SystemVolume?.IsSolidState, true, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE) }
            },
            new()
            {
                Name = "Gaming network pacing (UniversalEligibilityEngine step 5)",
                CandidateIds = new[] { "TUNE_NET_LOW_LATENCY_ACK", "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE" },
                Evaluate = c => new[] { c.Workload(AdaptiveWorkloadClass.Gaming) }
            },
            new()
            {
                Name = "Creative render disk I/O (planner: editing workloads)",
                CandidateIds = new[] { "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY" },
                Evaluate = c => new[] { c.Workload(AdaptiveWorkloadClass.Editing, AdaptiveWorkloadClass.Rendering) }
            },
            new()
            {
                Name = "Creative export cooperation (planner: Intel hybrid P/E on AC; metadata: VideoEditing, CreativeWorkflow)",
                CandidateIds = new[] { "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION" },
                Evaluate = c => new[]
                {
                    c.CpuVendor(CpuVendorKind.Intel),
                    c.Bool("Hybrid core topology", c.Hw.Cpu.IsHybrid, true, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE),
                    c.OnAcPower(),
                    c.EditingAlias()
                }
            },
            new()
            {
                Name = "Memory pressure evidence (MemoryPressureIntelligenceEngine decides the action)",
                CandidateIds = new[] { "TUNE_STANDBY_CACHE_PURGE", "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF", "TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF" },
                Evaluate = c => new[]
                {
                    c.Evidence("Installed memory", c.Hw.Memory.InstalledBytes.Status, c.Hw.Memory.InstalledBytes.Note),
                    c.Evidence("Available memory (runtime)", c.Rt.AvailableMemoryBytes.Status, c.Rt.AvailableMemoryBytes.Note),
                    c.Evidence("Memory load (runtime)", c.Rt.MemoryLoadPercent.Status, c.Rt.MemoryLoadPercent.Note)
                }
            },
            new()
            {
                Name = "Authoritative ownership policy (V4DirectApplyOwnershipGate: Normal/Pro aliases)",
                CandidateIds = new[] { "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS", "TUNE_CORE_EMULATOR_LOW_PING_TCP" },
                Evaluate = _ => Array.Empty<StrategyRequirementResult>()
            }
        };

        private sealed class RuleContext
        {
            public UniversalHardwareProfile Hw { get; }
            public RuntimeConditionsProfile Rt { get; }
            public AdaptiveWorkloadClass? WorkloadClass { get; }

            public string? RawWorkload { get; }

            public RuleContext(AdaptiveDeviceProfile p, AdaptiveWorkloadClass? w, string? raw = null)
            {
                RawWorkload = raw;
                Hw = p?.Hardware ?? new UniversalHardwareProfile();
                Rt = p?.Runtime ?? new RuntimeConditionsProfile();
                WorkloadClass = w;
            }

            private GpuCapabilityProfile? PrimaryGpu => Hw.Gpus.FirstOrDefault(g => g.IsPrimary) ?? Hw.Gpus.FirstOrDefault();
            public StorageDeviceProfile? SystemVolume => Hw.Storage.FirstOrDefault(s => s.IsSystemVolume);

            private static StrategyRequirementResult R(string name, RequirementOutcome o, string evidence, OptimizationEligibilityStatus status) =>
                new() { Requirement = name, Outcome = o, Evidence = evidence, SkipStatus = status };

            public StrategyRequirementResult Bool(string name, ProfileField<bool>? f, bool expected, OptimizationEligibilityStatus status)
            {
                if (f == null || !f.IsDetected) return R(name, RequirementOutcome.Indeterminate, f?.Note ?? "Not detected.", status);
                return R(name, f.Value == expected ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected {f.Value} via {f.Source}", status);
            }

            public StrategyRequirementResult Evidence(string name, HardwareFieldStatus status, string note) =>
                R(name, status == HardwareFieldStatus.Detected ? RequirementOutcome.Met : RequirementOutcome.Indeterminate,
                    status == HardwareFieldStatus.Detected ? "Detected" : $"{status}: {note}", OptimizationEligibilityStatus.INELIGIBLE);

            public StrategyRequirementResult CpuVendor(CpuVendorKind vendor)
            {
                var f = Hw.Cpu.Vendor;
                if (!f.IsDetected) return R($"{vendor} CPU", RequirementOutcome.Indeterminate, f.Note, OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE);
                return R($"{vendor} CPU", f.Value == vendor ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected {f.Value}", OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE);
            }

            public StrategyRequirementResult OsFeature(string feature)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_OS;
                if (Hw.OperatingSystem.Features.TryGetValue(feature, out var f) && f.IsDetected)
                    return R($"OS feature {feature}", f.Value ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Build {Hw.OperatingSystem.Build}: {f.Value}", st);
                return R($"OS feature {feature}", RequirementOutcome.Indeterminate, "Windows build/feature matrix not detected.", st);
            }

            public StrategyRequirementResult BuildAtLeast(int build)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_OS;
                if (!Hw.OperatingSystem.Build.TryGetValue(out int b)) return R($"Windows build {build}+", RequirementOutcome.Indeterminate, Hw.OperatingSystem.Build.Note, st);
                return R($"Windows build {build}+", b >= build ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected build {b}", st);
            }

            public StrategyRequirementResult PrimaryGpuDriverPresent()
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.DRIVER_REQUIREMENT_NOT_MET;
                var g = PrimaryGpu;
                if (g == null) return R("Vendor display driver", RequirementOutcome.Indeterminate, Hw.GpuCount.Note, st);
                if (g.DriverVersion.IsDetected) return R("Vendor display driver", RequirementOutcome.Met, g.DriverVersion.Value!, st);
                return R("Vendor display driver", g.DriverVersion.Status == HardwareFieldStatus.Unavailable ? RequirementOutcome.NotMet : RequirementOutcome.Indeterminate, g.DriverVersion.Note, st);
            }

            public StrategyRequirementResult PrimaryGpuWddmAtLeast(Version min)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.DRIVER_REQUIREMENT_NOT_MET;
                var g = PrimaryGpu;
                if (g == null || !g.WddmVersion.TryGetValue(out var v)) return R($"WDDM {min}+", RequirementOutcome.Indeterminate, g?.WddmVersion.Note ?? Hw.GpuCount.Note, st);
                return R($"WDDM {min}+", v >= min ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected WDDM {v}", st);
            }

            public StrategyRequirementResult PrimaryGpuVramAtLeast(long bytes)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.INELIGIBLE;
                var g = PrimaryGpu;
                if (g == null || !g.DedicatedVideoMemoryBytes.TryGetValue(out long v)) return R($"Dedicated VRAM >= {bytes / GiB} GB", RequirementOutcome.Indeterminate, g?.DedicatedVideoMemoryBytes.Note ?? Hw.GpuCount.Note, st);
                return R($"Dedicated VRAM >= {bytes / GiB} GB", v >= bytes ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected {v / (double)GiB:F1} GB", st);
            }

            public StrategyRequirementResult AnyGpuVendorWithDriver(GpuVendorKind vendor)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE;
                if (Hw.Gpus.Any(g => g.Vendor.IsDetected && g.Vendor.Value == vendor && g.DriverVersion.IsDetected))
                    return R($"{vendor} adapter with driver", RequirementOutcome.Met, "Detected", st);
                if (Hw.Gpus.Count > 0 && Hw.Gpus.All(g => g.Vendor.IsDetected && (g.Vendor.Value != vendor || g.DriverVersion.Status == HardwareFieldStatus.Unavailable)))
                    return R($"{vendor} adapter with driver", RequirementOutcome.NotMet, $"Detected adapters: {string.Join(", ", Hw.Gpus.Select(g => g.Vendor.Value))}", st);
                return R($"{vendor} adapter with driver", RequirementOutcome.Indeterminate, "Adapter vendors not fully detected.", st);
            }

            public StrategyRequirementResult GpuCountAtLeast(int n)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE;
                if (!Hw.GpuCount.TryGetValue(out int count)) return R($"{n}+ display adapters", RequirementOutcome.Indeterminate, Hw.GpuCount.Note, st);
                return R($"{n}+ display adapters", count >= n ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected {count}", st);
            }

            public StrategyRequirementResult SystemVolumeTechnology(StorageTechnologyKind tech)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE;
                var sys = SystemVolume;
                if (sys == null || !sys.Technology.TryGetValue(out var t)) return R($"{tech} system volume", RequirementOutcome.Indeterminate, sys?.Technology.Note ?? "System volume not detected.", st);
                return R($"{tech} system volume", t == tech ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Detected {t}", st);
            }

            public StrategyRequirementResult AnyStorageTechnology(StorageTechnologyKind tech)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE;
                if (Hw.Storage.Any(s => s.Technology.IsDetected && s.Technology.Value == tech))
                    return R($"{tech} storage", RequirementOutcome.Met, "Detected", st);
                if (Hw.Storage.Count > 0 && Hw.Storage.All(s => s.Technology.IsDetected))
                    return R($"{tech} storage", RequirementOutcome.NotMet, $"Detected: {string.Join(", ", Hw.Storage.Select(s => s.Technology.Value).Distinct())}", st);
                return R($"{tech} storage", RequirementOutcome.Indeterminate, "Storage technology not fully detected.", st);
            }

            public StrategyRequirementResult OnAcPower()
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.INELIGIBLE;
                var f = Rt.PowerSource;
                if (!f.IsDetected) return R("AC power", RequirementOutcome.Indeterminate, f.Note, st);
                return R("AC power", f.Value == PowerSourceKind.Ac ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Running on {f.Value}", st);
            }

            /// <summary>Exact Editing aliases accepted by the apply handler (Unified/Streaming/other profiles are rejected).</summary>
            public StrategyRequirementResult EditingAlias()
            {
                bool ok = AdaptiveConfigurationSelector.IsEditingWorkload(RawWorkload);
                return R("Editing workload (Editing / VideoEditing / CreativeWorkflow)", ok ? RequirementOutcome.Met : RequirementOutcome.NotMet,
                    $"Selected workload '{RawWorkload ?? "Unified"}'", OptimizationEligibilityStatus.INELIGIBLE);
            }

            public StrategyRequirementResult Workload(params AdaptiveWorkloadClass[] allowed)
            {
                const OptimizationEligibilityStatus st = OptimizationEligibilityStatus.INELIGIBLE;
                string name = $"Workload {string.Join("/", allowed)}";
                if (WorkloadClass == null) return R(name, RequirementOutcome.Met, "Unified profile: workload not restricted by strategy.", st);
                return R(name, allowed.Contains(WorkloadClass.Value) ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"Selected workload {WorkloadClass}", st);
            }
        }
    }

    /// <summary>A configuration value selected from an authoritative, documented profile-dependent source.</summary>
    public sealed class AdaptiveConfigurationDecision
    {
        public bool IsAvailable { get; init; }
        /// <summary>Profile key in the authoritative policy (e.g. "Gaming", "Creative", "Desktop"); null = approved default.</summary>
        public string? ProfileKey { get; init; }
        public int Value { get; init; }
        public string Source { get; init; } = string.Empty;
        public string Rationale { get; init; } = string.Empty;
        /// <summary>True when a validated workload selected a specific documented profile value.</summary>
        public bool IsWorkloadSpecific => ProfileKey != null;
    }

    /// <summary>
    /// Phase 5: selects configuration values only from existing authoritative, documented profile-dependent policies
    /// (GlobalSystemSettingRegistry). It never invents values: unknown policies or values fail closed, and workloads
    /// without a validated mapping keep the policy's approved value. Selection depends only on verified inputs (the
    /// selected workload), so identical inputs always produce identical configurations.
    /// </summary>
    public static class AdaptiveConfigurationSelector
    {
        public const string Win32PrioritySeparationTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION";

        /// <summary>
        /// Identity of the V4 Core TUNE_WIN32_PRIORITY candidate, shared by the planner (candidate metadata) and the apply
        /// handler (ownership check) so both evaluate ownership on exactly the same canonical target and category.
        /// The target is authoritatively owned by "Pro" (GlobalOptimizationRegistry + GlobalSystemSettingRegistry); the
        /// V4 Core category is not the owner, so V4 Core never writes it.
        /// </summary>
        public const string Win32PriorityV4TargetType = "KernelSetting";
        public const string Win32PriorityV4TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation";
        public const string Win32PriorityV4Category = "System Performance";

        /// <summary>
        /// Validated workload → policy profile key for Win32PrioritySeparation. Evidence: the policy's documented
        /// profile values and OptimizationCatalog CPU.QUANTUM_CREATIVE_RENDERING (0x18 for video editing and 3D rendering).
        /// Workloads not listed (Unified, Emulator, Streaming, unknown) are deliberately not remapped.
        /// </summary>
        private static readonly Dictionary<string, string> Win32PriorityProfileKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            ["General"] = "Desktop",
            ["Gaming"] = "Gaming",
            ["CompetitiveEsports"] = "Gaming",
            ["StandardGaming"] = "Gaming",
            ["Editing"] = "Creative",
            ["VideoEditing"] = "Creative",
            ["CreativeWorkflow"] = "Creative",
            ["Rendering"] = "Creative"
        };

        private sealed class PolicyScope { public SystemSettingPolicy? Policy; }
        private static readonly System.Threading.AsyncLocal<PolicyScope?> _policyOverride = new();

        /// <summary>Test-only: scopes a (possibly invalid or missing) policy to the caller's async flow.</summary>
        internal static IDisposable UsePolicyForTests(SystemSettingPolicy? policy)
        {
            var previous = _policyOverride.Value;
            _policyOverride.Value = new PolicyScope { Policy = policy };
            return new Restore(() => _policyOverride.Value = previous);
        }

        private sealed class Restore : IDisposable
        {
            private Action? _a;
            public Restore(Action a) => _a = a;
            public void Dispose() { _a?.Invoke(); _a = null; }
        }

        private static SystemSettingPolicy? ResolvePolicy()
        {
            var scoped = _policyOverride.Value;
            if (scoped != null) return scoped.Policy;
            return GlobalSystemSettingRegistry.Instance.TryGetPolicy(Win32PrioritySeparationTarget, out var p) ? p : null;
        }

        /// <summary>Returns true when the selected workload is mapped to a documented profile (fail-closed applies).</summary>
        public static bool IsWin32PriorityWorkloadMapped(string? workloadProfile) =>
            Win32PriorityProfileKeys.ContainsKey((workloadProfile ?? string.Empty).Trim());

        public static AdaptiveConfigurationDecision SelectWin32PrioritySeparation(string? workloadProfile)
        {
            string w = (workloadProfile ?? string.Empty).Trim();
            Win32PriorityProfileKeys.TryGetValue(w, out var mappedKey);

            var policy = ResolvePolicy();
            if (policy == null)
                return new AdaptiveConfigurationDecision { ProfileKey = mappedKey, Rationale = "Authoritative Win32PrioritySeparation policy is not registered." };
            if (!policy.IsProfileDependent || policy.ProfileValues == null || policy.ProfileValues.Count == 0)
                return new AdaptiveConfigurationDecision { ProfileKey = mappedKey, Rationale = "Authoritative Win32PrioritySeparation policy is not profile-dependent." };

            // Only values declared by the policy itself and parsing as a valid DWORD are ever selectable.
            var declared = new HashSet<int>();
            foreach (var pv in policy.ProfileValues.Values)
                if (TryParseDword(pv, out int dv)) declared.Add(dv);

            if (mappedKey != null)
            {
                string key = mappedKey;
                if (!policy.ProfileValues.TryGetValue(key, out var raw) || !TryParseDword(raw, out int v))
                    return new AdaptiveConfigurationDecision { ProfileKey = key, Rationale = $"Policy does not define a valid '{key}' profile value." };
                return new AdaptiveConfigurationDecision
                {
                    IsAvailable = true, ProfileKey = key, Value = v,
                    Source = $"GlobalSystemSettingRegistry:{policy.CanonicalOptimizationId}:{key}",
                    Rationale = $"Workload '{w}' uses the documented '{key}' profile (0x{v:X2}). {policy.DocumentedRationale}"
                };
            }

            if (!TryParseDword(policy.ApprovedOptimalValue, out int approved) || !declared.Contains(approved))
                return new AdaptiveConfigurationDecision { Rationale = "Policy approved value is not a declared, valid DWORD." };
            return new AdaptiveConfigurationDecision
            {
                IsAvailable = true, ProfileKey = null, Value = approved,
                Source = $"GlobalSystemSettingRegistry:{policy.CanonicalOptimizationId}:ApprovedOptimalValue",
                Rationale = $"Workload '{(w.Length == 0 ? "Unified" : w)}' has no validated profile mapping; the approved value (0x{approved:X2}) is kept."
            };
        }

        /// <summary>Editing workload aliases accepted by the strategy's Editing class for creative-export handlers.</summary>
        public static bool IsEditingWorkload(string? workloadProfile)
        {
            string w = (workloadProfile ?? string.Empty).Trim();
            return w.Equals("Editing", StringComparison.OrdinalIgnoreCase) ||
                   w.Equals("VideoEditing", StringComparison.OrdinalIgnoreCase) ||
                   w.Equals("CreativeWorkflow", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Declared policy values are decimal DWORD strings; anything else (hex, signs, overflow, text) is rejected.</summary>
        private static bool TryParseDword(string? raw, out int value)
        {
            value = 0;
            string t = (raw ?? string.Empty).Trim();
            return t.Length > 0 &&
                   int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value) &&
                   value >= 0;
        }
    }
}
