#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates
{
    /// <summary>
    /// Shared SemVer comparison, running-executable version resolution, distribution detection,
    /// and mandatory-deadline helpers for the PWF Auth update engine.
    /// </summary>
    public static class UpdateVersionHelper
    {
        public static UpdateDistributionKind DetectDistributionKind()
        {
            try
            {
                string baseDir = Path.GetFullPath(AppContext.BaseDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string integrityPath = Path.Combine(baseDir, "release_integrity.json");
                if (File.Exists(integrityPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(integrityPath));
                    if (doc.RootElement.TryGetProperty("RootRole", out var roleEl) &&
                        roleEl.ValueKind == JsonValueKind.String)
                    {
                        string role = roleEl.GetString() ?? string.Empty;
                        if (string.Equals(role, "UnifiedInstall", StringComparison.OrdinalIgnoreCase))
                            return UpdateDistributionKind.InstalledSetup;
                        if (string.Equals(role, "Standalone", StringComparison.OrdinalIgnoreCase))
                            return UpdateDistributionKind.Standalone;
                    }
                }

                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrWhiteSpace(pf) &&
                    baseDir.StartsWith(Path.GetFullPath(pf), StringComparison.OrdinalIgnoreCase))
                {
                    return UpdateDistributionKind.InstalledSetup;
                }
            }
            catch { }

            return UpdateDistributionKind.Standalone;
        }

        public static string ResolveCurrentAppVersion()
        {
            string? processPath = Environment.ProcessPath;
            string? procFileName = Path.GetFileName(processPath);
            bool isHostExe = !string.IsNullOrWhiteSpace(processPath) &&
                             !string.Equals(procFileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(procFileName, "testhost.exe", StringComparison.OrdinalIgnoreCase);

#if !EO_NOTIFIER_STANDALONE
            if (isHostExe &&
                UpdateInstallerRunner.TryReadExecutableVersion(processPath!, out _, out string diskVersion) &&
                TryParseVersion(diskVersion, out _))
            {
                return diskVersion;
            }
#else
            if (isHostExe)
            {
                try
                {
                    var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(processPath!);
                    string? rawVer = fvi.ProductVersion ?? fvi.FileVersion;
                    if (!string.IsNullOrWhiteSpace(rawVer))
                    {
                        int plus = rawVer.IndexOf('+');
                        string clean = plus > 0 ? rawVer[..plus].Trim() : rawVer.Trim();
                        if (TryParseVersion(clean, out _))
                            return clean;
                    }
                }
                catch { }
            }
#endif

            var entry = Assembly.GetEntryAssembly() ?? typeof(UpdateVersionHelper).Assembly;
            var info = entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                string noMeta = plus > 0 ? info[..plus].Trim() : info.Trim();
                if (TryParseSemVer(noMeta, out var semVer, out string? preRelease))
                {
                    if (!string.IsNullOrWhiteSpace(preRelease) &&
                        !preRelease.StartsWith("standalone", StringComparison.OrdinalIgnoreCase))
                    {
                        return noMeta;
                    }
                    return semVer.ToString(3);
                }
            }
            return entry.GetName().Version?.ToString(3) ?? "4.2.0";
        }

        public static int CompareVersions(string left, string right)
        {
            if (TryParseSemVer(left, out var lCore, out var lPre) &&
                TryParseSemVer(right, out var rCore, out var rPre))
            {
                int coreCmp = lCore.CompareTo(rCore);
                if (coreCmp != 0)
                    return coreCmp;

                bool lHasPre = !string.IsNullOrEmpty(lPre);
                bool rHasPre = !string.IsNullOrEmpty(rPre);
                if (!lHasPre && !rHasPre) return 0;
                if (!lHasPre) return 1;  // 4.3.0 > 4.3.0-beta.1
                if (!rHasPre) return -1; // 4.3.0-beta.1 < 4.3.0

                string[] lParts = lPre!.Split('.', StringSplitOptions.RemoveEmptyEntries);
                string[] rParts = rPre!.Split('.', StringSplitOptions.RemoveEmptyEntries);
                int max = Math.Max(lParts.Length, rParts.Length);
                for (int i = 0; i < max; i++)
                {
                    if (i >= lParts.Length) return -1;
                    if (i >= rParts.Length) return 1;
                    bool lNum = int.TryParse(lParts[i], out int li);
                    bool rNum = int.TryParse(rParts[i], out int ri);
                    int partCmp = (lNum && rNum)
                        ? li.CompareTo(ri)
                        : (lNum ? -1 : (rNum ? 1 : string.Compare(lParts[i], rParts[i], StringComparison.OrdinalIgnoreCase)));
                    if (partCmp != 0) return partCmp;
                }
                return 0;
            }
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryParseVersion(string? raw, out Version parsed)
            => TryParseSemVer(raw, out parsed, out _);

        public static bool TryParseSemVer(string? raw, out Version parsed, out string? preRelease)
        {
            parsed = new Version(0, 0, 0, 0);
            preRelease = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string clean = raw.Trim().TrimStart('v', 'V');
            int buildIdx = clean.IndexOf('+');
            if (buildIdx > 0) clean = clean[..buildIdx];
            int dashIdx = clean.IndexOf('-');
            if (dashIdx > 0)
            {
                preRelease = clean[(dashIdx + 1)..].Trim();
                clean = clean[..dashIdx];
            }
            if (!Version.TryParse(clean, out var v) || v == null) return false;
            parsed = new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));
            return true;
        }

        public static bool IsScheduledMandatoryReached(string? scheduledIso)
        {
            if (string.IsNullOrWhiteSpace(scheduledIso)) return false;
            return DateTimeOffset.TryParse(
                scheduledIso,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var scheduled) && DateTimeOffset.UtcNow >= scheduled;
        }

        public static bool IsValidChannel(string? channel)
            => !string.IsNullOrWhiteSpace(channel) &&
               (channel.Trim().Equals("stable", StringComparison.OrdinalIgnoreCase) ||
                channel.Trim().Equals("beta", StringComparison.OrdinalIgnoreCase) ||
                channel.Trim().Equals("alpha", StringComparison.OrdinalIgnoreCase));

        public static string NormalizeChannel(string? channel)
            => string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
    }
}
