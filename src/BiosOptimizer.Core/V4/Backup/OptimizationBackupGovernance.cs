#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;

namespace BiosOptimizer.Core.V4.Backup
{
    /// <summary>
    /// Authoritative backup capability contract for an optimization operation or batch.
    /// Determined strictly from genuine native backup/restore implementations — never frontend assumptions.
    /// </summary>
    public interface IOptimizationBackupCapability
    {
        bool SupportsBackup { get; }
        string BackupType { get; }
        string BackupDescription { get; }
        string BackupScope { get; }
        bool RestoreSupported { get; }
        bool RequiresElevation { get; }
        bool RequiresRestart { get; }
        string VerificationMethod { get; }
    }

    public sealed class OptimizationOperationBackupCapability : IOptimizationBackupCapability
    {
        [JsonPropertyName("operationId")]
        public string OperationId { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("canonicalAction")]
        public string CanonicalAction { get; set; } = string.Empty;

        [JsonPropertyName("target")]
        public string Target { get; set; } = string.Empty;

        [JsonPropertyName("supportsBackup")]
        public bool SupportsBackup { get; set; }

        [JsonPropertyName("backupType")]
        public string BackupType { get; set; } = "None";

        [JsonPropertyName("backupDescription")]
        public string BackupDescription { get; set; } = string.Empty;

        [JsonPropertyName("backupScope")]
        public string BackupScope { get; set; } = "None";

        [JsonPropertyName("restoreSupported")]
        public bool RestoreSupported { get; set; }

        [JsonPropertyName("requiresElevation")]
        public bool RequiresElevation { get; set; }

        [JsonPropertyName("requiresRestart")]
        public bool RequiresRestart { get; set; }

        [JsonPropertyName("verificationMethod")]
        public string VerificationMethod { get; set; } = "None";

        [JsonPropertyName("backupLocation")]
        public string BackupLocation { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class BackupCapabilityLookupItem
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("action")]
        public string? Action { get; set; }

        [JsonPropertyName("target")]
        public string? Target { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    public sealed class BackupCapabilityResolveRequest
    {
        [JsonPropertyName("route")]
        public string? Route { get; set; }

        [JsonPropertyName("profile")]
        public string? Profile { get; set; }

        [JsonPropertyName("operations")]
        public List<BackupCapabilityLookupItem> Operations { get; set; } = new();
    }

    public sealed class BatchBackupCapabilityDto : IOptimizationBackupCapability
    {
        [JsonPropertyName("supportsBackup")]
        public bool SupportsBackup { get; set; }

        [JsonPropertyName("backupType")]
        public string BackupType { get; set; } = "None";

        [JsonPropertyName("backupDescription")]
        public string BackupDescription { get; set; } = string.Empty;

        [JsonPropertyName("backupScope")]
        public string BackupScope { get; set; } = "None";

        [JsonPropertyName("restoreSupported")]
        public bool RestoreSupported { get; set; }

        [JsonPropertyName("requiresElevation")]
        public bool RequiresElevation { get; set; }

        [JsonPropertyName("requiresRestart")]
        public bool RequiresRestart { get; set; }

        [JsonPropertyName("verificationMethod")]
        public string VerificationMethod { get; set; } = "None";

        [JsonPropertyName("backupLocation")]
        public string BackupLocation { get; set; } = AppEnvironment.BackupRoot;

        [JsonPropertyName("backupStorageWritable")]
        public bool BackupStorageWritable { get; set; } = true;

        [JsonPropertyName("totalSelectedCount")]
        public int TotalSelectedCount { get; set; }

        [JsonPropertyName("backupSupportedCount")]
        public int BackupSupportedCount { get; set; }

        [JsonPropertyName("backupUnsupportedCount")]
        public int BackupUnsupportedCount { get; set; }

        [JsonPropertyName("deduplicatedTargetCount")]
        public int DeduplicatedTargetCount { get; set; }

        [JsonPropertyName("supportedOperationIds")]
        public List<string> SupportedOperationIds { get; set; } = new();

        [JsonPropertyName("unsupportedOperationIds")]
        public List<string> UnsupportedOperationIds { get; set; } = new();

        [JsonPropertyName("capabilities")]
        public List<OptimizationOperationBackupCapability> Capabilities { get; set; } = new();

        [JsonPropertyName("policyMessage")]
        public string PolicyMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// Single authoritative backend backup capability resolver shared by all V3/V4 engines and IPC handlers.
    /// Guarantees the frontend confirmation modal only offers backup when real verifiable backup exists.
    /// </summary>
    public sealed class OptimizationBackupCapabilityResolver
    {
        private static readonly Lazy<OptimizationBackupCapabilityResolver> _instance =
            new(() => new OptimizationBackupCapabilityResolver());

        public static OptimizationBackupCapabilityResolver Instance => _instance.Value;

        private readonly string _vaultRoot;

        public OptimizationBackupCapabilityResolver(string? customVaultRoot = null)
        {
            _vaultRoot = string.IsNullOrWhiteSpace(customVaultRoot)
                ? AppEnvironment.BackupRoot
                : customVaultRoot;
        }

        public BatchBackupCapabilityDto ResolveBatch(BackupCapabilityResolveRequest? request)
        {
            request ??= new BackupCapabilityResolveRequest();
            var ops = request.Operations ?? new List<BackupCapabilityLookupItem>();
            var resolvedList = new List<OptimizationOperationBackupCapability>(ops.Count);

            if (ops.Count == 0 && !string.IsNullOrWhiteSpace(request.Route))
            {
                ops = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = request.Route, Title = request.Profile ?? request.Route }
                };
            }

            foreach (var item in ops)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id)) continue;
                resolvedList.Add(ResolveOperation(
                    item.Id,
                    item.Action,
                    item.Target,
                    item.Category,
                    request.Route,
                    request.Profile,
                    item.Title));
            }

            var supported = resolvedList.Where(c => c.SupportsBackup).ToList();
            var unsupported = resolvedList.Where(c => !c.SupportsBackup).ToList();

            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int dupTargets = 0;
            foreach (var s in supported)
            {
                string key = string.IsNullOrWhiteSpace(s.Target)
                    ? s.OperationId
                    : $"{s.CanonicalAction}|{s.Target}".ToUpperInvariant();
                if (!seenTargets.Add(key))
                    dupTargets++;
            }

            bool anySupported = supported.Count > 0;
            bool allRestoreSupported = anySupported && supported.All(c => c.RestoreSupported);
            bool anyRestoreSupported = anySupported && supported.Any(c => c.RestoreSupported);

            var distinctTypes = supported.Select(c => c.BackupType).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var distinctScopes = supported.Select(c => c.BackupScope).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var distinctMethods = supported.Select(c => c.VerificationMethod).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            string summaryDesc;
            if (!anySupported)
            {
                summaryDesc = unsupported.FirstOrDefault()?.BackupDescription
                    ?? "Selected operations do not support state backup or archival recovery.";
            }
            else if (supported.Count == 1 && unsupported.Count == 0)
            {
                summaryDesc = supported[0].BackupDescription;
            }
            else if (unsupported.Count == 0)
            {
                summaryDesc = $"Captures and verifies original state across {supported.Count} selected optimization(s) ({string.Join(", ", distinctTypes)}).";
            }
            else
            {
                summaryDesc = $"Captures and verifies original state for {supported.Count} of {resolvedList.Count} selected item(s) ({string.Join(", ", distinctTypes)}). {unsupported.Count} item(s) do not support backup.";
            }

            string policyMsg;
            if (!anySupported)
            {
                policyMsg = "No backup option displayed: none of the selected operations produce a genuine restorable backup.";
            }
            else if (unsupported.Count > 0)
            {
                policyMsg = $"Backup applies only to the {supported.Count} supported item(s); {unsupported.Count} unsupported item(s) are excluded from backup claims.";
            }
            else if (allRestoreSupported)
            {
                policyMsg = "Verified original state is captured and independently checked before modification. Restoration is supported.";
            }
            else
            {
                policyMsg = "Original state snapshot is captured and verified before modification.";
            }

            return new BatchBackupCapabilityDto
            {
                SupportsBackup = anySupported,
                BackupType = anySupported ? (distinctTypes.Count == 1 ? distinctTypes[0] : "MultiOperationVault") : "None",
                BackupDescription = summaryDesc,
                BackupScope = anySupported ? (distinctScopes.Count == 1 ? distinctScopes[0] : "PerTargetVault") : "None",
                RestoreSupported = anyRestoreSupported,
                RequiresElevation = resolvedList.Any(c => c.RequiresElevation),
                RequiresRestart = resolvedList.Any(c => c.RequiresRestart),
                VerificationMethod = anySupported ? (distinctMethods.Count == 1 ? distinctMethods[0] : "Sha256ReadBack") : "None",
                BackupLocation = anySupported ? _vaultRoot : string.Empty,
                BackupStorageWritable = anySupported && CheckVaultWritable(),
                TotalSelectedCount = resolvedList.Count,
                BackupSupportedCount = supported.Count,
                BackupUnsupportedCount = unsupported.Count,
                DeduplicatedTargetCount = dupTargets,
                SupportedOperationIds = supported.Select(c => c.OperationId).ToList(),
                UnsupportedOperationIds = unsupported.Select(c => c.OperationId).ToList(),
                Capabilities = resolvedList,
                PolicyMessage = policyMsg
            };
        }

        public OptimizationOperationBackupCapability ResolveOperation(
            string operationId,
            string? explicitAction = null,
            string? explicitTarget = null,
            string? explicitCategory = null,
            string? routeHint = null,
            string? profileHint = null,
            string? displayNameHint = null)
        {
            string id = (operationId ?? string.Empty).Trim();
            string lowerId = id.ToLowerInvariant();
            string route = (routeHint ?? string.Empty).Trim().ToLowerInvariant();
            string category = (explicitCategory ?? string.Empty).Trim();
            string display = string.IsNullOrWhiteSpace(displayNameHint) ? id : displayNameHint.Trim();

            // 1. Explicit non-backup routes & destructive/transient classes
            if (route is "debloat:apps-uninstall" or "apps:uninstall" ||
                lowerId.StartsWith("app.uninstall.", StringComparison.Ordinal) ||
                lowerId.StartsWith("win32.", StringComparison.Ordinal) ||
                lowerId.Contains("uninstall", StringComparison.Ordinal) && route.Contains("apps", StringComparison.Ordinal))
            {
                return BuildUnsupported(id, display, "UninstallApplication", explicitTarget ?? id,
                    "Application removal runs the registered uninstaller directly; recording package identity is an audit journal, not a restorable backup.",
                    requiresElevation: true, requiresRestart: false);
            }

            if (route is "emulator-debloater:advanced-uninstall" ||
                lowerId.Contains("emulator") && route.Contains("uninstall", StringComparison.Ordinal))
            {
                return BuildUnsupported(id, display, "EmulatorUninstallPackage", explicitTarget ?? id,
                    "Android APK removal does not extract or archive the APK binary; only a JSON manifest is logged.",
                    requiresElevation: false, requiresRestart: false);
            }

            if (route is "storage" or "storage:clean" or "temp:clean" ||
                lowerId.StartsWith("temp-", StringComparison.Ordinal) ||
                lowerId.StartsWith("sys-shader", StringComparison.Ordinal) ||
                lowerId.StartsWith("browser-", StringComparison.Ordinal) ||
                lowerId.StartsWith("storage.", StringComparison.Ordinal) ||
                lowerId.Equals("mem-standby", StringComparison.Ordinal) ||
                lowerId.Equals("net.dns.flush", StringComparison.Ordinal) ||
                lowerId.Equals("net.dns.cacheflush", StringComparison.Ordinal) ||
                lowerId.Contains("dnsflush", StringComparison.Ordinal) ||
                lowerId.Contains("purgestandby", StringComparison.Ordinal))
            {
                return BuildUnsupported(id, display, lowerId.StartsWith("mem-") ? "PurgeStandbyList" : "PermanentCleanup", explicitTarget ?? id,
                    "Permanent file deletion or transient runtime cache/memory purge cannot be restored to prior state.",
                    requiresElevation: false, requiresRestart: false);
            }

            if (lowerId is "debloat.wu.persistent_disable" or "wu.disable" ||
                route is "debloat:windows-update-disable" or "wu:disable")
            {
                return new OptimizationOperationBackupCapability
                {
                    OperationId = id,
                    DisplayName = display,
                    CanonicalAction = "WindowsUpdateDisable",
                    Target = "WindowsUpdateControl",
                    SupportsBackup = true,
                    BackupType = "WindowsUpdateVault",
                    BackupDescription = "Captures original Update registry policies, BITS/wuauserv/UsoSvc service configs, scheduled task states across 6 folders, and verified SoftwareDistribution contents.",
                    BackupScope = "WindowsUpdateFolder",
                    RestoreSupported = true,
                    RequiresElevation = true,
                    RequiresRestart = true,
                    VerificationMethod = "FileArchiveSha256",
                    BackupLocation = Path.Combine(AppEnvironment.ResolveWritableDataDirectory(), "WindowsUpdateControl"),
                    Reason = "Windows Update control records verified policy, service, task, and SoftwareDistribution backups."
                };
            }

            if (route is "emulator-debloater:safe" or "emulator-debloater:safe-debloat" or "emulator-debloater:custom" or "emulator-debloater:perf-apply" or "emulator-perf:apply" or "emulator-perf:apply-selected")
            {
                bool isPerf = route.Contains("perf", StringComparison.Ordinal);
                return new OptimizationOperationBackupCapability
                {
                    OperationId = id,
                    DisplayName = display,
                    CanonicalAction = isPerf ? "EmulatorPerformanceTweak" : "EmulatorDisablePackage",
                    Target = explicitTarget ?? id,
                    SupportsBackup = true,
                    BackupType = "EmulatorGuestState",
                    BackupDescription = isPerf
                        ? "Captures original Android emulator guest property/config values in EmulatorBackupService before modification."
                        : "Records package enabled state before `pm disable-user --user 0` so packages can be re-enabled.",
                    BackupScope = "EmulatorVault",
                    RestoreSupported = true,
                    RequiresElevation = false,
                    RequiresRestart = false,
                    VerificationMethod = "JsonManifestAndSha256",
                    BackupLocation = AppEnvironment.ResolveWritableDataDirectory("EmulatorDebloater"),
                    Reason = "Reversible guest state captured."
                };
            }

            // 2. Resolve action + target from explicit inputs OR existing catalogs (Debloat / Apex / Normal-Pro-MaxPerf / Input / Network / Registry)
            string action = (explicitAction ?? string.Empty).Trim();
            string target = (explicitTarget ?? string.Empty).Trim();
            bool inferredRestart = false;

            if (string.IsNullOrEmpty(action))
            {
                TryLookupCatalogDefinition(id, profileHint, out action, out target, out display, out inferredRestart);
            }

            if (string.IsNullOrEmpty(action))
            {
                action = InferActionFromOperationId(lowerId, category, route);
            }

            string normalizedAction = ApexRuntimeServices.NormalizeActionName(action, target);

            // Reject non-mutating, uninstall-only AppX, runtime priority/termination, or read-only BIOS
            if (ApexRuntimeServices.IsAuditOrNonMutatingAction(normalizedAction) ||
                normalizedAction.Equals("SetProcessPriority", StringComparison.OrdinalIgnoreCase) ||
                normalizedAction.Equals("DnsFlush", StringComparison.OrdinalIgnoreCase) ||
                normalizedAction.Equals("PurgeStandbyList", StringComparison.OrdinalIgnoreCase))
            {
                return BuildUnsupported(id, display, normalizedAction, target,
                    "Operation performs runtime-only process/cache adjustment or evaluation-only inspection without a restorable artifact.",
                    requiresElevation: false, requiresRestart: false);
            }

            if (normalizedAction.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase))
            {
                return BuildUnsupported(id, display, normalizedAction, target,
                    "AppX package removal uninstalls Store/UWP binaries; logging the PackageFamilyName is an audit journal, not an offline installer backup.",
                    requiresElevation: false, requiresRestart: false);
            }

            if (normalizedAction.Equals("SetBiosSetting", StringComparison.OrdinalIgnoreCase))
            {
                return BuildUnsupported(id, display, normalizedAction, target,
                    "Firmware/ACPI BIOS settings without a writable vendor flash interface cannot create or restore local configuration backups.",
                    requiresElevation: true, requiresRestart: true);
            }

            // Input Optimizer family
            if (normalizedAction.Equals("SetMouseOptimization", StringComparison.OrdinalIgnoreCase) ||
                normalizedAction.Equals("SetKeyboardOptimization", StringComparison.OrdinalIgnoreCase) ||
                lowerId.StartsWith("mouse.", StringComparison.Ordinal) ||
                lowerId.StartsWith("keyboard.", StringComparison.Ordinal) ||
                lowerId.StartsWith("input.", StringComparison.Ordinal) ||
                lowerId.StartsWith("timer.", StringComparison.Ordinal))
            {
                return new OptimizationOperationBackupCapability
                {
                    OperationId = id,
                    DisplayName = display,
                    CanonicalAction = string.IsNullOrEmpty(normalizedAction) ? "InputOptimization" : normalizedAction,
                    Target = string.IsNullOrEmpty(target) ? id : target,
                    SupportsBackup = true,
                    BackupType = "InputUserHiveRegistry",
                    BackupDescription = "Captures the active interactive user SID (HKEY_USERS\\{SID}) input values, registry value types, and baseline settings.",
                    BackupScope = "InteractiveUserHive",
                    RestoreSupported = true,
                    RequiresElevation = lowerId.Contains("queue") || lowerId.Contains("timer") || lowerId.Contains("mmcss") || lowerId.Contains("usb"),
                    RequiresRestart = lowerId.Contains("queue") || lowerId.Contains("usb"),
                    VerificationMethod = "Sha256ReadBack",
                    BackupLocation = Path.Combine(_vaultRoot, "Input"),
                    Reason = "Interactive user-hive input baseline backed up and verified."
                };
            }

            // Network Optimizer family (excluding DNS flush handled above)
            if (normalizedAction.Equals("SetTcpAutoTuning", StringComparison.OrdinalIgnoreCase) ||
                normalizedAction.Equals("SetCongestionControl", StringComparison.OrdinalIgnoreCase) ||
                normalizedAction.Equals("SetNetworkThrottling", StringComparison.OrdinalIgnoreCase) ||
                lowerId.StartsWith("net.", StringComparison.Ordinal))
            {
                return new OptimizationOperationBackupCapability
                {
                    OperationId = id,
                    DisplayName = display,
                    CanonicalAction = string.IsNullOrEmpty(normalizedAction) ? "NetworkConfig" : normalizedAction,
                    Target = string.IsNullOrEmpty(target) ? id : target,
                    SupportsBackup = true,
                    BackupType = "NetworkConfig",
                    BackupDescription = "Captures interface NameServer, TCP global parameters, Congestion Provider, and MMCSS registry values before applying changes.",
                    BackupScope = "PerTargetVault",
                    RestoreSupported = true,
                    RequiresElevation = true,
                    RequiresRestart = false,
                    VerificationMethod = "Sha256ReadBack",
                    BackupLocation = Path.Combine(_vaultRoot, "Network"),
                    Reason = "Network configuration captured in verified Recovery Vault."
                };
            }

            // Specific native handler capabilities
            switch (normalizedAction)
            {
                case "DisableScheduledTask":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "ScheduledTaskXml",
                        BackupDescription = "Exports original Scheduled Task XML definition and enabled/disabled state into the Recovery Vault and verifies the artifact.",
                        BackupScope = "TaskXmlAndVault",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = false,
                        VerificationMethod = "TaskXmlAndSha256",
                        BackupLocation = Path.Combine(_vaultRoot, "System"),
                        Reason = "Scheduled Task XML & enabled state backed up."
                    };

                case "SetServiceStartup":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "ServiceConfig",
                        BackupDescription = "Captures service startup type, running state, service account, binary path, and dependencies before modification.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = false,
                        VerificationMethod = "Sha256ReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Transactions"),
                        Reason = "Service configuration captured in Recovery Vault."
                    };

                case "SetPowerPlan":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "PowerPlanExport",
                        BackupDescription = "Records active power scheme GUID and exports the original .pow scheme backup via powercfg before switching.",
                        BackupScope = "PowerSchemeExport",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = false,
                        VerificationMethod = "PowerCfgExportAndSha256",
                        BackupLocation = Path.Combine(_vaultRoot, "Power"),
                        Reason = "Original power scheme GUID & .pow definition captured."
                    };

                case "SetPowerSetting":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "PowerCfgAcValueBackup",
                        BackupDescription = "Captures the active power scheme AC index prior to tuning while preserving battery DC settings.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = false,
                        VerificationMethod = "PowerCfgAcReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Transactions"),
                        Reason = "Original AC power setting index captured for PowerCfgAcValueRestore rollback."
                    };

                case "DisableStartupEntry":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "StartupEntryState",
                        BackupDescription = "Captures Run / StartupApproved binary approval state prior to disabling startup execution.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = target.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase),
                        RequiresRestart = false,
                        VerificationMethod = "Sha256ReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Transactions"),
                        Reason = "Startup approval state captured in Recovery Vault."
                    };

                case "SetPagefile":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "WmiPagefileSetting",
                        BackupDescription = "Captures original AutomaticManagedPagefile configuration prior to WMI update.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = true,
                        VerificationMethod = "Sha256ReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Transactions"),
                        Reason = "Pagefile configuration captured in Recovery Vault."
                    };

                case "OptionalFeature":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "OptionalFeatureState",
                        BackupDescription = "Captures original Windows Optional Feature enabled state before modification.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = true,
                        RequiresRestart = true,
                        VerificationMethod = "Sha256ReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Transactions"),
                        Reason = "Optional feature baseline state captured."
                    };

                case "SetRegistryValue":
                case "SetHags":
                case "SetForegroundPriority":
                case "SetCpuParking":
                case "SetVisualFx":
                case "SetGpuPerformance":
                case "SetSvchostSplitThreshold":
                    return new OptimizationOperationBackupCapability
                    {
                        OperationId = id,
                        DisplayName = display,
                        CanonicalAction = normalizedAction,
                        Target = target,
                        SupportsBackup = true,
                        BackupType = "RegistryValue",
                        BackupDescription = "Captures exact original registry hive/key/value, REG_* value type, and missing-vs-present state in the verified Recovery Vault.",
                        BackupScope = "PerTargetVault",
                        RestoreSupported = true,
                        RequiresElevation = string.IsNullOrEmpty(target) || !target.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase),
                        RequiresRestart = inferredRestart || normalizedAction is "SetHags" or "SetSvchostSplitThreshold",
                        VerificationMethod = "Sha256ReadBack",
                        BackupLocation = Path.Combine(_vaultRoot, "Registry"),
                        Reason = "Registry baseline state captured and SHA-256 verified."
                    };

                default:
                    return BuildUnsupported(id, display, normalizedAction, target,
                        $"No verified backup mechanism is implemented for operation '{id}'.",
                        requiresElevation: false, requiresRestart: false);
            }
        }

        private static OptimizationOperationBackupCapability BuildUnsupported(
            string id,
            string display,
            string action,
            string target,
            string description,
            bool requiresElevation,
            bool requiresRestart) => new()
            {
                OperationId = id,
                DisplayName = display,
                CanonicalAction = action,
                Target = target,
                SupportsBackup = false,
                BackupType = "None",
                BackupDescription = description,
                BackupScope = "None",
                RestoreSupported = false,
                RequiresElevation = requiresElevation,
                RequiresRestart = requiresRestart,
                VerificationMethod = "None",
                BackupLocation = string.Empty,
                Reason = description
            };

        private bool CheckVaultWritable()
        {
            try
            {
                Directory.CreateDirectory(_vaultRoot);
                string probe = Path.Combine(_vaultRoot, $".probe_{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryLookupCatalogDefinition(
            string id,
            string? profileHint,
            out string action,
            out string target,
            out string display,
            out bool requiresRestart)
        {
            action = string.Empty;
            target = string.Empty;
            display = id;
            requiresRestart = false;

            try
            {
                var apexCatalog = new ApexCatalogBuilder().BuildCatalog(ApexRuntimeServices.GetProfileRepository(), profileHint);
                var apexMatch = apexCatalog.Candidates.FirstOrDefault(c =>
                    string.Equals(c.CandidateId, id, StringComparison.OrdinalIgnoreCase) ||
                    c.SourceIds.Any(s => string.Equals(s, id, StringComparison.OrdinalIgnoreCase)));
                if (apexMatch != null)
                {
                    action = apexMatch.ActionType ?? string.Empty;
                    target = apexMatch.Target ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(apexMatch.DisplayName)) display = apexMatch.DisplayName;
                    requiresRestart = apexMatch.RequiresRestart;
                    return;
                }
            }
            catch { }

            try
            {
                var repo = ApexRuntimeServices.GetProfileRepository();
                var profilesToSearch = new List<string>();
                if (!string.IsNullOrWhiteSpace(profileHint))
                {
                    profilesToSearch.Add(profileHint);
                }
                profilesToSearch.AddRange(new[] { "MaximumPerformance", "Ultimate", "Pro", "Normal", "Debloat", "LowEndRescue", "AaaGaming", "AfterEffectsTurbo", "EmulatorMax", "BiosSafe" });

                foreach (var pName in profilesToSearch.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ProfileDef? p = null;
                    try { p = repo.LoadProfile(pName); } catch { }
                    var match = p?.Entries?.FirstOrDefault(e => e != null && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        action = match.Action ?? string.Empty;
                        target = match.Target ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(match.DisplayName)) display = match.DisplayName;
                        requiresRestart = (match.Target ?? string.Empty).Contains("HwSchMode", StringComparison.OrdinalIgnoreCase) ||
                                          (match.Target ?? string.Empty).Contains("SvcHostSplitThresholdInKB", StringComparison.OrdinalIgnoreCase);
                        return;
                    }
                }
            }
            catch { }
        }

        private static string InferActionFromOperationId(string lowerId, string category, string route)
        {
            if (lowerId.Contains(".service.") || lowerId.StartsWith("svc.", StringComparison.Ordinal)) return "SetServiceStartup";
            if (lowerId.Contains(".task.") || lowerId.StartsWith("task.", StringComparison.Ordinal)) return "DisableScheduledTask";
            if (lowerId.Contains(".startup.") || lowerId.StartsWith("startup.", StringComparison.Ordinal)) return "DisableStartupEntry";
            if (lowerId.Contains(".power.") && lowerId.Contains("plan")) return "SetPowerPlan";
            if (lowerId.Contains(".pagefile")) return "SetPagefile";
            if (lowerId.Contains(".process.") || lowerId.StartsWith("proc.", StringComparison.Ordinal)) return "SetProcessPriority";
            if (lowerId.Contains(".appx.") || lowerId.StartsWith("appx.", StringComparison.Ordinal)) return "RemoveAppxPackage";
            if (lowerId.StartsWith("val.svchost", StringComparison.Ordinal)) return "SetSvchostSplitThreshold";
            if (lowerId.StartsWith("gpu.", StringComparison.Ordinal) || route.Contains("gpu-registry", StringComparison.Ordinal) || route.Contains("registry:", StringComparison.Ordinal)) return "SetRegistryValue";
            if (lowerId.Contains(".registry.") || lowerId.StartsWith("reg.", StringComparison.Ordinal) || category.Contains("Registry", StringComparison.OrdinalIgnoreCase)) return "SetRegistryValue";
            if (lowerId.StartsWith("mouse.", StringComparison.Ordinal) || lowerId.StartsWith("keyboard.", StringComparison.Ordinal) || lowerId.StartsWith("input.", StringComparison.Ordinal) || lowerId.StartsWith("timer.", StringComparison.Ordinal)) return "SetMouseOptimization";
            if (lowerId.StartsWith("net.", StringComparison.Ordinal) && !lowerId.Contains("flush", StringComparison.Ordinal)) return "SetTcpAutoTuning";
            return string.Empty;
        }
    }
}
