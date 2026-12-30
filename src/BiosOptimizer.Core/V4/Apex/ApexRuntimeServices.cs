#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Services;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.Core.Implementations.Tools;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Apex
{
    /// <summary>
    /// Shared dependency wiring, canonical normalization, OS/privilege helpers, and real
    /// Windows read-back verification for the rebuilt unified APEX Optimization engine.
    /// </summary>
    public static class ApexRuntimeServices
    {
        private static readonly object _sync = new();
        private static IActionRegistry? _configuredRegistry;
        private static IProfileRepository? _configuredProfileRepo;
        private static IEnvironmentDetector? _configuredEnvironmentDetector;
        private static EnvironmentContext? _cachedLiveEnvContext;
        private static DateTime _cachedLiveEnvAtUtc = DateTime.MinValue;
        private static readonly Lazy<IActionRegistry> _fallbackRegistry = new(BuildDefaultActionRegistry);

        public static void ConfigureRuntimeDependencies(IActionRegistry actionRegistry, IProfileRepository? profileRepo = null, IEnvironmentDetector? envDetector = null)
        {
            if (actionRegistry == null) throw new ArgumentNullException(nameof(actionRegistry));
            lock (_sync)
            {
                _configuredRegistry = actionRegistry;
                if (profileRepo != null) _configuredProfileRepo = profileRepo;
                if (envDetector != null)
                {
                    _configuredEnvironmentDetector = envDetector;
                    _cachedLiveEnvContext = null;
                }
            }
        }

        public static IActionRegistry GetActionRegistry()
        {
            lock (_sync)
            {
                return _configuredRegistry ?? _fallbackRegistry.Value;
            }
        }

        public static IProfileRepository GetProfileRepository()
        {
            lock (_sync)
            {
                return _configuredProfileRepo ??= new ProfileRepository(ResolveProfilesDirectory());
            }
        }

        public static string ResolveProfilesDirectory()
        {
            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "profiles"),
                Path.Combine(AppContext.BaseDirectory, "core", "profiles"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "profiles")),
                Path.Combine(Directory.GetCurrentDirectory(), "profiles")
            };

            foreach (string? root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var dir = new DirectoryInfo(root);
                for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
                {
                    candidates.Add(Path.Combine(dir.FullName, "profiles"));
                }
            }

            foreach (string dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Normal.json")))
                        return dir;
                }
                catch { }
            }

            return Path.Combine(AppContext.BaseDirectory, "profiles");
        }

        public static bool IsAdministrator()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static bool RequiresAdministrativePrivilege(string canonicalAction, string target)
        {
            string upperTarget = (target ?? string.Empty).Trim().ToUpperInvariant();
            if (canonicalAction.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase))
            {
                return upperTarget.StartsWith("HKLM\\", StringComparison.Ordinal) ||
                       upperTarget.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.Ordinal) ||
                       upperTarget.StartsWith("HKCR\\", StringComparison.Ordinal);
            }

            return canonicalAction is "SetServiceStartup" or "DisableScheduledTask" or "SetPowerPlan" or "SetPowerSetting" or "SetPagefile" or "SetCpuParking" or "SetHags" or "SetForegroundPriority";
        }

        public static string NormalizeActionName(string? actionType, string? target = null)
        {
            string raw = (actionType ?? string.Empty).Trim();
            if (raw.Equals("PowerPlanOptimization", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(target?.Trim(), "CoreParking", StringComparison.OrdinalIgnoreCase))
            {
                return "SetCpuParking";
            }

            string compact = raw.Replace("_", string.Empty, StringComparison.Ordinal)
                                .Replace("-", string.Empty, StringComparison.Ordinal)
                                .ToUpperInvariant();

            return compact switch
            {
                "SETREGISTRY" or "SETREGISTRYVALUE" => "SetRegistryValue",
                "SETSERVICE" or "SETSERVICESTARTUP" => "SetServiceStartup",
                "DISABLESCHEDULEDTASK" or "DISABLETASK" => "DisableScheduledTask",
                "DISABLESTARTUPITEM" or "DISABLESTARTUPENTRY" => "DisableStartupEntry",
                "POWERPLANOPTIMIZATION" or "SETPOWERPLAN" => "SetPowerPlan",
                "SETPOWERSETTING" or "POWERSETTING" => "SetPowerSetting",
                "SETHAGS" => "SetHags",
                "SETFOREGROUNDPRIORITY" => "SetForegroundPriority",
                "SETPAGEFILE" => "SetPagefile",
                "SETPROCESSPRIORITY" or "PROCESSTHROTTLE" => "SetProcessPriority",
                "SETCPUPARKING" => "SetCpuParking",
                _ => raw
            };
        }

        public static string BuildCanonicalKey(string? actionType, string? target)
        {
            string action = NormalizeActionName(actionType, target);
            string normalizedTarget = GlobalOptimizationRegistry.NormalizeTarget(action, target ?? string.Empty);

            if (action.Equals("SetPowerPlan", StringComparison.OrdinalIgnoreCase))
                return "SETPOWERPLAN|ACTIVE_POWER_SCHEME";

            if (action.Equals("SetHags", StringComparison.OrdinalIgnoreCase) ||
                normalizedTarget.EndsWith("\\HWSCHMODE", StringComparison.OrdinalIgnoreCase))
                return "SETHAGS|HWSCHMODE";

            if (action.Equals("SetForegroundPriority", StringComparison.OrdinalIgnoreCase) ||
                normalizedTarget.EndsWith("\\WIN32PRIORITYSEPARATION", StringComparison.OrdinalIgnoreCase))
                return "SETFOREGROUNDPRIORITY|WIN32PRIORITYSEPARATION";

            if (action.Equals("SetCpuParking", StringComparison.OrdinalIgnoreCase))
                return "SETCPUPARKING|COREPARKING";

            return $"{action.ToUpperInvariant()}|{normalizedTarget.ToUpperInvariant()}";
        }

        public static OptimizationEntry ToOptimizationEntry(ApexCandidateDto candidate)
        {
            string action = NormalizeActionName(candidate.ActionType, candidate.Target);
            string target = candidate.Target;
            object? value = candidate.TargetValue;

            if (action.Equals("SetHags", StringComparison.OrdinalIgnoreCase) &&
                !target.Equals("HwSchMode", StringComparison.OrdinalIgnoreCase))
            {
                target = "HwSchMode";
            }

            if (action.Equals("SetCpuParking", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(value?.ToString(), "Unparked", StringComparison.OrdinalIgnoreCase))
            {
                value = "100";
            }

            return new OptimizationEntry
            {
                Id = candidate.CandidateId,
                DisplayName = candidate.DisplayName,
                Description = candidate.Description,
                Category = candidate.CategoryName,
                Action = action,
                Target = target,
                Value = value,
                ValueType = string.IsNullOrWhiteSpace(candidate.ValueType) ? null : candidate.ValueType,
                Risk = candidate.Risk,
                Warning = candidate.Warning,
                Verification = candidate.VerificationMode,
                Rollback = candidate.RollbackStrategy,
                SourceProfile = "Apex"
            };
        }

        private static readonly HashSet<string> KnownSyntheticOrTypoRegistryTargets = new(StringComparer.OrdinalIgnoreCase)
        {
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePageCombining",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\EnablePageCombining",
            @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsAlignDataAllocations",
            @"HKLM\SOFTWARE\Microsoft\DirectX\UserGpuPreferences\DedicatedSegmentReservation",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\EnforceNumaProximity",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\ThirdLevelDataCache",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LowMemoryCommitThreshold",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DirtyPageThresholdPercent",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\ForegroundQuantumThreshold",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\CpuSets",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\CpuSetsDaemonIsolation",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\SplitLargeProcessorGroups",
            @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\BypassIoFlags",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\MemoryTrimPercent",
            @"HKCU\Software\Microsoft\Windows\DWM\ForceVsyncOff",
            @"HKLM\SOFTWARE\Microsoft\Windows DWM\MaxQueuedBuffers",
            @"HKLM\SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NvCplHorizontalPageFiles\PowerMizerEnable",
            @"HKLM\SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NvCplHorizontalPageFiles\PowerMizerLevel",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\KMD_EnableFeatureTesting",
            @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsEnableDirectStorageBypass",
            @"HKLM\SYSTEM\CurrentControlSet\Services\StorPort\Parameters\IdleTimeoutValue",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingCombining",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\SecondLevelDataCache",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DisableDynamicTick",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\LargeMemoryRange",
            @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\VsyncTimeoutOverride",
            @"HKCU\Software\Microsoft\DirectX\D3D12\AllowTearing",
            @"HKCU\Software\Microsoft\DirectX\D3D12\MultiThreadedSubmission",
            @"HKCU\Software\Microsoft\Direct3D\DirectFlip",
            @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Pro Audio\GPU Priority",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\PP_ThermalAutoThrottlingEnable",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\KMD_AntiLag",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\LowLatencyMode",
            @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0000\ITR"
        };

        public static bool IsAuditOrNonMutatingAction(string? actionName)
        {
            if (string.IsNullOrWhiteSpace(actionName)) return true;
            string norm = NormalizeActionName(actionName);
            return norm.StartsWith("Evaluate", StringComparison.OrdinalIgnoreCase) ||
                   norm.Equals("RepairRegistryHealth", StringComparison.OrdinalIgnoreCase) ||
                   norm.Equals("ProcessTerminate", StringComparison.OrdinalIgnoreCase);
        }

        public static bool SupportsAuthenticBackup(string? actionName)
        {
            if (string.IsNullOrWhiteSpace(actionName)) return false;
            string norm = NormalizeActionName(actionName);
            return norm is "SetRegistryValue" or "SetServiceStartup" or "DisableScheduledTask" or
                "DisableStartupEntry" or "SetPowerPlan" or "SetPowerSetting" or "SetHags" or "SetForegroundPriority" or
                "SetPagefile" or "SetCpuParking" or "SetTcpAutoTuning" or "SetCongestionControl" or
                "SetNetworkThrottling" or "SetVisualFx" or "SetGpuPerformance" or
                "SetMouseOptimization" or "SetKeyboardOptimization" or "SetSvchostSplitThreshold" or
                "OptionalFeature" or "RemoveAppxPackage" or "SetBiosSetting";
        }

        public static bool IsPlaceholderOrFakeCatalogEntry(string actionName, string target)
        {
            if (IsAuditOrNonMutatingAction(actionName)) return true;
            string cleanTarget = (target ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanTarget)) return true;

            if (actionName.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase))
            {
                if (KnownSyntheticOrTypoRegistryTargets.Contains(cleanTarget))
                    return true;

                // Malformed or synthetic Windows PowerSettings GUIDs are never valid mutating configurations
                if (TryExtractPowerSettingsGuids(cleanTarget, out string? subgroupGuid, out string? settingGuid))
                {
                    if (!Guid.TryParseExact(subgroupGuid, "D", out _) || !Guid.TryParseExact(settingGuid, "D", out _))
                        return true;

                    if (OperatingSystem.IsWindows() && !PowerSettingHasWindowsDefinition(subgroupGuid!, settingGuid!))
                        return true;
                }
            }

            return false;
        }

        public static bool ValidateTargetAuthenticity(ApexCandidateDto candidate, ApexHardwareProfileDto hw, bool isLiveHost, out string reason)
        {
            reason = string.Empty;
            string action = NormalizeActionName(candidate.ActionType, candidate.Target);
            if (IsAuditOrNonMutatingAction(action))
            {
                reason = $"Evaluation/audit-only action '{action}' performs no system optimization mutation.";
                return false;
            }

            if (action.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase))
            {
                if (KnownSyntheticOrTypoRegistryTargets.Contains(candidate.Target.Trim()))
                {
                    reason = $"Registry target '{candidate.Target}' is non-existent or unverified on Windows.";
                    return false;
                }

                if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(
                        candidate.Target,
                        ExtractScalarString(candidate.TargetValue),
                        out string regReason))
                {
                    reason = regReason;
                    return false;
                }

                if (TryExtractPowerSettingsGuids(candidate.Target, out string? subgroupGuid, out string? settingGuid))
                {
                    if (!Guid.TryParseExact(subgroupGuid, "D", out _) || !Guid.TryParseExact(settingGuid, "D", out _))
                    {
                        reason = $"Malformed Windows PowerSettings GUID in '{candidate.Target}'.";
                        return false;
                    }

                    if (isLiveHost && OperatingSystem.IsWindows() && !PowerSettingHasWindowsDefinition(subgroupGuid!, settingGuid!))
                    {
                        reason = $"PowerSettings GUID '{settingGuid}' has no Windows power-engine definition on this host.";
                        return false;
                    }
                }

                if (isLiveHost && OperatingSystem.IsWindows() && IsDisplayClassVendorMismatch(candidate, out string adapterReason))
                {
                    reason = adapterReason;
                    return false;
                }
            }

            return true;
        }

        private static bool TryExtractPowerSettingsGuids(string target, out string? subgroupGuid, out string? settingGuid)
        {
            subgroupGuid = null;
            settingGuid = null;
            const string marker = @"\Control\Power\PowerSettings\";
            int idx = target.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            string rem = target[(idx + marker.Length)..];
            var parts = rem.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;
            subgroupGuid = parts[0].Trim();
            settingGuid = parts[1].Trim();
            return true;
        }

        private static bool PowerSettingHasWindowsDefinition(string subgroupGuid, string settingGuid)
        {
            if (!OperatingSystem.IsWindows()) return true;
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\{subgroupGuid}\{settingGuid}", false);
                if (key == null) return false;
                string? friendly = key.GetValue("FriendlyName")?.ToString();
                string? desc = key.GetValue("Description")?.ToString();
                return !string.IsNullOrWhiteSpace(friendly) || !string.IsNullOrWhiteSpace(desc);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsDisplayClassVendorMismatch(ApexCandidateDto c, out string reason)
        {
            reason = string.Empty;
            const string classMarker = @"\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\";
            int idx = c.Target.IndexOf(classMarker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            string rem = c.Target[(idx + classMarker.Length)..];
            string subIndex = rem.Split('\\')[0];
            if (string.IsNullOrWhiteSpace(subIndex)) return false;

            bool wantsNvidia = c.CandidateId.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
                               c.DisplayName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                               (c.Conditions?.Any(cond => cond.Type.Equals("HasNvidiaGpu", StringComparison.OrdinalIgnoreCase)) ?? false);
            bool wantsAmd = c.CandidateId.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
                            c.DisplayName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                            c.DisplayName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                            (c.Conditions?.Any(cond => cond.Type.Equals("HasAmdGpu", StringComparison.OrdinalIgnoreCase)) ?? false);

            if (!wantsNvidia && !wantsAmd) return false;

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var adapterKey = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{subIndex}", false);
                if (adapterKey == null)
                {
                    reason = $"Display class index '\\{subIndex}' does not exist.";
                    return true;
                }

                string desc = adapterKey.GetValue("DriverDesc")?.ToString() ?? string.Empty;
                string devId = adapterKey.GetValue("MatchingDeviceId")?.ToString() ?? string.Empty;
                if (wantsNvidia && !desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && !devId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Display adapter subkey '\\{subIndex}' is '{desc}', not an NVIDIA GPU adapter.";
                    return true;
                }
                if (wantsAmd && !desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) && !desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase) && !devId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Display adapter subkey '\\{subIndex}' is '{desc}', not an AMD Radeon GPU adapter.";
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static EnvironmentContext BuildEnvironmentContext(ApexHardwareProfileDto hw, bool isLiveHost = false)
        {
            long ramBytes = (long)(hw.TotalRamGb * 1024.0 * 1024.0 * 1024.0);
            long vramBytes = (long)(hw.VramGb * 1024.0 * 1024.0 * 1024.0);
            string majorBuild = string.IsNullOrWhiteSpace(hw.OsBuild)
                ? Environment.OSVersion.Version.Build.ToString()
                : hw.OsBuild.Trim().Split('.')[0];

            string storageKind = hw.HasNvmeStorage
                ? "NVMe"
                : (hw.PrimaryDriveType.Contains("HDD", StringComparison.OrdinalIgnoreCase) ? "HDD" : "SSD");

            EnvironmentContext? liveEnv = null;
            if (isLiveHost)
            {
                lock (_sync)
                {
                    if (_configuredEnvironmentDetector != null &&
                        (_cachedLiveEnvContext == null || (DateTime.UtcNow - _cachedLiveEnvAtUtc).TotalSeconds > 10))
                    {
                        try
                        {
                            _cachedLiveEnvContext = _configuredEnvironmentDetector.Detect();
                            _cachedLiveEnvAtUtc = DateTime.UtcNow;
                        }
                        catch { }
                    }
                    liveEnv = _cachedLiveEnvContext;
                }
            }

            var gpus = new List<GpuInfo>();
            if (liveEnv?.Gpus != null && liveEnv.Gpus.Count > 0)
            {
                gpus.AddRange(liveEnv.Gpus);
            }
            else if (!string.IsNullOrWhiteSpace(hw.GpuName))
            {
                string vendor = hw.GpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA" :
                                (hw.GpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || hw.GpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) ? "AMD" :
                                hw.GpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "Unknown";
                gpus.Add(new GpuInfo { Name = hw.GpuName, Vendor = vendor, VramBytes = vramBytes, IsPrimary = true });
            }

            bool hasBattery = liveEnv?.HasBattery ?? !hw.IsOnAcPower;
            bool isLaptop = liveEnv?.IsLaptop ?? (!hw.IsOnAcPower || hw.GpuName.Contains("Laptop", StringComparison.OrdinalIgnoreCase));
            bool isDesktop = liveEnv?.IsDesktop ?? !isLaptop;

            var ctx = new EnvironmentContext
            {
                WindowsBuild = majorBuild,
                IsWindows10 = !hw.IsWindows11,
                IsWindows11 = hw.IsWindows11,
                HasBattery = hasBattery,
                IsLaptop = isLaptop,
                IsDesktop = isDesktop,
                IsDomainJoined = liveEnv?.IsDomainJoined ?? false,
                HasPrinter = liveEnv?.HasPrinter ?? DeviceState.Unavailable,
                HasBluetooth = liveEnv?.HasBluetooth ?? DeviceState.Unavailable,
                HasTouchscreen = liveEnv?.HasTouchscreen ?? DeviceState.Unavailable,
                HasCamera = liveEnv?.HasCamera ?? DeviceState.Unavailable,
                BitLockerActive = liveEnv?.BitLockerActive ?? false,
                BitLockerSupported = liveEnv?.BitLockerSupported ?? false,
                PhysicalCoreCount = hw.PhysicalCores,
                LogicalCoreCount = hw.LogicalProcessors,
                CpuName = hw.CpuName,
                GpuName = hw.GpuName,
                Gpus = gpus,
                VramBytes = vramBytes,
                RamSizeGb = (long)Math.Round(hw.TotalRamGb),
                RamSizeBytes = ramBytes,
                StorageType = storageKind,
                Workloads = liveEnv?.Workloads != null ? new List<InstalledWorkload>(liveEnv.Workloads) : new List<InstalledWorkload>(),
                MachineProfile = new MachineProfile
                {
                    MachineType = isLaptop ? "Laptop" : "Desktop",
                    IsOnBattery = !hw.IsOnAcPower
                },
                HardwareProfile = new PerformanceHardwareProfile
                {
                    GPU = hw.GpuName,
                    CPUName = hw.CpuName,
                    PhysicalCores = hw.PhysicalCores,
                    LogicalProcessors = hw.LogicalProcessors,
                    VRAM = vramBytes,
                    StorageType = storageKind,
                    IsSSD = hw.HasNvmeStorage || !string.Equals(storageKind, "HDD", StringComparison.OrdinalIgnoreCase),
                    IsLaptop = isLaptop,
                    BatteryPresent = hasBattery,
                    HagsSupported = hw.SupportsHags
                }
            };
            return ctx;
        }

        public static bool DoesBatchHaveRealBackupTransactions(string batchId)
        {
            try
            {
                var txs = BackupManager.Instance.GetAllTransactions();
                if (txs.Any(t =>
                    (string.Equals(t.ParentTransactionId, batchId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(t.TransactionId, batchId, StringComparison.OrdinalIgnoreCase)) &&
                    t.CanRollback &&
                    !string.Equals(t.OperationType, "BatchContainer", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch { }

            try
            {
                var v4Records = new BiosOptimizer.Core.V4.Rollback.V4RollbackEngine().GetTransactions(batchId);
                if (v4Records.Count > 0) return true;
            }
            catch { }

            return false;
        }

        public static bool IsCurrentValueOptimal(ApexCandidateDto candidate, string? currentDisplay)
        {
            if (string.IsNullOrWhiteSpace(currentDisplay)) return false;

            string current = currentDisplay.Trim();
            string action = NormalizeActionName(candidate.ActionType, candidate.Target);
            if (action.Equals("DisableStartupEntry", StringComparison.OrdinalIgnoreCase))
            {
                return current.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                       current.Equals("Not Found", StringComparison.OrdinalIgnoreCase);
            }

            if (action.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase))
            {
                string tgtSvc = (!string.IsNullOrWhiteSpace(candidate.TargetValueDisplay)
                    ? candidate.TargetValueDisplay.Trim()
                    : ExtractScalarString(candidate.TargetValue).Trim());
                // Disabled is already stricter than Manual — never re-enable a disabled service back to Manual
                if (tgtSvc.Equals("Manual", StringComparison.OrdinalIgnoreCase) &&
                    current.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (current.Contains("not set", StringComparison.OrdinalIgnoreCase) ||
                current.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                current.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                current.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string target = !string.IsNullOrWhiteSpace(candidate.TargetValueDisplay)
                ? candidate.TargetValueDisplay.Trim()
                : ExtractScalarString(candidate.TargetValue).Trim();

            if (string.IsNullOrWhiteSpace(target)) return false;

            if (action.Equals("SetPowerPlan", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Contains(target, StringComparison.OrdinalIgnoreCase)) return true;
                // App-owned AI Max Performance plan already satisfies a stock Ultimate/High Performance target.
                if (current.Contains(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                {
                    string? targetPlanGuid =
                        target.Contains(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                        target.Contains("Ultimate", StringComparison.OrdinalIgnoreCase)
                            ? BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.UltimatePerformanceGuid
                        : target.Contains(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                          target.Contains("HighPerformance", StringComparison.OrdinalIgnoreCase) ||
                          target.Contains("High Performance", StringComparison.OrdinalIgnoreCase)
                            ? BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.HighPerformanceGuid
                        : null;
                    if (BiosOptimizer.Core.ActionHandlers.PowerPlanOptimizationHandler.AppOwnedPlanSatisfiesTarget(
                            BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.AI_MAX_PERF_GUID_STR, targetPlanGuid))
                        return true;
                }
                if ((target.Contains("e9a42b02-d5df-448d-aa00-03f14749eb61", StringComparison.OrdinalIgnoreCase) ||
                     target.Contains("Ultimate", StringComparison.OrdinalIgnoreCase)) &&
                    current.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase))
                    return true;
                if ((target.Contains("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase) ||
                     target.Contains("HighPerformance", StringComparison.OrdinalIgnoreCase) ||
                     target.Contains("High Performance", StringComparison.OrdinalIgnoreCase)) &&
                    current.Contains("High Performance", StringComparison.OrdinalIgnoreCase))
                    return true;
                return false;
            }

            return StateNormalizer.IsSatisfied(current, target) ||
                   string.Equals(current, target, StringComparison.OrdinalIgnoreCase);
        }

        public static string ExtractScalarString(object? value)
        {
            if (value == null) return string.Empty;
            if (value is JsonElement el)
            {
                return el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString() ?? string.Empty,
                    JsonValueKind.Number => el.GetRawText(),
                    JsonValueKind.True => "1",
                    JsonValueKind.False => "0",
                    _ => el.ToString()
                };
            }
            return value.ToString() ?? string.Empty;
        }

        /// <summary>
        /// Real Windows state verification helper — never blindly returns true without reading live state.
        /// </summary>
        public static bool VerifyRealStateReadback(ApexCandidateDto candidate, IActionHandler handler, OptimizationResult applyResult, out string verifiedDisplay)
        {
            verifiedDisplay = string.Empty;
            try
            {
                var entry = ToOptimizationEntry(candidate);
                verifiedDisplay = handler.GetCurrentValueDisplay(entry) ?? string.Empty;
            }
            catch
            {
                verifiedDisplay = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(verifiedDisplay) && IsCurrentValueOptimal(candidate, verifiedDisplay))
                return true;

            string action = NormalizeActionName(candidate.ActionType, candidate.Target);
            if (action.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase))
            {
                return VerifyRegistryValueOnDisk(candidate.Target, ExtractScalarString(candidate.TargetValue));
            }

            if (action.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase))
            {
                return VerifyServiceStartupOnDisk(candidate.Target, ExtractScalarString(candidate.TargetValue));
            }

            // Never trust handler return status alone for mutating actions: require independent live read-back verification.
            if (action.Equals("DisableScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(verifiedDisplay, "Disabled", StringComparison.OrdinalIgnoreCase);
            }

            if (action.Equals("DisableStartupEntry", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(verifiedDisplay, "Disabled", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(verifiedDisplay, "Not Found", StringComparison.OrdinalIgnoreCase);
            }

            // Custom test/other handlers must pass IsCurrentValueOptimal(candidate, verifiedDisplay) above.
            return false;
        }

        private static bool VerifyRegistryValueOnDisk(string target, string expectedValue)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                int firstSlash = target.IndexOf('\\');
                int lastSlash = target.LastIndexOf('\\');
                if (firstSlash <= 0 || lastSlash <= firstSlash) return false;

                string hive = target[..firstSlash].ToUpperInvariant();
                string subPath = target[(firstSlash + 1)..lastSlash];
                string valName = target[(lastSlash + 1)..];

                RegistryKey? root = hive switch
                {
                    "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                    "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
                    "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
                    "HKU" or "HKEY_USERS" => Registry.Users,
                    "HKCC" or "HKEY_CURRENT_CONFIG" => Registry.CurrentConfig,
                    _ => null
                };
                if (root == null) return false;

                using var key = root.OpenSubKey(subPath, false);
                object? val = key?.GetValue(valName);
                if (val == null) return false;

                string actual = val.ToString() ?? string.Empty;
                if (string.Equals(actual, expectedValue, StringComparison.OrdinalIgnoreCase)) return true;
                if (long.TryParse(actual, out long a) && long.TryParse(expectedValue, out long e)) return a == e;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool VerifyServiceStartupOnDisk(string serviceName, string expectedState)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName.Trim()}", false);
                if (key == null) return false;
                object? startObj = key.GetValue("Start");
                if (startObj == null) return false;
                int start = Convert.ToInt32(startObj);
                string actual = start switch
                {
                    2 => "Automatic",
                    3 => "Manual",
                    4 => "Disabled",
                    _ => "Unknown"
                };
                return StateNormalizer.IsSatisfied(actual, expectedState);
            }
            catch
            {
                return false;
            }
        }

        private static IActionRegistry BuildDefaultActionRegistry()
        {
            var registry = new ActionRegistry();
            var regMgr = new CoreRegistryManager();
            var svcMgr = new WindowsServiceManager();
            var taskMgr = new CoreScheduledTaskManager();
            var startupMgr = new WindowsStartupManager();
            var safety = new CoreSafetyPolicy();
            var verify = new CoreVerificationEngine();

            registry.RegisterHandler(new SetRegistryValueHandler(regMgr));
            registry.RegisterHandler(new SetServiceStartupHandler(svcMgr, safety, verify));
            registry.RegisterHandler(new DisableScheduledTaskHandler(taskMgr));
            registry.RegisterHandler(new DisableStartupEntryHandler(startupMgr));
            registry.RegisterHandler(new PowerPlanOptimizationHandler());
            registry.RegisterHandler(new PowerSettingOptimizationHandler());
            registry.RegisterHandler(new ProcessPriorityHandler());
            registry.RegisterHandler(new CpuAffinityHandler());
            registry.RegisterHandler(new ForegroundPriorityHandler());
            registry.RegisterHandler(new HagsConfigurationHandler());
            registry.RegisterHandler(new PagefileOptimizationHandler());
            registry.RegisterHandler(new DnsFlushHandler());
            registry.RegisterHandler(new TcpAutoTuningHandler());
            registry.RegisterHandler(new CongestionControlHandler());
            registry.RegisterHandler(new NetworkThrottlingHandler());
            registry.RegisterHandler(new VisualFxHandler());
            registry.RegisterHandler(new GpuPerformanceHandler());
            registry.RegisterHandler(new CpuParkingHandler());
            registry.RegisterHandler(new MouseOptimizationHandler());
            registry.RegisterHandler(new KeyboardOptimizationHandler());
            registry.RegisterHandler(new ManagedRegistryHealthHandler());
            registry.RegisterHandler(new SvchostSplitThresholdHandler());
            registry.RegisterHandler(new OptionalFeatureHandler());
            registry.RegisterHandler(new EvaluatePlatformKeyStatusHandler());
            registry.RegisterHandler(new EvaluateDbxRevocationListHandler());
            registry.RegisterHandler(new EvaluateFirmwareTpmVersionHandler());
            registry.RegisterHandler(new EvaluateModernStandbyS0ixHandler());
            registry.RegisterHandler(new PurgeStandbyListHandler());
            registry.RegisterHandler(new GodModeHandler());

            return registry;
        }

        private sealed class CoreSafetyPolicy : ISafetyPolicy
        {
            public bool IsProtectedTarget(string targetName)
            {
                if (string.IsNullOrWhiteSpace(targetName)) return true;
                if (ApexSafetyValidator.NeverTouchServices.Contains(targetName)) return true;
                var policy = ProtectedApplicationPolicy.Instance;
                return policy.IsServiceProtected(targetName) ||
                       policy.IsScheduledTaskProtected(targetName) ||
                       policy.IsStartupEntryProtected(targetName);
            }
        }

        private sealed class CoreVerificationEngine : IVerificationEngine
        {
            public bool Verify(string actionId, object expectedState)
            {
                if (string.IsNullOrWhiteSpace(actionId)) return false;
                if (actionId.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase) ||
                    actionId.StartsWith("SERVICE:", StringComparison.OrdinalIgnoreCase))
                {
                    string svc = actionId[(actionId.IndexOf(':') + 1)..].Trim();
                    return VerifyServiceStartupOnDisk(svc, expectedState?.ToString() ?? string.Empty);
                }

                if (actionId.StartsWith("REG:", StringComparison.OrdinalIgnoreCase))
                {
                    string regTarget = actionId[(actionId.IndexOf(':') + 1)..].Trim();
                    return VerifyRegistryValueOnDisk(regTarget, expectedState?.ToString() ?? string.Empty);
                }

                // Never return true blindly for unknown action tokens
                return false;
            }
        }

        private sealed class CoreRegistryManager : IRegistryManager
        {
            private static bool TryResolveRootAndSubPath(string hive, string path, out RegistryKey? root, out string effectivePath)
            {
                effectivePath = path;
                string upper = (hive ?? string.Empty).Trim().ToUpperInvariant();
                if (upper is "HKCU" or "HKEY_CURRENT_USER")
                {
                    var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
                    if (probe.IsRunningAsSystem())
                    {
                        string? activeSid = probe.ResolveActiveUserSid(out _);
                        if (string.IsNullOrWhiteSpace(activeSid))
                        {
                            root = null;
                            return false;
                        }
                        root = Registry.Users;
                        effectivePath = string.IsNullOrEmpty(path) ? activeSid : $@"{activeSid}\{path}";
                        return true;
                    }
                    root = Registry.CurrentUser;
                    return true;
                }

                root = GetHive(hive);
                return root != null;
            }

            public RegistryValueData? ReadValue(string hive, string path, string valueName)
            {
                if (!TryResolveRootAndSubPath(hive, path, out var root, out string effPath) || root == null) return null;
                using var key = root.OpenSubKey(effPath, false);
                if (key == null) return null;
                var val = key.GetValue(valueName);
                if (val == null) return null;
                RegistryValueType vType = key.GetValueKind(valueName) switch
                {
                    RegistryValueKind.String or RegistryValueKind.ExpandString => RegistryValueType.String,
                    RegistryValueKind.DWord => RegistryValueType.DWord,
                    RegistryValueKind.QWord => RegistryValueType.QWord,
                    RegistryValueKind.MultiString => RegistryValueType.MultiString,
                    RegistryValueKind.Binary => RegistryValueType.Binary,
                    _ => RegistryValueType.Unknown
                };
                return new RegistryValueData { Hive = hive, Path = path, ValueName = valueName, Value = val, ValueType = vType };
            }

            public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type)
            {
                try
                {
                    if (!TryResolveRootAndSubPath(hive, path, out var root, out string effPath) || root == null) return false;
                    using var key = root.CreateSubKey(effPath, true);
                    if (key == null) return false;
                    RegistryValueKind kind = type switch
                    {
                        RegistryValueType.DWord => RegistryValueKind.DWord,
                        RegistryValueType.QWord => RegistryValueKind.QWord,
                        RegistryValueType.MultiString => RegistryValueKind.MultiString,
                        RegistryValueType.Binary => RegistryValueKind.Binary,
                        _ => RegistryValueKind.String
                    };
                    key.SetValue(valueName, value, kind);
                    return true;
                }
                catch (UnauthorizedAccessException) { throw; }
                catch (System.Security.SecurityException) { throw; }
                catch { return false; }
            }

            public bool DeleteValue(string hive, string path, string valueName)
            {
                try
                {
                    if (!TryResolveRootAndSubPath(hive, path, out var root, out string effPath) || root == null) return false;
                    using var key = root.OpenSubKey(effPath, true);
                    key?.DeleteValue(valueName, false);
                    return true;
                }
                catch { return false; }
            }

            public bool BackupValue(string hive, string path, string valueName, string backupFilePath) => false;
            public bool RestoreValue(string backupFilePath) => false;

            private static RegistryKey? GetHive(string hive) => hive.ToUpperInvariant() switch
            {
                "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
                "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
                "HKU" or "HKEY_USERS" => Registry.Users,
                "HKCC" or "HKEY_CURRENT_CONFIG" => Registry.CurrentConfig,
                _ => null
            };
        }

        private sealed class CoreScheduledTaskManager : IScheduledTaskManager
        {
            public string? LastError { get; private set; }

            public ScheduledTaskState? FindTask(string taskPath)
            {
                var state = GetState(taskPath);
                if (state == TaskState.Unknown) return null;
                return new ScheduledTaskState { TaskPath = taskPath, TaskName = Path.GetFileName(taskPath), State = state };
            }

            public TaskState GetState(string taskPath)
            {
                var (ok, outText) = RunSchtasks($"/Query /TN \"{taskPath}\" /FO LIST");
                if (!ok) return TaskState.Unknown;
                return outText.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ? TaskState.Disabled : TaskState.Enabled;
            }

            public bool Enable(string taskPath) => RunSchtasks($"/Change /TN \"{taskPath}\" /Enable").Ok;
            public bool Disable(string taskPath) => RunSchtasks($"/Change /TN \"{taskPath}\" /Disable").Ok;
            public bool Restore(string taskPath, TaskState originalState) =>
                originalState == TaskState.Disabled ? Disable(taskPath) : Enable(taskPath);

            private (bool Ok, string Output) RunSchtasks(string args)
            {
                try
                {
                    if (args.StartsWith("/Change", StringComparison.OrdinalIgnoreCase)) BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"schtasks {args}");
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = args,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (p == null) { LastError = "Failed to start schtasks.exe"; return (false, string.Empty); }
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(4000);
                    LastError = p.ExitCode == 0 ? null : stderr;
                    return (p.ExitCode == 0, stdout);
                }
                catch (Exception ex) { LastError = ex.Message; return (false, string.Empty); }
            }
        }
    }
}
