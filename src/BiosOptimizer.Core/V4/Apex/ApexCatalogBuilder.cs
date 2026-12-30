#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Apex
{
    public sealed record ApexCatalogBuildResult(
        List<ApexCandidateDto> Candidates,
        int RawEntryCount,
        int DeduplicatedCount,
        Dictionary<string, int> MergedProfileCounts);

    /// <summary>
    /// Standalone, research-driven, hardware- and Windows-aware APEX Optimization catalog builder.
    /// Completely independent of Input Optimizer, Registry Intelligence, GPU Values, Core Optimization,
    /// Debloater, and BIOS Safe. Never merges, wraps, or duplicates legacy tiers or peer engines.
    /// Techniques grounded in Microsoft WPT, Sysinternals, Atlas, WinForge, Sophia Script, WinUtil, and Zenith.
    /// </summary>
    public sealed class ApexCatalogBuilder
    {
        public static Func<RegistryHive, string, string, (bool Handled, object? Value)>? RegistryReadHookForTests { get; set; }

        public static string NormalizeProfileName(string? selectedProfile) => "Apex";

        public static string NormalizeWorkloadFocus(string? workloadFocus)
        {
            if (string.IsNullOrWhiteSpace(workloadFocus)) return "Universal";
            return workloadFocus.Trim().ToLowerInvariant() switch
            {
                "gaming" or "game" => "Gaming",
                "videoediting" or "video editing" or "editing" or "creative" or "contentcreation" or "rendering" => "VideoEditing",
                "streaming" or "stream" or "recording" => "Streaming",
                _ => "Universal"
            };
        }

        private sealed class ApexDefinition
        {
            public string Id { get; init; } = string.Empty;
            public string Name { get; init; } = string.Empty;
            public string Description { get; init; } = string.Empty;
            public ApexCategory Category { get; init; }
            public string Hive { get; init; } = "HKLM";
            public string SubKey { get; init; } = string.Empty;
            public string ValueName { get; init; } = string.Empty;
            public RegistryValueKind ValueKind { get; init; } = RegistryValueKind.DWord;
            public string TargetValue { get; init; } = string.Empty;
            public string TargetDisplay { get; init; } = string.Empty;
            public string Risk { get; init; } = "Safe";
            public bool RequiresRestart { get; init; }
            public bool RequiresAdmin { get; init; } = true;
            public string EvidenceSource { get; init; } = string.Empty;
            public Func<(bool Eligible, string Reason)> EvaluateApplicability { get; init; } = () => (true, string.Empty);
        }

        public ApexCatalogBuildResult BuildCatalog(
            IProfileRepository? profileRepo = null,
            string? selectedProfile = null,
            bool? includeWindowsUpdateControl = null,
            string workloadFocus = "Universal")
        {
            _ = profileRepo;
            _ = selectedProfile;
            _ = includeWindowsUpdateControl;
            string focus = NormalizeWorkloadFocus(workloadFocus);

            var (envProfile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
            bool isLaptop = envProfile.Hardware.Platform.IsLaptop.TryGetValue(out bool lap) && lap;
            bool isVm = envProfile.Hardware.DeviceClassification.IsDetected &&
                        envProfile.Hardware.DeviceClassification.Value == DeviceClassificationKind.VirtualMachine;
            bool isAc = devCtx.IsOnAcPower && NativePowerMethods.IsOnAcPower();
            int winBuild = envProfile.Hardware.OperatingSystem.Build.TryGetValue(out int wb) ? wb : devCtx.BuildNumber;
            int logicalCores = envProfile.Hardware.Cpu.LogicalProcessors.TryGetValue(out int lc) ? lc : Environment.ProcessorCount;
            double ramGb = envProfile.Hardware.Memory.InstalledBytes.TryGetValue(out long rBytes)
                ? rBytes / (1024.0 * 1024.0 * 1024.0)
                : 0.0;
            bool hasSsdOrNvme = envProfile.Hardware.Storage.Any(s =>
                s.IsSolidState.IsDetected && s.IsSolidState.Value);
            string osEdition = envProfile.Hardware.OperatingSystem.Edition.TryGetValue(out string? ed) ? ed ?? "" : devCtx.EditionId ?? "";
            bool isEnterpriseOrEdu = osEdition.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
                                     osEdition.Contains("Education", StringComparison.OrdinalIgnoreCase);

            var definitions = BuildDefinitions(focus, isLaptop, isVm, isAc, winBuild, logicalCores, ramGb, hasSsdOrNvme, isEnterpriseOrEdu);
            var candidates = new List<ApexCandidateDto>(definitions.Count);
            var catCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var d in definitions)
            {
                string fullTarget = $@"{d.Hive}\{d.SubKey}\{d.ValueName}";
                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", fullTarget);

                // Strictly enforce ApexOptimization ownership — never duplicate targets owned by the 6 peer engines
                if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "ApexOptimization"))
                {
                    continue;
                }

                var (isApplicable, appReason) = d.EvaluateApplicability();
                object? liveRaw = ReadRegistryRaw(d.Hive, d.SubKey, d.ValueName);
                string currentDisplay = liveRaw?.ToString() ?? "Not Configured";
                bool alreadyOptimal = liveRaw != null && string.Equals(currentDisplay.Trim(), d.TargetValue.Trim(), StringComparison.OrdinalIgnoreCase);

                string eligStatus;
                string explanation;
                if (alreadyOptimal)
                {
                    eligStatus = ApexEligibilityStates.AlreadyOptimized;
                    explanation = $"Verified already optimal ({currentDisplay}).";
                }
                else if (!isApplicable)
                {
                    eligStatus = ApexEligibilityStates.Ineligible;
                    explanation = appReason;
                }
                else if (d.RequiresAdmin && !devCtx.IsElevated)
                {
                    eligStatus = ApexEligibilityStates.RequiresAdmin;
                    explanation = "Administrator privileges required for Apex machine-level optimization.";
                }
                else
                {
                    eligStatus = ApexEligibilityStates.Eligible;
                    explanation = appReason;
                }

                catCounts[d.Category.ToString()] = catCounts.TryGetValue(d.Category.ToString(), out int cnt) ? cnt + 1 : 1;

                candidates.Add(new ApexCandidateDto
                {
                    CandidateId = d.Id,
                    OriginProfile = "ApexOptimization",
                    DisplayName = d.Name,
                    Description = $"{d.Description} [{d.EvidenceSource}]",
                    Category = d.Category,
                    ActionType = "SetRegistryValue",
                    Target = fullTarget,
                    CanonicalKey = canTarget,
                    TargetValue = d.TargetValue,
                    TargetValueDisplay = d.TargetDisplay,
                    ValueType = d.ValueKind == RegistryValueKind.String ? "REG_SZ" : "REG_DWORD",
                    CurrentValue = currentDisplay,
                    Risk = d.Risk,
                    RequiresRestart = d.RequiresRestart,
                    RequiresAdmin = d.RequiresAdmin,
                    SupportsBackup = true,
                    VerificationMode = "LiveRegistryReadback",
                    RollbackStrategy = "V4RegistrySnapshot",
                    IsSelected = eligStatus == ApexEligibilityStates.Eligible,
                    IsEligible = eligStatus == ApexEligibilityStates.Eligible,
                    IsAlreadyOptimal = eligStatus == ApexEligibilityStates.AlreadyOptimized,
                    IsProtected = false,
                    EligibilityStatus = eligStatus,
                    ExclusionExplanation = explanation
                });
            }

            return new ApexCatalogBuildResult(candidates, candidates.Count, 0, catCounts);
        }

        private static List<ApexDefinition> BuildDefinitions(
            string focus,
            bool isLaptop,
            bool isVm,
            bool isAc,
            int winBuild,
            int logicalCores,
            double ramGb,
            bool hasSsdOrNvme,
            bool isEnterpriseOrEdu)
        {
            string workerCount = logicalCores >= 8 && ramGb >= 16.0 ? "2" : "1";

            return new List<ApexDefinition>
            {
                new()
                {
                    Id = "apex.io.ntfs_disable_last_access",
                    Name = "Disable NTFS Last Access Timestamp Writes",
                    Description = "Eliminates unnecessary metadata write I/O on every file read across SSD/NVMe volumes.",
                    Category = ApexCategory.StorageIo,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem",
                    ValueName = "NtfsDisableLastAccessUpdate",
                    TargetValue = "1",
                    TargetDisplay = "1 (Metadata Writes Disabled)",
                    Risk = "Safe",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft NTFS FSUTIL / WinForge / Atlas",
                    EvaluateApplicability = () => hasSsdOrNvme
                        ? (true, "SSD/NVMe storage detected; safe NTFS metadata write elimination.")
                        : (false, "Requires detected SSD or NVMe storage.")
                },
                new()
                {
                    Id = "apex.io.ntfs_disable_8dot3",
                    Name = "Disable Legacy 8.3 Short Filename Creation",
                    Description = "Prevents Windows from generating DOS 8.3 aliases during high-throughput asset/game I/O.",
                    Category = ApexCategory.StorageIo,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem",
                    ValueName = "NtfsDisable8dot3NameCreation",
                    TargetValue = "1",
                    TargetDisplay = "1 (8.3 Aliases Disabled)",
                    Risk = "Safe",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft WPT / Sophia Script / Atlas",
                    EvaluateApplicability = () => hasSsdOrNvme
                        ? (true, "Modern NTFS volume on SSD/NVMe eligible for 8.3 alias removal.")
                        : (false, "Skipped on rotational/unknown storage topologies.")
                },
                new()
                {
                    Id = "apex.io.ntfs_memory_usage",
                    Name = "Expand NTFS Paged Pool Lookup Cache",
                    Description = "Raises NTFS lookaside paged pool threshold (MemoryUsage=2) on systems with >=16 GB RAM.",
                    Category = ApexCategory.MemoryCache,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem",
                    ValueName = "NtfsMemoryUsage",
                    TargetValue = "2",
                    TargetDisplay = "2 (Expanded Cache)",
                    Risk = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft Windows Internals / FSUTIL MemoryUsage",
                    EvaluateApplicability = () => ramGb >= 15.5
                        ? (true, $"System RAM {ramGb:F0} GB >= 16 GB; safe to expand NTFS lookaside cache.")
                        : (false, $"Requires >= 16 GB RAM to preserve kernel paged pool headroom (detected {ramGb:F0} GB).")
                },
                new()
                {
                    Id = "apex.memory.io_page_lock_limit",
                    Name = "Expand Direct I/O Page Lock Buffer (16 MB)",
                    Description = "Increases IoPageLockLimit to 16 MB for high-bandwidth asset streaming, rendering, and recording I/O.",
                    Category = ApexCategory.MemoryCache,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                    ValueName = "IoPageLockLimit",
                    TargetValue = "16777216",
                    TargetDisplay = "16777216 (16 MB Direct I/O)",
                    Risk = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft Storage I/O Tuning / Zenith",
                    EvaluateApplicability = () => ramGb >= 15.5 && hasSsdOrNvme
                        ? (true, $"Verified {ramGb:F0} GB RAM + SSD/NVMe for expanded direct I/O lock pool.")
                        : (false, "Requires >= 16 GB RAM and SSD/NVMe storage.")
                },
                new()
                {
                    Id = "apex.kernel.critical_worker_threads",
                    Name = $"Scale Critical Kernel Worker Thread Pool (+{workerCount})",
                    Description = "Adds kernel critical-priority worker threads on multi-core CPUs to reduce DPC/IRP dispatch queuing.",
                    Category = ApexCategory.CpuScheduling,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Executive",
                    ValueName = "AdditionalCriticalWorkerThreads",
                    TargetValue = workerCount,
                    TargetDisplay = $"{workerCount} Extra Critical Worker(s)",
                    Risk = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Windows Kernel Executive / WinForge",
                    EvaluateApplicability = () => !isVm && logicalCores >= 6
                        ? (true, $"{logicalCores} logical processors detected; eligible for additional critical kernel workers.")
                        : (false, isVm ? "Skipped on virtual machine hypervisor CPU scheduler." : $"Requires >= 6 logical processors (detected {logicalCores}).")
                },
                new()
                {
                    Id = "apex.kernel.delayed_worker_threads",
                    Name = "Scale Background Kernel Worker Thread Pool (+2)",
                    Description = "Prevents background system work items from stalling time-critical executive worker queues.",
                    Category = ApexCategory.CpuScheduling,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Executive",
                    ValueName = "AdditionalDelayedWorkerThreads",
                    TargetValue = "2",
                    TargetDisplay = "2 Extra Delayed Workers",
                    Risk = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    EvidenceSource = "Windows Kernel Executive / Sophia Script",
                    EvaluateApplicability = () => !isVm && logicalCores >= 8 && ramGb >= 15.5
                        ? (true, $"{logicalCores} logical CPUs & {ramGb:F0} GB RAM verified for executive thread scaling.")
                        : (false, isVm ? "Skipped on virtual machine hypervisor." : "Requires >= 8 logical cores and >= 16 GB RAM.")
                },
                new()
                {
                    Id = "apex.audio.communications_ducking_off",
                    Name = "Disable Communications Audio Ducking Attenuation",
                    Description = "Stops Windows from automatically lowering game/editor audio volume when Discord/voice apps are active.",
                    Category = ApexCategory.SystemIntegrity,
                    Hive = "HKCU",
                    SubKey = @"Software\Microsoft\Multimedia\Audio",
                    ValueName = "UserDuckingPreference",
                    TargetValue = "3",
                    TargetDisplay = "3 (Do Nothing)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = false,
                    EvidenceSource = "WinUtil / AtlasOS / Streaming Best Practices",
                    EvaluateApplicability = () => (true, $"Applicable for {focus} audio consistency across voice & game streams.")
                },
                new()
                {
                    Id = "apex.dwm.aero_peek_off",
                    Name = "Disable DWM Aero Peek Hover Previews",
                    Description = "Removes desktop Peek compositor transparency overlays on taskbar hover.",
                    Category = ApexCategory.GpuDisplay,
                    Hive = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\DWM",
                    ValueName = "EnableAeroPeek",
                    TargetValue = "0",
                    TargetDisplay = "0 (Disabled)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = false,
                    EvidenceSource = "Microsoft DWM Compositor / optimizerDuck",
                    EvaluateApplicability = () => (true, "Reduces unnecessary Desktop Window Manager live preview renders.")
                },
                new()
                {
                    Id = "apex.shell.menu_show_delay",
                    Name = "Eliminate Shell Context Menu Delay (0 ms)",
                    Description = "Removes the default 400 ms artificial popup menu wait for instant Explorer and shell interaction.",
                    Category = ApexCategory.BackgroundConvergence,
                    Hive = "HKCU",
                    SubKey = @"Control Panel\Desktop",
                    ValueName = "MenuShowDelay",
                    ValueKind = RegistryValueKind.String,
                    TargetValue = "0",
                    TargetDisplay = "0 ms (Instant)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = false,
                    EvidenceSource = "Sophia Script / WinUtil",
                    EvaluateApplicability = () => (true, "Immediate Windows Shell responsiveness improvement.")
                },
                new()
                {
                    Id = "apex.shell.hung_app_timeout",
                    Name = "Tighten Hung Application Recovery Timeout (2000 ms)",
                    Description = "Speeds up Windows detection & desktop handoff if an unresponsive foreground window hangs.",
                    Category = ApexCategory.BackgroundConvergence,
                    Hive = "HKCU",
                    SubKey = @"Control Panel\Desktop",
                    ValueName = "HungAppTimeout",
                    ValueKind = RegistryValueKind.String,
                    TargetValue = "2000",
                    TargetDisplay = "2000 ms",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = false,
                    EvidenceSource = "Sysinternals / Windows Desktop Responsiveness",
                    EvaluateApplicability = () => isAc
                        ? (true, "AC power verified; tight hung-window recovery enabled.")
                        : (false, "Deferred on DC battery to avoid premature background timeout triggers.")
                },
                new()
                {
                    Id = "apex.shell.startup_delay_off",
                    Name = "Remove Desktop Startup Serialization Delay",
                    Description = "Sets StartupDelayInMSec=0 so authorized startup utilities initialize without the artificial Windows post-logon pause.",
                    Category = ApexCategory.BackgroundConvergence,
                    Hive = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize",
                    ValueName = "StartupDelayInMSec",
                    TargetValue = "0",
                    TargetDisplay = "0 ms (Immediate Init)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = false,
                    EvidenceSource = "Sophia Script / UnattendedWinstall",
                    EvaluateApplicability = () => hasSsdOrNvme && isAc
                        ? (true, "Fast SSD/NVMe + AC power detected; safe to remove artificial startup delay.")
                        : (false, "Preserved on battery or rotational drives to avoid boot contention.")
                },
                new()
                {
                    Id = "apex.store.disable_auto_download",
                    Name = "Prevent Unattended Microsoft Store Background Updates",
                    Description = "Stops Windows Store apps from saturating network bandwidth and disk I/O mid-game or render.",
                    Category = ApexCategory.NetworkLatency,
                    Hive = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\WindowsStore",
                    ValueName = "AutoDownload",
                    TargetValue = "2",
                    TargetDisplay = "2 (Manual Store Updates)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = true,
                    EvidenceSource = "WinUtil / Zenith / AtlasOS",
                    EvaluateApplicability = () => (true, "Eliminates unpredictable Store background network/disk spikes.")
                },
                new()
                {
                    Id = "apex.privacy.minimal_diagnostic_data",
                    Name = "Minimize Windows Diagnostic Telemetry Overhead",
                    Description = "Sets AllowTelemetry to minimal diagnostic policy supported by this Windows edition.",
                    Category = ApexCategory.SystemIntegrity,
                    Hive = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",
                    ValueName = "AllowTelemetry",
                    TargetValue = isEnterpriseOrEdu ? "0" : "1",
                    TargetDisplay = isEnterpriseOrEdu ? "0 (Security/Enterprise)" : "1 (Basic/Minimal)",
                    Risk = "Safe",
                    RequiresRestart = false,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft DataCollection Policy / WinUtil",
                    EvaluateApplicability = () => winBuild >= 14393
                        ? (true, $"Adaptive diagnostic floor ({(isEnterpriseOrEdu ? "0" : "1")}) matched to OS edition.")
                        : (false, "Requires Windows 10/11 policy support.")
                },
                new()
                {
                    Id = "apex.power.desktop_hibernate_off",
                    Name = "Disable Desktop Hibernation File (Hiberfil) Overhead",
                    Description = "Reclaims multi-gigabyte SSD space and skips hiberfil flush stalls strictly on AC Desktop PCs.",
                    Category = ApexCategory.PowerPolicy,
                    Hive = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Power",
                    ValueName = "HibernateEnabled",
                    TargetValue = "0",
                    TargetDisplay = "0 (Disabled on Desktop)",
                    Risk = "Low",
                    RequiresRestart = false,
                    RequiresAdmin = true,
                    EvidenceSource = "Microsoft PowerCfg / WinForge Desktop Rule",
                    EvaluateApplicability = () => !isLaptop && !isVm && isAc
                        ? (true, "Desktop workstation on AC power verified; laptops/hybrids excluded.")
                        : (false, isLaptop ? "Excluded on Laptop/Hybrid platforms to preserve battery hibernate/sleep." : "Excluded on VM or DC battery state.")
                }
            };
        }

        private static object? ReadRegistryRaw(string hiveName, string subKey, string valueName)
        {
            var hive = hiveName.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
                ? RegistryHive.CurrentUser
                : RegistryHive.LocalMachine;

            if (RegistryReadHookForTests != null)
            {
                var (handled, val) = RegistryReadHookForTests(hive, subKey, valueName);
                if (handled) return val;
            }

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                return key?.GetValue(valueName);
            }
            catch
            {
                return null;
            }
        }
    }
}
