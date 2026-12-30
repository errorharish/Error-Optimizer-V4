using System.Text.Json;
using System.Text.Json.Serialization;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.Implementations;

public class ProfileRepository : Interfaces.IProfileRepository
{
    private readonly string _profilesDirectory;

    public ProfileRepository(string profilesDirectory)
    {
        _profilesDirectory = profilesDirectory;
    }

    public static string NormalizeProfileId(string tierId)
    {
        if (string.IsNullOrWhiteSpace(tierId)) return "Normal";
        string trimmed = tierId.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("tierId", out var tProp) ||
                        doc.RootElement.TryGetProperty("TierId", out tProp) ||
                        doc.RootElement.TryGetProperty("tier", out tProp) ||
                        doc.RootElement.TryGetProperty("Tier", out tProp) ||
                        doc.RootElement.TryGetProperty("profile", out tProp) ||
                        doc.RootElement.TryGetProperty("Profile", out tProp) ||
                        doc.RootElement.TryGetProperty("profileId", out tProp) ||
                        doc.RootElement.TryGetProperty("ProfileId", out tProp) ||
                        doc.RootElement.TryGetProperty("id", out tProp) ||
                        doc.RootElement.TryGetProperty("Id", out tProp) ||
                        doc.RootElement.TryGetProperty("name", out tProp) ||
                        doc.RootElement.TryGetProperty("Name", out tProp))
                    {
                        var s = tProp.GetString();
                        if (!string.IsNullOrEmpty(s)) trimmed = s;
                    }
                }
            }
            catch { }
        }

        // If a file path was passed, isolate the file name without extension
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            try
            {
                trimmed = Path.GetFileNameWithoutExtension(trimmed);
            }
            catch { }
        }

        string compact = trimmed.Replace(" ", string.Empty, StringComparison.Ordinal)
                                .Replace("-", string.Empty, StringComparison.Ordinal)
                                .Replace("_", string.Empty, StringComparison.Ordinal)
                                .ToLowerInvariant();

        // Strip file extensions if still present
        if (compact.EndsWith(".json", StringComparison.Ordinal))
            compact = compact.Substring(0, compact.Length - 5);

        // Strip common prefixes
        if (compact.StartsWith("presets", StringComparison.Ordinal))
            compact = compact.Substring(7);
        else if (compact.StartsWith("preset", StringComparison.Ordinal))
            compact = compact.Substring(6);
        else if (compact.StartsWith("tier", StringComparison.Ordinal))
            compact = compact.Substring(4);

        // Strip common suffixes
        if (compact.EndsWith("optimization", StringComparison.Ordinal))
            compact = compact.Substring(0, compact.Length - 12);
        else if (compact.EndsWith("profile", StringComparison.Ordinal))
            compact = compact.Substring(0, compact.Length - 7);
        else if (compact.EndsWith("tier", StringComparison.Ordinal))
            compact = compact.Substring(0, compact.Length - 4);

        return compact switch
        {
            "debloat" => "Debloat",
            "biossafe" or "bios" => "BiosSafe",
            "core" or "coreoptimization" => "CoreOptimization",
            "input" or "inputoptimizer" or "inputlatency" => "InputOptimizer",
            "registry" or "registryintelligence" => "RegistryIntelligence",
            "gpu" or "gpuregistryvalues" => "GpuRegistryValues",
            "apex" or "apexoptimization" or "unified" or "" => "Apex",
            _ => trimmed
        };
    }

    private static readonly HashSet<string> CanonicalTiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Apex", "Debloat", "BiosSafe", "CoreOptimization", "InputOptimizer", "RegistryIntelligence", "GpuRegistryValues"
    };

    public static ProfileDef GetCanonicalBuiltInProfile(string tierId)
    {
        string normalized = NormalizeProfileId(tierId);
        return new ProfileDef
        {
            Id = normalized,
            DisplayName = $"{normalized} (Adaptive Engine Pending)",
            Description = $"Legacy static profile entries removed for {normalized}; awaiting Adaptive Optimization Engine.",
            TargetProcessReduction = new TargetProcessReduction { Min = 0, Max = 0 },
            ProfileOrigin = "ADAPTIVE_PENDING",
            IsBuiltInFallback = true,
            SourcePath = null,
            Entries = new List<OptimizationEntry>()
        };
    }

    public ProfileDef? LoadProfile(string tierId)
    {
        string normalized = NormalizeProfileId(tierId);

        var candidateDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(_profilesDirectory))
        {
            candidateDirs.Add(_profilesDirectory);
            candidateDirs.Add(Path.Combine(_profilesDirectory, "presets"));
        }

        string baseDir = AppContext.BaseDirectory;
        candidateDirs.Add(Path.Combine(baseDir, "profiles"));
        candidateDirs.Add(Path.Combine(baseDir, "profiles", "presets"));
        candidateDirs.Add(Path.Combine(baseDir, "..", "profiles"));
        candidateDirs.Add(Path.Combine(baseDir, "..", "profiles", "presets"));
        candidateDirs.Add(Path.Combine(baseDir, "core", "profiles"));
        candidateDirs.Add(Path.Combine(baseDir, "core", "profiles", "presets"));

        string appDomainDir = AppDomain.CurrentDomain.BaseDirectory;
        if (!string.Equals(appDomainDir, baseDir, StringComparison.OrdinalIgnoreCase))
        {
            candidateDirs.Add(Path.Combine(appDomainDir, "profiles"));
            candidateDirs.Add(Path.Combine(appDomainDir, "profiles", "presets"));
            candidateDirs.Add(Path.Combine(appDomainDir, "..", "profiles"));
            candidateDirs.Add(Path.Combine(appDomainDir, "core", "profiles"));
        }

        candidateDirs.Add(Path.Combine(Directory.GetCurrentDirectory(), "profiles"));
        candidateDirs.Add(Path.Combine(Directory.GetCurrentDirectory(), "profiles", "presets"));
        candidateDirs.Add(Path.Combine(BiosOptimizer.Core.Common.HostIsolation.LocalAppData, "ErrorOptimizer", "profiles"));
        candidateDirs.Add(Path.Combine(BiosOptimizer.Core.Common.HostIsolation.CommonAppData, "Error Optimizer", "profiles"));
        candidateDirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Error Optimizer", "profiles"));
        candidateDirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Error Optimizer", "core", "profiles"));

        string? resolvedPath = null;
        string[] fileVariants = { $"{normalized}.json", $"{normalized.ToLowerInvariant()}.json", $"{tierId}.json", $"{tierId.ToLowerInvariant()}.json" };

        foreach (var dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            foreach (var variant in fileVariants)
            {
                var testPath = Path.Combine(dir, variant);
                if (File.Exists(testPath))
                {
                    resolvedPath = testPath;
                    break;
                }
            }
            if (resolvedPath != null) break;
        }

        if (resolvedPath == null && File.Exists(tierId))
        {
            resolvedPath = tierId;
        }

        // If file exists on disk, load and validate it strictly (never silently fallback on corrupt JSON)
        if (resolvedPath != null)
        {
            try
            {
                var json = File.ReadAllText(resolvedPath);
                var profile = JsonSerializer.Deserialize<ProfileDef>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (profile == null)
                {
                    throw new InvalidOperationException($"Optimization profile file '{resolvedPath}' contains empty or invalid profile JSON.");
                }

                profile.Id = string.IsNullOrWhiteSpace(profile.Id) ? normalized : profile.Id;
                profile.DisplayName = string.IsNullOrWhiteSpace(profile.DisplayName) ? $"{normalized} Optimization" : profile.DisplayName;
                profile.Entries ??= new List<OptimizationEntry>();
                profile.ProfileOrigin = "DISK";
                profile.SourcePath = resolvedPath;
                profile.IsBuiltInFallback = false;

                foreach (var entry in profile.Entries)
                {
                    entry.SourceProfile = normalized;
                }
                return profile;
            }
            catch (JsonException jEx)
            {
                throw new InvalidOperationException($"Optimization profile '{tierId}' at '{resolvedPath}' is corrupted: {jEx.Message}", jEx);
            }
        }

        // If file does NOT exist on disk, only recognized standard tiers can use the explicit built-in fallback
        if (CanonicalTiers.Contains(normalized))
        {
            return GetCanonicalBuiltInProfile(normalized);
        }

        // Unknown or custom profile that does not exist on disk
        throw new FileNotFoundException(
            $"Optimization profile '{tierId}' (normalized as '{normalized}') was not found on disk. Candidate locations probed: {string.Join("; ", candidateDirs.Where(Directory.Exists))}");
    }

    public ProfileDef? LoadResolvedProfile(string tierId)
    {
        string normalized = NormalizeProfileId(tierId);
        var profile = LoadProfile(normalized);
        if (profile == null) return null;

        var resolvedEntries = new Dictionary<string, OptimizationEntry>();
        var resolvedProcessReductionMin = profile.TargetProcessReduction.Min;
        var resolvedProcessReductionMax = profile.TargetProcessReduction.Max;

        // Recursively load inherited profiles
        LoadAndMergeInheritedProfiles(profile, resolvedEntries, new HashSet<string> { normalized });

        // Add current profile entries, resolving conflicts
        foreach (var entry in profile.Entries)
        {
            MergeEntry(resolvedEntries, entry);
        }

        profile.Entries = resolvedEntries.Values.ToList();
        return profile;
    }

    private void LoadAndMergeInheritedProfiles(ProfileDef profile, Dictionary<string, OptimizationEntry> resolvedEntries, HashSet<string> seen)
    {
        if (profile.Extends == null) return;

        foreach (var parentId in profile.Extends)
        {
            if (seen.Contains(parentId)) continue;
            seen.Add(parentId);

            var parent = LoadProfile(parentId);
            if (parent != null)
            {
                // Recursively load this parent's parents
                LoadAndMergeInheritedProfiles(parent, resolvedEntries, seen);

                foreach (var entry in parent.Entries)
                {
                    MergeEntry(resolvedEntries, entry);
                }
            }
        }
    }

    private void MergeEntry(Dictionary<string, OptimizationEntry> resolvedEntries, OptimizationEntry entry)
    {
        // Key uniquely identifies the target of the optimization
        var key = $"{entry.Action}:{entry.Target}".ToLowerInvariant();

        if (!resolvedEntries.TryGetValue(key, out var existing))
        {
            // Create a deep copy or just add it (we'll serialize/deserialize to copy later if needed, but simple reference is okay for now since we mutate SourceProfile earlier)
            var newEntry = CloneEntry(entry);
            resolvedEntries[key] = newEntry;
        }
        else
        {
            // Conflict resolution: Child entry overrides Target/Value/Conditions but retains highest risk
            var childEntry = CloneEntry(entry);
            childEntry.Risk = GetHighestRisk(existing.Risk, entry.Risk);
            resolvedEntries[key] = childEntry;
        }
    }

    private OptimizationEntry CloneEntry(OptimizationEntry source)
    {
        var json = JsonSerializer.Serialize(source);
        var clone = JsonSerializer.Deserialize<OptimizationEntry>(json)!;
        clone.SourceProfile = source.SourceProfile;
        return clone;
    }

    private string GetHighestRisk(string risk1, string risk2)
    {
        var risks = new[] { "Low", "Medium", "High", "Critical" };
        var idx1 = Array.FindIndex(risks, r => r.Equals(risk1, StringComparison.OrdinalIgnoreCase));
        var idx2 = Array.FindIndex(risks, r => r.Equals(risk2, StringComparison.OrdinalIgnoreCase));

        if (idx1 < 0) idx1 = 0;
        if (idx2 < 0) idx2 = 0;

        return risks[Math.Max(idx1, idx2)];
    }

    public bool ValidateProfile(ProfileDef profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Id)) return false;
        if (profile.Entries == null || profile.Entries.Count == 0) return false;

        foreach (var entry in profile.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Action)) return false;
            if (string.IsNullOrWhiteSpace(entry.Target)) return false;
            
            var validRisks = new[] { "Low", "Medium", "High", "Critical" };
            if (!validRisks.Contains(entry.Risk, StringComparer.OrdinalIgnoreCase)) return false;
        }

        return true;
    }
}
