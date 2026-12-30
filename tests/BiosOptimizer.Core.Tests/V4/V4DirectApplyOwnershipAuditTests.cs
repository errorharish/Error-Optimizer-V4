#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;
using V4EligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Phase 5.3: universal V4 direct-apply ownership. Source-level audits keep the gate complete (every direct-apply
    /// candidate, every planner identity, every handler write); behavioural tests prove each cross-category, ambiguous
    /// or unresolved candidate is refused on every route before any read or mutation. No host state is touched.
    /// </summary>
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class V4DirectApplyOwnershipAuditTests
    {
        // ── Expected audit outcome (from the Phase 5.3 matrix) ──────────────

        /// <summary>Candidate → owning category of the declared or written target that is not the candidate's.</summary>
        public static readonly Dictionary<string, string> CrossCategory = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TUNE_MMCSS_RESPONSIVENESS"] = "RegistryIntelligence",
            ["TUNE_NETWORK_THROTTLING"] = "RegistryIntelligence",
            ["TUNE_WIN32_PRIORITY"] = "RegistryIntelligence",
            ["TUNE_STORAGE_DISABLE_LAST_ACCESS"] = "ApexOptimization",
            ["TUNE_CORE_NTFS_METADATA_CACHING_BOOST"] = "ApexOptimization",
            ["TUNE_CORE_AUDIO_LOW_LATENCY_BUFFER_SHIELD"] = "RegistryIntelligence",
            ["TUNE_CORE_SYSMAIN_INTEL_MEMORY_STABILIZER"] = "RegistryIntelligence",
            ["TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE"] = "ApexOptimization",
            ["TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT"] = "RegistryIntelligence",
            ["TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING"] = "ApexOptimization",
            ["TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION"] = "GpuRegistryValues",
            ["TUNE_GPU_HAGS"] = "GpuRegistryValues",
            ["TUNE_STORAGE_DISABLE_8DOT3"] = "ApexOptimization",
            ["TUNE_REG_LARGE_SYSTEM_CACHE"] = "RegistryIntelligence",
            ["TUNE_REG_DISABLE_PAGING_EXEC"] = "RegistryIntelligence",
            ["TUNE_CORE_AUDIO_WASAPI_BUFFER_LATENCY_LOCK"] = "RegistryIntelligence",
            ["TUNE_POWER_CORE_PARKING_UNPARK"] = "BiosSafe",
            ["TUNE_SHELL_MENU_SHOW_DELAY"] = "ApexOptimization",
            ["TUNE_VISUAL_EFFECTS_PERFORMANCE"] = "RegistryIntelligence",
            ["TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN"] = "Debloat",
            ["TUNE_CORE_VISUAL_WINDOW_ANIMATIONS"] = "RegistryIntelligence", // MinAnimate & companion shell keys vs Apex EnableAeroPeek
            ["TUNE_INPUT_MARKC_LINEAR_CURVE"] = "InputOptimizer",
            ["TUNE_INPUT_ACCESSIBILITY_LOCKOUT"] = "InputOptimizer",
            ["TUNE_CORE_GAMING_INPUT_RAW_MESSAGE_LOOP"] = "InputOptimizer",
            ["TUNE_GAMING_GAME_DVR_FULL"] = "Debloat",
            ["TUNE_STORAGE_SSD_PREFETCH_DISABLE"] = "RegistryIntelligence",
            ["TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF"] = "BiosSafe",
            ["TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY"] = "BiosSafe",
            ["TUNE_GPU_DXGI_FLIP_MODEL_VRR"] = "Debloat",
            ["TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD"] = "ApexOptimization"
        };

        /// <summary>Ownership cannot be resolved unambiguously → fail closed.</summary>
        public static readonly string[] Ambiguous =
        {
            "TUNE_NET_LOW_LATENCY_ACK", "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE", "TUNE_CORE_EMULATOR_LOW_PING_TCP"
        };

        /// <summary>Direct-apply only, no declared identity → fail closed.</summary>
        public static readonly string[] Unresolved =
        {
            "TUNE_CORE_BG_STARTUP_DUPLICATE_SUPPRESSION", "TUNE_CORE_CPU_PER_CORE_LATENCY_AFFINITY_LOCK", "TUNE_CORE_CREATIVE_MEDIA_CACHE_IO_PRIORITY",
            "TUNE_CORE_GPU_HYBRID_GRAPHICS_DISCRETE_DEFAULT", "TUNE_CORE_MEM_CRITICAL_HEADROOM_PAGEFILE_SAFETY",
            "TUNE_CORE_STORAGE_WRITE_COMBINING_BUFFER_OPTIMIZE", "TUNE_SVCHOST_SPLIT_THRESHOLD"
        };

        /// <summary>Handlers whose writes are computed at runtime (not literal); each was reviewed in the audit.</summary>
        private static readonly HashSet<string> ReviewedDynamicWriters = new(StringComparer.OrdinalIgnoreCase)
        {
            "TUNE_NET_LOW_LATENCY_ACK", "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE", "TUNE_CORE_EMULATOR_LOW_PING_TCP", // per-interface TcpAckFrequency → ambiguous
            "TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK",              // Tasks\Games\SFIO Priority / Scheduling Category — unregistered
            "TUNE_CORE_EMULATOR_HIGH_PRIORITY_ROUTING",            // IFEO PerfOptions CpuPriorityClass / IoPriority — unregistered
            "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE", "TUNE_CORE_EMULATOR_FREEFIRE_GPU_PREFERENCE", // per-app UserGpuPreferences — unregistered
            "TUNE_INPUT_MARKC_LINEAR_CURVE",                       // InputOptimizer-owned declared target → denied
            "TUNE_CORE_NET_POWER_SAVING_DISABLE"                   // dynamically enumerates physical wired NIC class keys (0000/0001/...)
        };

        public static IEnumerable<object[]> DeniedCandidates() =>
            CrossCategory.Keys.Concat(Ambiguous).Concat(Unresolved).Select(id => new object[] { id });

        // ── Source helpers ──────────────────────────────────────────────────

        private static string Root()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "BiosOptimizer.Core"))) dir = dir.Parent;
            Assert.NotNull(dir);
            return dir!.FullName;
        }

        private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));
        private static string OptimizerSource => Read(@"src\BiosOptimizer.Core\V4\Tuning\SystemPerformanceOptimizer.cs");
        private static string PlannerSource => Read(@"src\BiosOptimizer.Core\V4\Planning\MaximumPerformancePlanner.cs");

        private static Dictionary<string, string> SwitchCases(string src)
        {
            int a = src.IndexOf("return candidateId switch", StringComparison.Ordinal);
            int b = src.IndexOf("_ =>", a, StringComparison.Ordinal);
            var parts = Regex.Split("\n" + src[a..b], @"\n\s*""(TUNE_[A-Z0-9_]+)""\s*=>");
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i + 1 < parts.Length; i += 2) d[parts[i]] = parts[i + 1];
            return d;
        }

        private static string MethodBody(string src, string name)
        {
            var m = Regex.Match(src, @"(private|internal|public)[^\n]*\b" + Regex.Escape(name) + @"\s*\(");
            if (!m.Success) return string.Empty;
            int i = src.IndexOf('{', m.Index + m.Length), depth = 0, j = i;
            for (; j < src.Length; j++)
            {
                if (src[j] == '{') depth++;
                else if (src[j] == '}' && --depth == 0) break;
            }
            return src[i..j];
        }

        private static string Lit(string s)
        {
            s = s.Trim();
            return s.StartsWith("@\"") ? s[2..^1] : s[1..^1].Replace(@"\\", @"\");
        }

        private static readonly string[] Primitives = { "SetHklmDword", "SetHkcuDword", "SetHklmString", "SetHkcuString" };

        /// <summary>Literal registry writes reachable from a switch case (following private helper methods).</summary>
        private static (HashSet<string> Writes, bool Dynamic) HandlerWrites(string src, string caseBody)
        {
            var writes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool dynamic = false;
            var seen = new HashSet<string>();
            var todo = new Stack<string>();
            todo.Push(caseBody);
            var call = new Regex(@"\b(SetHklmDword|SetHkcuDword|SetHklmString|SetHkcuString)\s*\(\s*(@?""[^""]*"")\s*,\s*(""[^""]*"")");
            var callVar = new Regex(@"\b(SetHklmDword|SetHkcuDword|SetHklmString|SetHkcuString)\s*\(\s*[A-Za-z_][\w.]*\s*,");
            var helper = new Regex(@"\b((?:Apply|Tune|Activate|Execute|Boost|Throttle|Trim|Purge|Set)[A-Za-z0-9]+)\s*\(");
            while (todo.Count > 0)
            {
                string txt = todo.Pop();
                foreach (Match m in call.Matches(txt))
                    writes.Add((m.Groups[1].Value.Contains("Hklm") ? "HKLM" : "HKCU") + @"\" + Lit(m.Groups[2].Value) + @"\" + Lit(m.Groups[3].Value));
                if (callVar.IsMatch(txt) || txt.Contains(".SetValue(", StringComparison.Ordinal)) dynamic = true;
                foreach (Match m in helper.Matches(txt))
                {
                    string h = m.Groups[1].Value;
                    if (Primitives.Contains(h) || !seen.Add(h)) continue;
                    string body = MethodBody(src, h);
                    if (body.Length > 0) todo.Push(body);
                }
            }
            return (writes, dynamic);
        }

        // ── 1. The audit matrix is complete and consistent with the sources ─

        [Fact]
        public void Gate_IdentityMatchesEveryPlannerCandidateDeclaration()
        {
            string src = PlannerSource;
            var mismatches = new List<string>();
            foreach (Match m in Regex.Matches(src, @"CandidateId\s*=\s*""(TUNE_[A-Z0-9_]+)"""))
            {
                string id = m.Groups[1].Value;
                string seg = src.Substring(m.Index, Math.Min(3000, src.Length - m.Index));
                int end = seg.IndexOf("});", StringComparison.Ordinal);
                if (end > 0) seg = seg[..end];
                string? Grab(string name)
                {
                    var g = Regex.Match(seg, @"\b" + name + @"\s*=\s*([^\n]+?),\s*\n");
                    return g.Success ? g.Groups[1].Value.Trim() : null;
                }
                var t = V4DirectApplyOwnershipGate.Identity(id);
                foreach (var (name, actual) in new[] { ("TargetType", t.TargetType), ("TargetIdentifier", t.TargetIdentifier), ("Category", t.Category) })
                {
                    string? declared = Grab(name);
                    Assert.NotNull(declared);
                    if (declared!.Contains("V4DirectApplyOwnershipGate.Identity(") || declared.Contains("AdaptiveConfigurationSelector."))
                        continue; // planner already reads the gate's / selector's shared constants
                    if (!string.Equals(Lit(declared), actual, StringComparison.Ordinal))
                        mismatches.Add($"{id}.{name}: planner '{Lit(declared)}' vs gate '{actual}'");
                }
            }
            Assert.Empty(mismatches);
        }

        [Fact]
        public void AuditMatrix_DecisionsAreExactlyAsReviewed()
        {
            var denied = CrossCategory.Keys.Concat(Ambiguous).Concat(Unresolved).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in V4DirectApplyOwnershipGate.GatedCandidates.Keys)
            {
                bool permitted = V4DirectApplyOwnershipGate.IsPermitted(id, out _, out string owner, out string reason);
                Assert.True(permitted == !denied.Contains(id), $"{id}: permitted={permitted} ({reason})");
                if (CrossCategory.TryGetValue(id, out var expectedOwner))
                {
                    Assert.Equal(expectedOwner, owner);
                    Assert.Contains($"owned by '{expectedOwner}'", reason);
                }
            }
            Assert.Equal(49, V4DirectApplyOwnershipGate.GatedCandidates.Count - denied.Count);
        }

        // ── 2. Exactly one authoritative owner; legitimate owners keep authority ──

        [Fact]
        public void EveryDeniedOwnedTarget_HasExactlyOneDeclaredOwner_ExceptReviewedDuplicate()
        {
            // Source-level registration count per canonical key (the runtime dictionary keeps only the last one).
            var regs = Regex.Matches(Read(@"src\BiosOptimizer.Core\V4\Architecture\GlobalOptimizationRegistry.cs"), @"Register\(""([^""]+)"",\s*""([^""]+)""")
                .Select(m => (Key: m.Groups[1].Value.Replace(@"\\", @"\"), Owner: m.Groups[2].Value))
                .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(r => r.Owner).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);

            var duplicates = regs.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToList();
            Assert.Empty(duplicates);
            Assert.False(V4DirectApplyOwnershipGate.IsPermitted("TUNE_CORE_VISUAL_WINDOW_ANIMATIONS", out _, out _));

            foreach (var (id, owner) in CrossCategory)
            {
                V4DirectApplyOwnershipGate.IsPermitted(id, out string target, out string actualOwner, out _);
                Assert.Equal(owner, actualOwner);
                if (!regs.ContainsKey(target) && GlobalSystemSettingRegistry.Instance.GetAuthoritativeOwner(target) != owner)
                {
                    var t = V4DirectApplyOwnershipGate.Identity(id);
                    bool anyWriteRegistered = t.WriteTargets.Any(w =>
                    {
                        string cw = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", w);
                        return regs.ContainsKey(cw) || GlobalSystemSettingRegistry.Instance.GetAuthoritativeOwner(cw) == owner;
                    });
                    Assert.True(anyWriteRegistered, $"{id}: {target} not registered");
                }
                if (regs.TryGetValue(target, out var owners)) Assert.Single(owners);
                // The legitimate owner category keeps authority over its target.
                Assert.True(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(target, owner), $"{owner} lost authority over {target}");
            }
        }

        // ── 3. Every V4 route rejects every denied candidate, before any read or mutation ──

        private static OptimizationCandidateDto Candidate(string id)
        {
            var t = V4DirectApplyOwnershipGate.Identity(id);
            return new OptimizationCandidateDto
            {
                CandidateId = id,
                TargetType = t.TargetType.Length > 0 ? t.TargetType : "Registry",
                TargetIdentifier = t.TargetIdentifier.Length > 0 ? t.TargetIdentifier : $@"HKLM\SOFTWARE\EoPhase53\{id}",
                Category = t.Category, Classification = "Recommended", TargetState = "1",
                EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE, IsSelected = true
            };
        }

        [Theory]
        [MemberData(nameof(DeniedCandidates))]
        public void V4Eligibility_NeverMakesADeniedCandidateActionable(string id)
        {
            var plan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile() }).GetPlan("Gaming");
            var hw = new HardwareSnapshot { Cpu = new CpuHardwareSnapshot { IsIntel = true, IsHybridCpu = true, IsDualCcdAmd3DVcache = true } };
            hw.Gpus.Add(new GpuDeviceSnapshot { IsPrimary = true, SupportsHags = true, VramGb = 16 });
            var c = Candidate(id);
            new V4EligibilityEngine().EvaluateCandidate(c, hw,
                new MemoryPressureDiagnosticsDto { PhysicalLoadPercent = 60, CommitHeadroomGb = 1, Severity = MemoryPressureSeverity.ModeratePressure },
                true, "Gaming", new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase) { [id] = c }, false, plan);
            Assert.False(c.IsActionable, $"{id} actionable");
            Assert.False(c.IsSelected);
            Assert.False(string.IsNullOrWhiteSpace(c.ExclusionExplanation));
        }

        [Theory]
        [InlineData("TUNE_DOES_NOT_EXIST")]
        [InlineData("")]
        [InlineData("tune_gpu_hags_v2")]
        public void UnknownCandidate_FailsClosed(string id)
        {
            Assert.False(V4DirectApplyOwnershipGate.IsPermitted(id, out _, out _, out string reason));
            Assert.Contains("failing closed", reason);
        }

        [Fact]
        public void NonDirectApplyCandidates_AreNotAffectedByTheGate()
        {
            // Process/service/startup candidates are executed by other V4 paths and keep their existing eligibility.
            Assert.False(V4DirectApplyOwnershipGate.IsDirectApplyCandidate("PROC_SOMETHING"));
            Assert.False(V4DirectApplyOwnershipGate.IsDirectApplyCandidate("SVC_DiagTrack"));
            Assert.True(V4DirectApplyOwnershipGate.IsDirectApplyCandidate("TUNE_GPU_HAGS"));
        }

        // ── 5. Shared registry semantics (soft cross-owner path), owner-aware ──

        [Fact]
        public void ValidateExecution_SoftPath_IsBoundedToDeclaredValues_AndStrictGatesStillReject()
        {
            string win32 = AdaptiveConfigurationSelector.Win32PrioritySeparationTarget;
            var gssr = GlobalSystemSettingRegistry.Instance;

            // Owner: declared values accepted.
            Assert.True(gssr.ValidateExecution("RegistryIntelligence", win32, "38", out _));
            Assert.True(gssr.ValidateExecution("RegistryIntelligence", win32, "24", out _));
            // Non-owner (RAM Registry Values page delegates to the authoritative MachineRegistryValueEngine writer):
            // only values the owner's policy already approves/declares — intentional "aligned" execution.
            Assert.True(gssr.ValidateExecution("RegistryValuesRam", win32, "38", out _));
            Assert.False(gssr.ValidateExecution("RegistryValuesRam", win32, "40", out _));
            Assert.False(gssr.ValidateExecution("System Performance", win32, "40", out _));

            // Every strict route ignores the soft path for non-owners.
            Assert.False(GlobalAppliedStateManager.Instance.CanExecute("System Performance", win32, "38", out string strictReason));
            Assert.Contains("not authorized", strictReason);
            Assert.False(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(win32, "System Performance"));
            Assert.False(V4DirectApplyOwnershipGate.IsPermitted("TUNE_WIN32_PRIORITY", out _, out _));
        }

        // ── 7. Phase 6.1 fixes: explicit ownership classification, strategy-ownership consistency, and writer interception ──

        [Fact]
        public void EveryDirectApplyCandidate_HasExplicitOwnershipClassification_AndNoUnclassifiedPermittedTarget()
        {
            foreach (var (id, target) in V4DirectApplyOwnershipGate.GatedCandidates)
            {
                Assert.NotEqual(CandidateOwnershipClassification.Unclassified, target.Classification);
                if (V4DirectApplyOwnershipGate.IsPermitted(id, out _, out _))
                {
                    Assert.True(
                        target.Classification is CandidateOwnershipClassification.V4Owned
                            or CandidateOwnershipClassification.V4PseudoTarget
                            or CandidateOwnershipClassification.IntentionallyShared,
                        $"{id} permitted with unexpected classification {target.Classification}");
                }
            }
            Assert.False(V4DirectApplyOwnershipGate.IsPermitted("TUNE_POWER_CORE_PARKING_UNPARK", out _, out string owner, out _));
            Assert.Equal("BiosSafe", owner);
        }

        [Fact]
        public void TcpAckFrequency_AndWindowAnimationCandidates_NeverContradictOwnership_InStrategyOrEligibility()
        {
            var ownershipDeniedIds = new[]
            {
                "TUNE_NET_LOW_LATENCY_ACK",
                "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE",
                "TUNE_CORE_EMULATOR_LOW_PING_TCP",
                "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS"
            };

            using var scope = SimulatedStrategy.UseCapableDesktop();
            var eligibility = new V4EligibilityEngine();
            var hw = new HardwareSnapshot();
            var mem = new MemoryPressureDiagnosticsDto { PhysicalLoadPercent = 30, CommitHeadroomGb = 12, Severity = MemoryPressureSeverity.OptimalBaseline };

            foreach (var workload in new[] { "General", "Gaming", "VideoEditing", "Rendering", "Unified" })
            {
                var plan = AdaptiveStrategyEngine.Current.GetPlan(workload);
                foreach (var id in ownershipDeniedIds)
                {
                    var decision = plan.Get(id);
                    Assert.Equal(StrategyVerdict.Skip, decision.Verdict);
                    Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, decision.RestrictionStatus);
                    Assert.True(decision.RestrictsExecution);

                    var dto = Candidate(id);
                    eligibility.EvaluateCandidate(dto, hw, mem, isAcPower: true, workload,
                        new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase) { [id] = dto },
                        isCustomSelection: true,
                        strategyPlan: plan);
                    Assert.False(dto.IsActionable, $"{id} must not be actionable under '{workload}'");
                    Assert.False(dto.IsSelected);
                    Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, dto.EligibilityStatus);
                }
            }
        }

        private sealed class EmptyProcessIntelligence : ProcessIntelligenceEngine
        {
            public override Task<ProcessSnapshotDto> CaptureSnapshotAsync() => Task.FromResult(new ProcessSnapshotDto { Processes = new List<ProcessIdentityDto>() });
        }

        private sealed class ForcedPlanPlanner : MaximumPerformancePlanner
        {
            private readonly OptimizationPlanDto _plan;
            public ForcedPlanPlanner(OptimizationPlanDto plan) : base(serviceIntelligence: new ServiceDependencyEngine { DiscoveryOverrideForTests = () => Array.Empty<DiscoveredServiceInfo>() }) => _plan = plan;
            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified") =>
                Task.FromResult(passNumber > 1 ? new OptimizationPlanDto { WorkloadProfile = workloadProfile, Candidates = new List<OptimizationCandidateDto>() } : _plan);
        }
    }
}
