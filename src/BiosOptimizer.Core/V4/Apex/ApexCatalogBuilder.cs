#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.V4.Apex
{
    public sealed record ApexCatalogBuildResult(
        List<ApexCandidateDto> Candidates,
        int RawEntryCount,
        int DeduplicatedCount,
        Dictionary<string, int> MergedProfileCounts);

    /// <summary>
    /// Authoritative Unified Catalog Builder for APEX Optimization.
    /// Merges unique optimization definitions from ONLY the four existing source profiles:
    /// Normal, Pro, Ultimate, and MaximumPerformance — preserving original IDs, targets,
    /// metadata, conditions, restart flags, and rollback specs without duplicating operations.
    /// </summary>
    public sealed class ApexCatalogBuilder
    {
        public static readonly string[] SourceProfiles =
        {
            "Normal",
            "Pro",
            "Ultimate",
            "MaximumPerformance"
        };

        private static readonly Dictionary<string, int> ProfilePrecedence = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Normal"] = 1,
            ["Pro"] = 2,
            ["Ultimate"] = 3,
            ["MaximumPerformance"] = 4
        };

        public static string NormalizeProfileName(string? selectedProfile)
        {
            if (string.IsNullOrWhiteSpace(selectedProfile))
            {
                try
                {
                    var persisted = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe().SelectedOptimizationProfile;
                    if (!string.IsNullOrWhiteSpace(persisted))
                        selectedProfile = persisted;
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(selectedProfile)) return "MaximumPerformance";
            return selectedProfile.Trim().ToLowerInvariant() switch
            {
                "normal" => "Normal",
                "pro" => "Pro",
                "ultimate" => "Ultimate",
                "maximumperformance" or "maximum performance" or "maxperformance" or "max-performance" or "max performance" or "all" or "apex" => "MaximumPerformance",
                _ => "MaximumPerformance"
            };
        }

        public static string[] GetProfilesForSelection(string? selectedProfile)
        {
            string normalized = NormalizeProfileName(selectedProfile);
            return normalized switch
            {
                "Normal" => new[] { "Normal" },
                "Pro" => new[] { "Normal", "Pro" },
                "Ultimate" => new[] { "Normal", "Pro", "Ultimate" },
                _ => SourceProfiles
            };
        }

        public ApexCatalogBuildResult BuildCatalog(
            IProfileRepository? profileRepo = null,
            string? selectedProfile = null,
            bool? includeWindowsUpdateControl = null)
        {
            var repo = profileRepo ?? ApexRuntimeServices.GetProfileRepository();
            bool includeWu = includeWindowsUpdateControl ?? false;
            var canonicalMap = new Dictionary<string, ApexCandidateDto>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var profileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int rawCount = 0;
            int dedupedCount = 0;

            foreach (string profileId in GetProfilesForSelection(selectedProfile))
            {
                ProfileDef? profile = null;
                try
                {
                    profile = repo.LoadProfile(profileId);
                }
                catch
                {
                    profile = null;
                }

                if (profile?.Entries == null || profile.Entries.Count == 0)
                {
                    profileCounts[profileId] = 0;
                    continue;
                }

                profileCounts[profileId] = profile.Entries.Count;

                foreach (var entry in profile.Entries)
                {
                    rawCount++;
                    if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Target))
                    {
                        continue;
                    }

                    string actionNorm = ApexRuntimeServices.NormalizeActionName(entry.Action, entry.Target);
                    if (ApexRuntimeServices.IsPlaceholderOrFakeCatalogEntry(actionNorm, entry.Target))
                    {
                        continue;
                    }

                    // Prevent alternate wuauserv-to-Manual entry in APEX catalog; Windows Update disable lives exclusively on Dashboard Quick Optimize
                    if (entry.Id.Equals("ultimate.service.wuauserv", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string canonicalKey = ApexRuntimeServices.BuildCanonicalKey(entry.Action, entry.Target);

                    if (canonicalMap.TryGetValue(canonicalKey, out var existing))
                    {
                        dedupedCount++;

                        if (!existing.MergedFromProfiles.Contains(profileId, StringComparer.OrdinalIgnoreCase))
                            existing.MergedFromProfiles.Add(profileId);
                        if (!existing.SourceIds.Contains(entry.Id, StringComparer.OrdinalIgnoreCase))
                            existing.SourceIds.Add(entry.Id);

                        // Higher-precedence profile (e.g. MaxPerformance > Ultimate > Pro > Normal) refines target value cleanly
                        int curRank = ProfilePrecedence.GetValueOrDefault(existing.OriginProfile, 0);
                        int newRank = ProfilePrecedence.GetValueOrDefault(profileId, 0);
                        if (newRank >= curRank)
                        {
                            existing.CandidateId = seenIds.Add(entry.Id) ? entry.Id : existing.CandidateId;
                            existing.OriginProfile = profileId;
                            if (!string.IsNullOrWhiteSpace(entry.DisplayName)) existing.DisplayName = entry.DisplayName;
                            if (!string.IsNullOrWhiteSpace(entry.Description)) existing.Description = entry.Description;
                            if (entry.Value != null)
                            {
                                existing.TargetValue = entry.Value;
                                existing.TargetValueDisplay = ApexRuntimeServices.ExtractScalarString(entry.Value);
                            }
                            if (!string.IsNullOrWhiteSpace(entry.ValueType)) existing.ValueType = entry.ValueType;
                            if (!string.IsNullOrWhiteSpace(entry.Risk)) existing.Risk = entry.Risk;
                            if (!string.IsNullOrWhiteSpace(entry.Warning)) existing.Warning = entry.Warning;
                            existing.RequiresRestart = existing.RequiresRestart || InferRequiresRestart(entry);
                            if (entry.Os != null && entry.Os.Count > 0) existing.SupportedOs = new List<string>(entry.Os);
                            if (entry.Conditions != null && entry.Conditions.Count > 0) existing.Conditions = new List<ConditionDef>(entry.Conditions);
                        }
                        continue;
                    }

                    // Ensure CandidateId uniqueness if two distinct targets somehow reused a generic ID string
                    string preservedId = seenIds.Add(entry.Id) ? entry.Id : $"{profileId.ToLowerInvariant()}.{entry.Id}";
                    seenIds.Add(preservedId);

                    var opCap = BiosOptimizer.Core.V4.Backup.OptimizationBackupCapabilityResolver.Instance
                        .ResolveOperation(preservedId, actionNorm, entry.Target, entry.Category, profileHint: profileId, displayNameHint: entry.DisplayName);
                    bool supportsBackup = opCap.SupportsBackup;

                    var candidate = new ApexCandidateDto
                    {
                        CandidateId = preservedId,
                        DisplayName = entry.DisplayName,
                        Description = !string.IsNullOrWhiteSpace(entry.Description)
                            ? entry.Description
                            : (!string.IsNullOrWhiteSpace(entry.Warning)
                                ? entry.Warning
                                : $"Optimizes {entry.Target} ({profileId} profile)."),
                        Category = MapCategory(entry.Category, entry.Target),
                        OriginProfile = profileId,
                        MergedFromProfiles = new List<string> { profileId },
                        SourceIds = new List<string> { entry.Id },
                        SupportedOs = entry.Os != null ? new List<string>(entry.Os) : new List<string>(),
                        Conditions = entry.Conditions != null ? new List<ConditionDef>(entry.Conditions) : new List<ConditionDef>(),
                        CanonicalKey = canonicalKey,
                        Target = entry.Target,
                        ActionType = actionNorm,
                        TargetValue = entry.Value,
                        ValueType = entry.ValueType ?? string.Empty,
                        TargetValueDisplay = ApexRuntimeServices.ExtractScalarString(entry.Value),
                        Risk = string.IsNullOrWhiteSpace(entry.Risk) ? "Low" : entry.Risk,
                        Warning = entry.Warning ?? string.Empty,
                        RequiresRestart = InferRequiresRestart(entry),
                        RequiresAdmin = ApexRuntimeServices.RequiresAdministrativePrivilege(actionNorm, entry.Target),
                        SupportsBackup = supportsBackup,
                        VerificationMode = string.IsNullOrWhiteSpace(entry.Verification) ? "ReadBack" : entry.Verification,
                        RollbackStrategy = supportsBackup ? (string.IsNullOrWhiteSpace(entry.Rollback) ? "Snapshot" : entry.Rollback) : "Transient",
                        IsSelected = false,
                        IsEligible = false,
                        EligibilityStatus = ApexEligibilityStates.Ineligible
                    };

                    canonicalMap[canonicalKey] = candidate;
                }
            }

            if (includeWu)
            {
                const string wuId = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId;
                const string wuTarget = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU\NoAutoUpdate";
                const string wuAction = "WindowsUpdateControl";
                string wuCanonicalKey = ApexRuntimeServices.BuildCanonicalKey(wuAction, wuTarget);
                if (!canonicalMap.ContainsKey(wuCanonicalKey) && !seenIds.Contains(wuId))
                {
                    var wuCap = BiosOptimizer.Core.V4.Backup.OptimizationBackupCapabilityResolver.Instance
                        .ResolveOperation(wuId, wuAction, wuTarget, "SystemIntegrity", profileHint: "Apex", displayNameHint: "Disable Windows Automatic Updates");

                    canonicalMap[wuCanonicalKey] = new ApexCandidateDto
                    {
                        CandidateId = wuId,
                        DisplayName = "Disable Windows Automatic Updates",
                        Description = "Persistent Windows Update control",
                        Category = ApexCategory.SystemIntegrity,
                        OriginProfile = "Normal",
                        MergedFromProfiles = new List<string> { "Normal", "Pro", "Ultimate", "MaximumPerformance" },
                        SourceIds = new List<string> { wuId },
                        SupportedOs = new List<string> { "win10", "win11" },
                        Conditions = new List<ConditionDef>(),
                        CanonicalKey = wuCanonicalKey,
                        Target = wuTarget,
                        ActionType = wuAction,
                        TargetValue = 1,
                        ValueType = "REG_DWORD",
                        TargetValueDisplay = "Disabled",
                        Risk = "High",
                        Warning = "Disabling automatic Windows Updates can prevent automatic security and feature updates. You may need to check for and install updates manually.",
                        RequiresRestart = true,
                        RequiresAdmin = true,
                        SupportsBackup = wuCap.SupportsBackup,
                        VerificationMode = "ReadBack",
                        RollbackStrategy = wuCap.SupportsBackup ? "WindowsUpdateVault" : "Snapshot",
                        IsSelected = false,
                        IsEligible = false,
                        EligibilityStatus = ApexEligibilityStates.Ineligible
                    };
                }
            }

            var ordered = canonicalMap.Values
                .OrderBy(c => c.Category)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ApexCatalogBuildResult(ordered, rawCount, dedupedCount, profileCounts);
        }

        private static ApexCategory MapCategory(string? category, string? target)
        {
            string c = (category ?? string.Empty).Trim().ToLowerInvariant();
            string t = (target ?? string.Empty).Trim().ToLowerInvariant();

            if (c.Contains("cpu") || c.Contains("processor") || t.Contains("amdppm") || t.Contains("win32priorityseparation"))
                return ApexCategory.CpuScheduling;
            if (c.Contains("gpu") || c.Contains("graphics") || c.Contains("display") || t.Contains("graphicsdrivers") || t.Contains("hwschmode"))
                return ApexCategory.GpuDisplay;
            if (c.Contains("ram") || c.Contains("memory") || c.Contains("pagefile") || t.Contains("memory management"))
                return ApexCategory.MemoryCache;
            if (c.Contains("storage") || c.Contains("ntfs") || c.Contains("disk") || t.Contains("filesystem"))
                return ApexCategory.StorageIo;
            if (c.Contains("network") || c.Contains("tcp") || c.Contains("dns") || t.Contains("tcpip"))
                return ApexCategory.NetworkLatency;
            if (c.Contains("power"))
                return ApexCategory.PowerPolicy;
            if (c.Contains("input") || c.Contains("mouse") || c.Contains("keyboard"))
                return ApexCategory.InputLatency;
            if (c.Contains("service") || c.Contains("telemetry") || c.Contains("privacy") || c.Contains("startup") || c.Contains("task") || c.Contains("debloat"))
                return ApexCategory.BackgroundConvergence;

            return ApexCategory.SystemIntegrity;
        }

        private static bool InferRequiresRestart(OptimizationEntry entry)
        {
            string combined = $"{entry.Action} {entry.Target} {entry.DisplayName} {entry.Warning} {entry.Verification}";
            return combined.Contains("reboot", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("restart", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("HwSchMode", StringComparison.OrdinalIgnoreCase) ||
                   combined.Equals("SetHags", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("Pagefile", StringComparison.OrdinalIgnoreCase);
        }
    }
}
