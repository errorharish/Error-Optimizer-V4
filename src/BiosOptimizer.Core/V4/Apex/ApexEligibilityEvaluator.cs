#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.V4.Apex
{
    /// <summary>
    /// Authoritative Hardware-Aware Eligibility Evaluator for APEX Optimization.
    /// Merges the four profiles via ApexCatalogBuilder and evaluates every item
    /// against actual OS version/build, hardware topology, SafetyKernel, admin privileges,
    /// and live Windows state (failing closed on unknown/ambiguous states).
    /// </summary>
    public sealed class ApexEligibilityEvaluator
    {
        private readonly ApexCatalogBuilder _catalogBuilder = new();
        private readonly ConditionEvaluator _conditionEvaluator = new();

        public async Task<ApexPlanDto> GeneratePlanAsync(
            ApexExecutionOptions? options = null,
            IProfileRepository? repoOverride = null,
            IActionRegistry? registryOverride = null,
            ApexHardwareProfileDto? hardwareOverride = null)
        {
            options ??= new ApexExecutionOptions();
            bool isLiveHost = hardwareOverride == null;
            var hw = hardwareOverride ?? await ApexHardwareProfiler.Instance.CaptureProfileAsync().ConfigureAwait(false);
            var env = ApexRuntimeServices.BuildEnvironmentContext(hw, isLiveHost);
            var registry = registryOverride ?? ApexRuntimeServices.GetActionRegistry();
            var safety = ApexSafetyValidator.Instance;

            string normalizedProfile = ApexCatalogBuilder.NormalizeProfileName(options.Profile);
            var catalogResult = _catalogBuilder.BuildCatalog(repoOverride, normalizedProfile);
            var plan = new ApexPlanDto
            {
                SelectedProfile = normalizedProfile,
                WorkloadFocus = options.WorkloadFocus,
                HardwareProfile = hw,
                DeduplicatedCount = catalogResult.DeduplicatedCount,
                MergedProfileCounts = catalogResult.MergedProfileCounts
            };

            HashSet<string>? customSet = options.IsCustomSelection && options.SelectedCandidateIds != null
                ? new HashSet<string>(options.SelectedCandidateIds, StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (var candidate in catalogResult.Candidates)
            {
                EvaluateSingleCandidate(candidate, hw, env, registry, safety, isLiveHost);

                if (candidate.IsEligible && !candidate.IsProtected && !candidate.IsAlreadyOptimal)
                {
                    bool isExplicitConfirmRequired = candidate.CandidateId.Equals(
                        BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId,
                        StringComparison.OrdinalIgnoreCase);

                    candidate.IsSelected = customSet != null
                        ? customSet.Contains(candidate.CandidateId)
                        : !isExplicitConfirmRequired;
                }
                else
                {
                    candidate.IsSelected = false;
                }

                plan.Candidates.Add(candidate);
            }

            // Mutually exclusive status partition: Eligible + AlreadyOptimized + BlockedBySafety + Unsupported + RequiresAdmin + RequiresRestart + Ineligible == TotalCandidates
            plan.EligibleCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.Eligible);
            plan.AlreadyOptimalCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized);
            plan.BlockedBySafetyCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.BlockedBySafety);
            plan.ProtectedCount = plan.BlockedBySafetyCount;
            plan.UnsupportedCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.Unsupported);
            plan.RequiresAdminCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.RequiresAdmin);
            plan.RequiresRestartCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.RequiresRestart);
            plan.IneligibleCount = plan.Candidates.Count(c => c.EligibilityStatus == ApexEligibilityStates.Ineligible);
            plan.BackupSupportedCount = plan.Candidates.Count(c => c.IsEligible && c.SupportsBackup);

            foreach (var g in plan.Candidates.GroupBy(c => c.CategoryName))
            {
                plan.CategoryCounts[g.Key] = g.Count();
            }

            return plan;
        }

        private void EvaluateSingleCandidate(
            ApexCandidateDto c,
            ApexHardwareProfileDto hw,
            EnvironmentContext env,
            IActionRegistry registry,
            ApexSafetyValidator safety,
            bool isLiveHost)
        {
            c.IsEligible = false;
            c.IsAlreadyOptimal = false;
            c.IsProtected = false;
            c.IsSelected = false;

            // 1. Non-bypassable SafetyKernel & HardProtect gate
            if (!safety.ValidateCandidate(c, out string safetyReason))
            {
                c.IsProtected = true;
                c.EligibilityStatus = ApexEligibilityStates.BlockedBySafety;
                c.ExclusionExplanation = safetyReason;
                return;
            }

            // 1b. Reject evaluation-only / synthetic / hardware-mismatched targets before availability checks
            if (!ApexRuntimeServices.ValidateTargetAuthenticity(c, hw, isLiveHost, out string authReason))
            {
                c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                c.ExclusionExplanation = authReason;
                return;
            }

            var entry = ApexRuntimeServices.ToOptimizationEntry(c);
            entry.Os = c.SupportedOs;
            entry.Conditions = c.Conditions;

            // 1c. Authoritative Persistent Windows Update Control evaluation (delegates live probe/status to WindowsUpdateControlCoordinator)
            if (c.CandidateId.Equals(BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var wuStatus = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus();
                    c.CurrentValue = wuStatus.State;

                    if (!wuStatus.IsSupported)
                    {
                        c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                        c.ExclusionExplanation = wuStatus.StatusReason;
                        return;
                    }

                    if (wuStatus.IsDisabled)
                    {
                        c.IsAlreadyOptimal = true;
                        c.EligibilityStatus = ApexEligibilityStates.AlreadyOptimized;
                        c.ExclusionExplanation = "Completed — Windows Automatic Updates are disabled and persistently verified.";
                        return;
                    }

                    if (c.RequiresAdmin && !hw.IsAdministrator)
                    {
                        c.EligibilityStatus = ApexEligibilityStates.RequiresAdmin;
                        c.ExclusionExplanation = "Administrator privileges are required to disable Windows Update services, policies, and tasks.";
                        return;
                    }

                    c.IsEligible = true;
                    c.EligibilityStatus = ApexEligibilityStates.Eligible;
                    c.ExclusionExplanation = wuStatus.PartialDriftDetected
                        ? $"Persistent Windows Update control ({wuStatus.LiveStatus} — partial drift detected, re-apply to complete)."
                        : "Persistent Windows Update control (High Risk — Requires Confirmation).";
                }
                catch (Exception ex)
                {
                    c.EligibilityStatus = ApexEligibilityStates.Ineligible;
                    c.ExclusionExplanation = $"Windows Update status probe failed (fail closed): {ex.Message}";
                }
                return;
            }

            // 2. Windows 10 / 11 OS compatibility check
            if (entry.Os != null && entry.Os.Count > 0)
            {
                var hostId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
                int effBuild = hw.IsWindows11 ? (hostId.IsWindows11 ? hostId.Build : 22631) : (hostId.IsWindows10 ? hostId.Build : 19045);

                bool allowsAny = entry.Os.Any(o =>
                    o.Equals("All", StringComparison.OrdinalIgnoreCase) ||
                    o.Equals("Universal", StringComparison.OrdinalIgnoreCase) ||
                    o.Equals("Windows", StringComparison.OrdinalIgnoreCase));
                bool allowsWin10 = allowsAny || entry.Os.Any(o => o.Contains("10", StringComparison.OrdinalIgnoreCase));
                bool allowsWin11 = allowsAny || entry.Os.Any(o => o.Contains("11", StringComparison.OrdinalIgnoreCase) || o.Contains("24H2", StringComparison.OrdinalIgnoreCase) || o.Contains("25H2", StringComparison.OrdinalIgnoreCase));
                bool osMatches = hw.IsWindows11 ? allowsWin11 : allowsWin10;
                bool buildRuleMatches = allowsAny || entry.Os.Any(o =>
                    !o.Contains("Build", StringComparison.OrdinalIgnoreCase) && !o.Contains("24H2", StringComparison.OrdinalIgnoreCase) && !o.Contains("25H2", StringComparison.OrdinalIgnoreCase)
                    || BiosOptimizer.Core.Common.CanonicalSystemIdentity.IsWindowsRuleSupported(o, effBuild));
                if (!osMatches || !buildRuleMatches || (string.IsNullOrWhiteSpace(hw.OsName) && !UniversalEligibilityEngine.IsOsSupported(entry, env)))
                {
                    c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                    c.ExclusionExplanation = $"Requires {string.Join("/", entry.Os)} (detected {(hw.IsWindows11 ? "Windows 11" : "Windows 10")} Build {effBuild}).";
                    return;
                }
            }

            // 3. Profile condition checks
            if (entry.Conditions != null && entry.Conditions.Count > 0 && !_conditionEvaluator.Evaluate(entry.Conditions, env))
            {
                c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                c.ExclusionExplanation = "Hardware or environment condition requirement not met on this system.";
                return;
            }

            // 4. Hardware-specific gating
            if (!CheckHardwareCompatibility(c, hw, out string hwReason))
            {
                c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                c.ExclusionExplanation = hwReason;
                return;
            }

            // 5. Executor handler resolution check
            var handler = registry.GetHandler(entry.Action);
            if (handler == null)
            {
                c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                c.ExclusionExplanation = $"No executor registered for action '{entry.Action}'.";
                return;
            }

            // 6. Live system availability & current value probe (fail-closed on exceptions!)
            TargetState availability;
            string currentDisplay;
            try
            {
                availability = handler.CheckAvailability(entry, env);
                currentDisplay = handler.GetCurrentValueDisplay(entry) ?? string.Empty;
            }
            catch (Exception ex)
            {
                c.EligibilityStatus = ApexEligibilityStates.Ineligible;
                c.ExclusionExplanation = $"System state probe failed or ambiguous (fail closed): {ex.Message}";
                return;
            }

            c.CurrentValue = currentDisplay;

            if (availability == TargetState.Protected)
            {
                c.IsProtected = true;
                c.EligibilityStatus = ApexEligibilityStates.BlockedBySafety;
                c.ExclusionExplanation = c.Target.Contains(@"Dsh\AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase) &&
                                         BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected()
                    ? "Protected by active Windows kernel driver UCPD.sys (UCPDWIDGETS), which blocks programmatic writes to HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\\AllowNewsAndInterests."
                    : $"Protected by runtime target safety policy ('{c.Target}').";
                return;
            }

            if (availability == TargetState.RequiresAdmin)
            {
                c.EligibilityStatus = ApexEligibilityStates.RequiresAdmin;
                c.ExclusionExplanation = $"Administrator privileges are required to modify '{c.Target}'.";
                return;
            }

            if (availability == TargetState.PendingReboot)
            {
                c.EligibilityStatus = ApexEligibilityStates.RequiresRestart;
                c.ExclusionExplanation = $"A pending Windows restart must complete before modifying '{c.Target}'.";
                return;
            }

            if (availability == TargetState.Unsupported || availability == TargetState.NotApplicable)
            {
                c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                c.ExclusionExplanation = $"Operation '{c.DisplayName}' is not applicable to this system/OS.";
                return;
            }

            if (availability == TargetState.NotAvailable)
            {
                c.EligibilityStatus = ApexEligibilityStates.Ineligible;
                c.ExclusionExplanation = $"Target '{c.Target}' is missing or not installed on this Windows host.";
                return;
            }

            if (ApexRuntimeServices.IsCurrentValueOptimal(c, currentDisplay))
            {
                c.IsAlreadyOptimal = true;
                c.EligibilityStatus = ApexEligibilityStates.AlreadyOptimized;
                c.ExclusionExplanation = string.IsNullOrWhiteSpace(currentDisplay)
                    ? "Already matches target optimized state."
                    : $"Already optimal (current state: {currentDisplay}).";
                return;
            }

            // 7. Administrative privilege gate
            if (c.RequiresAdmin && !hw.IsAdministrator)
            {
                c.EligibilityStatus = ApexEligibilityStates.RequiresAdmin;
                c.ExclusionExplanation = "Requires Administrator privileges to modify HKLM/system services.";
                return;
            }

            c.IsEligible = true;
            c.EligibilityStatus = ApexEligibilityStates.Eligible;
            c.ExclusionExplanation = c.RequiresRestart
                ? "Eligible; Windows restart recommended to complete activation."
                : string.Empty;
        }

        private static bool CheckHardwareCompatibility(ApexCandidateDto c, ApexHardwareProfileDto hw, out string reason)
        {
            reason = string.Empty;
            string id = c.CandidateId;
            string name = c.DisplayName;
            string target = c.Target;

            bool needsAmd = id.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
                            target.Contains(@"\amdppm\", StringComparison.OrdinalIgnoreCase);
            bool isAmdVcache = id.Contains("vcache", StringComparison.OrdinalIgnoreCase) ||
                               id.Contains("x3d", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("3D V-Cache", StringComparison.OrdinalIgnoreCase);

            if (isAmdVcache && !hw.IsDualCcdAmd3DVcache)
            {
                reason = "Requires AMD Ryzen Dual-CCD / 3D V-Cache processor.";
                return false;
            }

            if (needsAmd && !hw.CpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Requires AMD Ryzen processor (detected: {hw.CpuName}).";
                return false;
            }

            bool needsIntelHybrid = id.Contains("thread_director", StringComparison.OrdinalIgnoreCase) ||
                                    id.Contains("intel_hybrid", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("Thread Director", StringComparison.OrdinalIgnoreCase);
            if (needsIntelHybrid && (!hw.CpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) || !hw.IsHybridCpu))
            {
                reason = "Requires Intel Hybrid Architecture CPU (P-Cores + E-Cores).";
                return false;
            }

            bool needsIntel = id.Contains("pro.cpu.intel", StringComparison.OrdinalIgnoreCase) ||
                              id.Contains("ultimate.cpu.intel", StringComparison.OrdinalIgnoreCase) ||
                              id.Contains("maxperf.cpu.intel", StringComparison.OrdinalIgnoreCase);
            if (needsIntel && !hw.CpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Requires Intel processor (detected: {hw.CpuName}).";
                return false;
            }

            bool needsHags = c.ActionType.Equals("SetHags", StringComparison.OrdinalIgnoreCase) ||
                             target.EndsWith("\\HwSchMode", StringComparison.OrdinalIgnoreCase);
            if (needsHags && !hw.SupportsHags)
            {
                reason = $"GPU hardware/WDDM driver does not support HAGS ({hw.GpuName}).";
                return false;
            }

            bool needsNvme = id.Contains("nvme", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("NVMe", StringComparison.OrdinalIgnoreCase) ||
                             id.Contains("bypassio", StringComparison.OrdinalIgnoreCase);
            if (needsNvme && !hw.HasNvmeStorage)
            {
                reason = $"Requires NVMe storage controller (detected: {hw.PrimaryDriveType}).";
                return false;
            }

            return true;
        }
    }
}
