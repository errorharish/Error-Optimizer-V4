#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.V4.Apex
{
    /// <summary>
    /// Standalone adaptive eligibility evaluator for Apex Optimization.
    /// Runs hardware-aware catalog construction, SafetyKernel checks, AdaptiveOptimizationScanner
    /// preflight gates, GlobalAppliedStateManager drift reconciliation, and EnginePreflightValidator.
    /// </summary>
    public sealed class ApexEligibilityEvaluator
    {
        public async Task<ApexPlanDto> GeneratePlanAsync(
            ApexExecutionOptions? options = null,
            IProfileRepository? repoOverride = null,
            IActionRegistry? registryOverride = null,
            ApexHardwareProfileDto? hardwareOverride = null)
        {
            options ??= new ApexExecutionOptions();
            var hw = hardwareOverride ?? await ApexHardwareProfiler.Instance.CaptureProfileAsync(forceRefresh: true).ConfigureAwait(false);
            string workloadFocus = ApexCatalogBuilder.NormalizeWorkloadFocus(options.WorkloadFocus);

            var built = new ApexCatalogBuilder().BuildCatalog(
                profileRepo: repoOverride,
                selectedProfile: "Apex",
                includeWindowsUpdateControl: false,
                workloadFocus: workloadFocus);

            bool isElevated = UniversalDeviceEligibilityProbe.Current.IsElevated();
            var actionRegistry = registryOverride ?? ApexRuntimeServices.GetActionRegistry();
            bool hasRegHandler = actionRegistry.GetHandler("SetRegistryValue") != null;

            var scannerInputs = built.Candidates.Select(c => new AdaptiveCandidateInput
            {
                Engine = AdaptiveScanEngineKind.ApexOptimization,
                CandidateId = c.CandidateId,
                DisplayName = c.DisplayName,
                ActionType = c.ActionType,
                RawTarget = c.Target,
                CurrentValue = c.CurrentValue,
                ProposedValue = c.TargetValue?.ToString() ?? string.Empty,
                WorkloadProfile = workloadFocus,
                RequiresAdmin = c.RequiresAdmin,
                HardwareOsCompatible = c.EligibilityStatus is not (ApexEligibilityStates.Unsupported or ApexEligibilityStates.Ineligible),
                Applicable = c.EligibilityStatus is not (ApexEligibilityStates.Unsupported or ApexEligibilityStates.Ineligible),
                CompatibilityReason = c.ExclusionExplanation
            }).ToList();

            var scanReport = AdaptiveOptimizationScanner.Instance.RunFreshPreExecutionScan(
                AdaptiveScanEngineKind.ApexOptimization,
                scannerInputs,
                callerIsElevatedOverride: isElevated);
            var scannedMap = scanReport.Candidates.ToDictionary(s => s.CandidateId, StringComparer.OrdinalIgnoreCase);

            var evaluated = new List<ApexCandidateDto>(built.Candidates.Count);
            foreach (var c in built.Candidates)
            {
                if (!hasRegHandler && c.EligibilityStatus == ApexEligibilityStates.Eligible)
                {
                    c.EligibilityStatus = ApexEligibilityStates.BlockedBySafety;
                    c.IsEligible = false;
                    c.IsSelected = false;
                    c.ExclusionExplanation = "PREFLIGHT_BLOCKED: Execution handler SetRegistryValue is not available.";
                }
                else if (!ApexSafetyValidator.Instance.ValidateCandidate(c, out string safetyReason))
                {
                    c.EligibilityStatus = ApexEligibilityStates.BlockedBySafety;
                    c.IsProtected = true;
                    c.IsEligible = false;
                    c.IsSelected = false;
                    c.ExclusionExplanation = safetyReason;
                }
                else if (scannedMap.TryGetValue(c.CandidateId, out var sc))
                {
                    if (!sc.AdaptiveValue.IsValidForExecution)
                    {
                        c.EligibilityStatus = ApexEligibilityStates.Unsupported;
                        c.IsEligible = false;
                        c.IsSelected = false;
                        c.ExclusionExplanation = sc.AdaptiveValue.Rationale;
                    }
                    else
                    {
                        c.TargetValue = sc.AdaptiveValue.SelectedValue;
                    }

                    if (sc.AppliedState is GlobalAppliedStatus.ALREADY_OPTIMAL or GlobalAppliedStatus.ALREADY_APPLIED)
                    {
                        c.IsAlreadyOptimal = true;
                        c.IsEligible = false;
                        c.IsSelected = false;
                        c.EligibilityStatus = ApexEligibilityStates.AlreadyOptimized;
                        c.ExclusionExplanation = "Verified already at adaptive optimal state.";
                    }
                }

                evaluated.Add(c);
            }

            return new ApexPlanDto
            {
                SelectedProfile = "Apex",
                WorkloadFocus = workloadFocus,
                HardwareProfile = hw,
                Candidates = evaluated,
                EligibleCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.Eligible),
                AlreadyOptimalCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized || c.IsAlreadyOptimal),
                ProtectedCount = evaluated.Count(c => c.IsProtected || c.EligibilityStatus == ApexEligibilityStates.BlockedBySafety),
                BlockedBySafetyCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.BlockedBySafety),
                UnsupportedCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.Unsupported),
                IneligibleCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.Ineligible),
                RequiresAdminCount = evaluated.Count(c => c.EligibilityStatus == ApexEligibilityStates.RequiresAdmin),
                RequiresRestartCount = evaluated.Count(c => c.RequiresRestart && c.IsEligible),
                DeduplicatedCount = built.DeduplicatedCount,
                BackupSupportedCount = evaluated.Count(c => c.SupportsBackup),
                MergedProfileCounts = new Dictionary<string, int>(built.MergedProfileCounts, StringComparer.OrdinalIgnoreCase),
                CategoryCounts = evaluated
                    .GroupBy(c => c.CategoryName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase)
            };
        }
    }
}
