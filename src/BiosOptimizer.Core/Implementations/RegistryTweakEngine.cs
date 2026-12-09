using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Interop;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.Implementations
{
    public class RegistryTweakOperationResult
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Status { get; set; } = "succeeded"; // "succeeded", "failed", "skipped", "unverified"
        public string State { get; set; } = string.Empty; // "APPLIED", "ALREADY_OPTIMAL", "SKIPPED", "BLOCKED", "FAILED"
        public string? Reason { get; set; }
        public string? Verification { get; set; }
        public bool Applied { get; set; }
        public bool AlreadyDesired { get; set; }
        public bool ReadbackVerified { get; set; }
        public bool Failed { get; set; }
        public bool Skipped { get; set; }
        public bool Unverified { get; set; }
        public bool RollbackAvailable { get; set; }
        public string? FailureReason { get; set; }
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string KeyPath { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string OriginalValue { get; set; } = string.Empty;
        public string RequestedValue { get; set; } = string.Empty;
        public bool WriteAttempted { get; set; }
        public bool WriteSucceeded { get; set; }
        public string ReadbackValue { get; set; } = string.Empty;
        public string VerificationResult { get; set; } = "UNVERIFIED";
        public bool AlreadyOptimized => AlreadyDesired;
        public string? ErrorReason => FailureReason;
        public string Detail { get; set; } = string.Empty;
    }

    public class RegistryTweakExecutionResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int AttemptedCount { get; set; }
        public int AppliedCount { get; set; }
        public int AlreadyDesiredCount { get; set; }
        public int VerifiedCount { get; set; }
        public int RestartRequiredCount { get; set; }
        public int FailedCount { get; set; }
        public int SkippedCount { get; set; }
        public string? TransactionId { get; set; }
        public RollbackInfoDto? Rollback => !string.IsNullOrEmpty(TransactionId) ? new RollbackInfoDto { Available = true, RestorePoint = TransactionId, TransactionId = TransactionId } : null;
        public List<RegistryTweakOperationResult> Operations { get; set; } = new();
        public List<RegistryTweakOperationResult> Results => Operations;
    }

    public class RegistryTransactionEntry
    {
        public string TransactionId { get; set; } = Guid.NewGuid().ToString("N");
        public string OptimizationId { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string Path { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string ValueType { get; set; } = "REG_DWORD";
        public string BeforeValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string Applicability { get; set; } = "APPLICABLE";
        public string ApplyState { get; set; } = "APPLIED";
        public bool RequiresReboot { get; set; } = false;
        public string VerificationState { get; set; } = "UNVERIFIED";
        public string RegistryView { get; set; } = "Registry64";
        public string ErrorCode { get; set; } = "0x00000000";
        public string ErrorMessage { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public DateTime? RebootVerifiedTimestamp { get; set; }
    }

    public class RegistryDiagnosticEntry
    {
        public string OptimizationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string SubKey { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string RequiredType { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string WindowsBuild { get; set; } = string.Empty;
        public string RegistryView { get; set; } = string.Empty;
        public string PermissionState { get; set; } = string.Empty;
        public string ApplicabilityResult { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string VerificationState { get; set; } = string.Empty;
        public string ErrorCode { get; set; } = "0x00000000";
        public string DiagnosticDetail { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class RegistryTransactionJournal
    {
        private static readonly object _sync = new object();
        private readonly string _journalPath;
        private readonly string _diagnosticsPath;
        private const string RegistryKeyPath = @"Software\ErrorOptimizer\RegistryOptimizer\Transactions";

        public RegistryTransactionJournal()
        {
            string dir = BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory("RegistryOptimizer");
            _journalPath = Path.Combine(dir, "registry_transaction_journal.json");
            _diagnosticsPath = Path.Combine(dir, "registry_diagnostics.json");
        }

        public List<RegistryTransactionEntry> LoadEntries()
        {
            lock (_sync)
            {
                var list = new Dictionary<string, RegistryTransactionEntry>(StringComparer.OrdinalIgnoreCase);

                // 1. Load from file
                try
                {
                    if (File.Exists(_journalPath))
                    {
                        var json = File.ReadAllText(_journalPath);
                        var fromFile = JsonSerializer.Deserialize<List<RegistryTransactionEntry>>(json);
                        if (fromFile != null)
                        {
                            foreach (var item in fromFile)
                            {
                                if (!string.IsNullOrEmpty(item.OptimizationId))
                                    list[item.OptimizationId] = item;
                            }
                        }
                    }
                }
                catch { }

                // 2. Load from registry fallback mirror
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                    if (key != null)
                    {
                        foreach (var subName in key.GetSubKeyNames())
                        {
                            using var sub = key.OpenSubKey(subName, false);
                            if (sub != null)
                            {
                                string optId = sub.GetValue("OptimizationId")?.ToString() ?? subName;
                                if (!list.ContainsKey(optId))
                                {
                                    list[optId] = new RegistryTransactionEntry
                                    {
                                        TransactionId = sub.GetValue("TransactionId")?.ToString() ?? Guid.NewGuid().ToString("N"),
                                        OptimizationId = optId,
                                        Hive = sub.GetValue("Hive")?.ToString() ?? "HKLM",
                                        Path = sub.GetValue("Path")?.ToString() ?? "",
                                        ValueName = sub.GetValue("ValueName")?.ToString() ?? "",
                                        ValueType = sub.GetValue("ValueType")?.ToString() ?? "REG_DWORD",
                                        BeforeValue = sub.GetValue("BeforeValue")?.ToString() ?? "",
                                        TargetValue = sub.GetValue("TargetValue")?.ToString() ?? "",
                                        CurrentValue = sub.GetValue("CurrentValue")?.ToString() ?? "",
                                        Applicability = sub.GetValue("Applicability")?.ToString() ?? "APPLICABLE",
                                        ApplyState = sub.GetValue("ApplyState")?.ToString() ?? "APPLIED",
                                        RequiresReboot = Convert.ToBoolean(sub.GetValue("RequiresReboot") ?? false),
                                        VerificationState = sub.GetValue("VerificationState")?.ToString() ?? "UNVERIFIED",
                                        RegistryView = sub.GetValue("RegistryView")?.ToString() ?? "Registry64",
                                        ErrorCode = sub.GetValue("ErrorCode")?.ToString() ?? "0x00000000",
                                        ErrorMessage = sub.GetValue("ErrorMessage")?.ToString() ?? "",
                                        Timestamp = DateTime.TryParse(sub.GetValue("Timestamp")?.ToString(), out var dt) ? dt : DateTime.UtcNow
                                    };
                                }
                            }
                        }
                    }
                }
                catch { }

                return list.Values.ToList();
            }
        }

        public void SaveEntry(RegistryTransactionEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.OptimizationId)) return;

            lock (_sync)
            {
                var all = LoadEntries();
                int idx = all.FindIndex(x => string.Equals(x.OptimizationId, entry.OptimizationId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) all[idx] = entry;
                else all.Add(entry);

                // 1. Write to JSON
                try
                {
                    string json = JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(_journalPath, json);
                }
                catch { }

                // 2. Mirror to HKCU Registry
                try
                {
                    using var root = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, true);
                    if (root != null)
                    {
                        using var sub = root.CreateSubKey(entry.OptimizationId, true);
                        if (sub != null)
                        {
                            sub.SetValue("TransactionId", entry.TransactionId);
                            sub.SetValue("OptimizationId", entry.OptimizationId);
                            sub.SetValue("Hive", entry.Hive);
                            sub.SetValue("Path", entry.Path);
                            sub.SetValue("ValueName", entry.ValueName);
                            sub.SetValue("ValueType", entry.ValueType);
                            sub.SetValue("BeforeValue", entry.BeforeValue ?? "");
                            sub.SetValue("TargetValue", entry.TargetValue ?? "");
                            sub.SetValue("CurrentValue", entry.CurrentValue ?? "");
                            sub.SetValue("Applicability", entry.Applicability);
                            sub.SetValue("ApplyState", entry.ApplyState);
                            sub.SetValue("RequiresReboot", entry.RequiresReboot ? 1 : 0, RegistryValueKind.DWord);
                            sub.SetValue("VerificationState", entry.VerificationState);
                            sub.SetValue("RegistryView", entry.RegistryView ?? "Registry64");
                            sub.SetValue("ErrorCode", entry.ErrorCode ?? "0x00000000");
                            sub.SetValue("ErrorMessage", entry.ErrorMessage ?? "");
                            sub.SetValue("Timestamp", entry.Timestamp.ToString("O"));
                            if (entry.RebootVerifiedTimestamp.HasValue)
                                sub.SetValue("RebootVerifiedTimestamp", entry.RebootVerifiedTimestamp.Value.ToString("O"));
                        }
                    }
                }
                catch { }
            }
        }

        public void SaveDiagnostics(List<RegistryDiagnosticEntry> diagnostics)
        {
            if (diagnostics == null || diagnostics.Count == 0) return;
            lock (_sync)
            {
                try
                {
                    string json = JsonSerializer.Serialize(diagnostics, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(_diagnosticsPath, json);
                }
                catch { }
            }
        }
    }

    public class RegistryTweakEngine : IRegistryTweakEngine
    {
        private readonly IBackupManager _backupManager;
        private readonly RegistryTransactionJournal _journal;

        public class RegistryTweakDefinition
        {
            public string Id { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public string RootKey { get; set; } = "HKLM"; // "HKLM" or "HKCU"
            public string SubKey { get; set; } = string.Empty;
            public string ValueName { get; set; } = string.Empty;
            public RegistryValueKind ValueKind { get; set; } = RegistryValueKind.DWord;
            public string DefaultValueStr { get; set; } = string.Empty;
            public string TargetValueStr { get; set; } = string.Empty;
            public string DisplayTargetStr { get; set; } = string.Empty;
            public string RiskLevel { get; set; } = "Low";
            public bool RequiresRestart { get; set; } = false;
            public bool RequiresAdmin { get; set; } = true;
            public string SupportedOS { get; set; } = "Windows 10 / 11 (x64 / ARM64)";
            public string HardwarePrerequisites { get; set; } = "None";
            public MissingValueBehavior MissingBehavior { get; set; } = MissingValueBehavior.SafeToCreate;
            public RegistryView PreferredView { get; set; } = RegistryView.Registry64;
            public Func<(bool IsApplicable, string Reason)>? CustomApplicability { get; set; }
            public Func<(bool IsRecommended, string Reason)>? CustomRecommendation { get; set; }
        }

        private readonly List<RegistryTweakDefinition> _tweakDatabase = new List<RegistryTweakDefinition>
        {
            // --- AUTHORITATIVE UNIQUE REGISTRY INTELLIGENCE CATALOG ---
            // Exclusively owns registry settings not claimed by Apex, Core, One-Click, Debloat,
            // BIOS Safe, RAM/GPU Registry Values, Input Optimizer, Network Boost, or Storage Optimizer.
            new RegistryTweakDefinition
            {
                Id = "tweak.network.lanman_bw",
                Name = "Disable SMB Network Bandwidth Throttling",
                Description = "Disables LanmanWorkstation bandwidth throttling timer across SMB file transfers so high-throughput LAN operations run at link speed.",
                Category = "Network",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters",
                ValueName = "DisableBandwidthThrottling",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Unthrottled SMB)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "SMB Workstation Service",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "SMB Workstation service parameters verified.", "LanmanWorkstation SMB parameters key not found.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.network.lanman_mtu",
                Name = "Allow Large MTU Windows File Sharing Transfers",
                Description = "Explicitly preserves SMB Large MTU (>64KB) payload transfers on LanmanWorkstation for sustained LAN read/write throughput.",
                Category = "Network",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters",
                ValueName = "DisableLargeMtu",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Large MTU Enabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "SMB Workstation Service",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "SMB Workstation service parameters verified.", "LanmanWorkstation SMB parameters key not found.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.publish_activities",
                Name = "Disable Publishing User Timeline Activities",
                Description = "Sets Windows System group policy to stop recording local user Timeline activity feeds in the background.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                ValueName = "PublishUserActivities",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.upload_activities",
                Name = "Disable Uploading User Timeline Activities",
                Description = "Sets Windows System group policy to block cloud syncing/uploading of Activity History records.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                ValueName = "UploadUserActivities",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.power.faststartup",
                Name = "Disable Fast Startup (Hiberboot)",
                Description = "Disables kernel hybrid hibernation caching across shutdowns to ensure a clean hardware and driver initialization on boot.",
                Category = "Power",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Power",
                ValueName = "HiberbootEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Medium",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "ACPI Power Management",
                MissingBehavior = MissingValueBehavior.NotApplicable,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "Session Manager Power subsystem present.", "Session Manager Power registry path not present on this system.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.memory.pagedpoolsize",
                Name = "Kernel Paged Pool Size Optimization",
                Description = "Maintains dynamic kernel paged pool sizing (0) to prevent pool exhaustion under sustained multitasking or emulator workloads.",
                Category = "Memory",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                ValueName = "PagedPoolSize",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Dynamic Auto-Allocation)",
                RiskLevel = "Low",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "Memory Management subsystem present.", "Memory Management key not found.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.network.sackopts",
                Name = "TCP Selective Acknowledgments (SACK)",
                Description = "Ensures TCP Selective Acknowledgments (RFC 2018) are enabled to recover faster from packet drops with lower retransmission overhead.",
                Category = "Network",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters",
                ValueName = "SackOpts",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Enabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "TCP/IP Stack",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "TCP/IP parameters key present.", "TCP/IP parameters key not found.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.io.priority_boost",
                Name = "Executive I/O Priority Boost Threshold",
                Description = "Configures executive I/O priority boost threshold to prioritize interactive foreground read/write requests.",
                Category = "Storage",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\I/O System",
                ValueName = "PriorityBoostThreshold",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Foreground Prioritized)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Windows I/O Subsystem",
                MissingBehavior = MissingValueBehavior.NotApplicable,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Control\Session Manager\I/O System", "Windows I/O System subsystem present.", "Session Manager I/O System registry path not found.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.network.rss_hash_toeplitz",
                Name = "NDIS Max Receive-Side Scaling Processors",
                Description = "Expands the NDIS Receive-Side Scaling CPU processor ceiling to distribute network DPC processing across multi-core CPUs.",
                Category = "Network",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Services\Ndis\Parameters",
                ValueName = "MaxNumRssCpus",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "4",
                TargetValueStr = "16",
                DisplayTargetStr = "16 (Multi-Queue Dynamic)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Multi-Core CPU (4+ Logical Processors) & NDIS",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () =>
                {
                    if (Environment.ProcessorCount < 4)
                        return (false, $"Requires 4+ logical CPU threads for multi-queue NDIS RSS scaling (detected {Environment.ProcessorCount}).");
                    return CheckServiceKeyExists(@"SYSTEM\CurrentControlSet\Services\Ndis\Parameters", "NDIS RSS parameters key present.", "NDIS parameters key not present on this system.");
                }
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.gpu.preemption",
                Name = "Disable GPU Preemption",
                Description = "Directs legacy WDDM GPU scheduler builds to minimize compute context-switch interrupts when EnablePreemption is exposed by the display stack.",
                Category = "GPU",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler",
                ValueName = "EnablePreemption",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "High",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "WDDM Scheduler with EnablePreemption Key (Blocked on Win10/11)",
                MissingBehavior = MissingValueBehavior.NotApplicable,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => (false, "Disabling WDDM GPU preemption (EnablePreemption=0) stalls DWM composition, mouse cursor updates, and UI frames during GPU workloads; native GPU preemption is preserved.")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.storage.nvme_storport_idle",
                Name = "NVMe StorPort Miniport Idle Latency Tuning",
                Description = "Configures StorNVMe miniport idle power mode under protected kernel storage driver policy.",
                Category = "Storage",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device",
                ValueName = "IdlePowerMode",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (High Responsiveness)",
                RiskLevel = "Low",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "NVMe Storage Driver (Protected Policy)",
                MissingBehavior = MissingValueBehavior.NotApplicable,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.online_speech",
                Name = "Disable Online Speech Recognition Telemetry",
                Description = "Disables cloud-based online speech recognition telemetry sharing.",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy",
                ValueName = "HasAccepted",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.inking_personalization",
                Name = "Restrict Inking and Typing Personalization Collection",
                Description = "Restricts implicit ink and typing personalization data collection.",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\InputPersonalization",
                ValueName = "RestrictImplicitInkCollection",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Restricted)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.device_metadata_network",
                Name = "Prevent Automatic Device Metadata Downloads",
                Description = "Prevents Windows from downloading optional device metadata packages and OEM companion apps from the network.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Metadata",
                ValueName = "PreventDeviceMetadataFromNetwork",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Blocked)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.lockscreen_tips",
                Name = "Disable Lock Screen Spotlight Tips & Suggestions",
                Description = "Disables promotional tips, tricks, and fun facts overlays on the Windows lock screen.",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                ValueName = "SubscribedContent-338387Enabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.settings_365_ads",
                Name = "Disable Windows Settings Sponsored Content",
                Description = "Removes Microsoft 365 and OneDrive promotional upsell cards from Windows Settings.",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                ValueName = "SubscribedContent-353698Enabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.copilot_button",
                Name = "Hide Taskbar Copilot Button",
                Description = "Hides the Copilot taskbar entry on Windows 11 while leaving desktop shell clean.",
                Category = "AI & Copilot",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "ShowCopilotButton",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Taskbar Copilot Toggle")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.recall_enablement_policy",
                Name = "Disable Windows Recall AI Enablement Policy",
                Description = "Disables Windows Recall AI activity indexing policy on Windows 11 24H2+ systems.",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI",
                ValueName = "AllowRecallEnablement",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11 24H2+",
                HardwarePrerequisites = "Windows 11 Build 26100+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(26100, "Windows Recall Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.click_to_do",
                Name = "Disable Windows Click to Do AI Feature",
                Description = "Disables AI screen analysis overlay Click to Do on Windows 11 24H2+ systems.",
                Category = "AI & Copilot",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "DisableClickToDo",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11 24H2+",
                HardwarePrerequisites = "Windows 11 Build 26100+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(26100, "Click to Do AI")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.notepad_ai",
                Name = "Disable Windows Notepad AI Features",
                Description = "Disables AI rewriting and cloud AI prompts inside Windows Notepad.",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\WindowsNotepad",
                ValueName = "DisableAIFeatures",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Notepad AI Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.paint_cocreator",
                Name = "Disable Microsoft Paint AI Cocreator",
                Description = "Disables generative AI Cocreator features inside Microsoft Paint.",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint",
                ValueName = "DisableCocreator",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Paint AI Cocreator Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.edge_sidebar",
                Name = "Disable Microsoft Edge Copilot Sidebar",
                Description = "Disables the Microsoft Edge Copilot hub sidebar and associated background panel.",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "HubsSidebarEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.edge_shopping",
                Name = "Disable Microsoft Edge Shopping Assistant",
                Description = "Disables coupon/price tracking Shopping Assistant overlays inside Microsoft Edge.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "EdgeShoppingAssistantEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.edge_first_run",
                Name = "Hide Microsoft Edge First Run Experience",
                Description = "Suppresses Microsoft Edge first-run onboarding popups via Enterprise policy.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "HideFirstRunExperience",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.explorer.launch_to_this_pc",
                Name = "Open File Explorer to This PC",
                Description = "Opens File Explorer directly to This PC drives instead of Quick Access / Home.",
                Category = "Shell & Explorer",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "LaunchTo",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "2",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (This PC)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.explorer.hide_home",
                Name = "Hide Explorer Home Navigation Pane",
                Description = "Unpins File Explorer Home view from the navigation tree.",
                Category = "Shell & Explorer",
                RootKey = "HKCU",
                SubKey = @"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}",
                ValueName = "System.IsPinnedToNameSpaceTree",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Explorer Home CLSID")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.explorer.hide_gallery",
                Name = "Hide Explorer Gallery Navigation Pane",
                Description = "Unpins File Explorer Gallery from the navigation sidebar.",
                Category = "Shell & Explorer",
                RootKey = "HKCU",
                SubKey = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}",
                ValueName = "System.IsPinnedToNameSpaceTree",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Explorer Gallery CLSID")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.taskbar.end_task_right_click",
                Name = "Enable End Task on Taskbar Right-Click",
                Description = "Adds direct End Task option to right-click context menus on Windows 11 taskbar icons.",
                Category = "Shell & Explorer",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings",
                ValueName = "TaskbarEndTask",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Enabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Taskbar End Task")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.start.hide_recommended",
                Name = "Hide Start Menu Recommended Section",
                Description = "Hides the Start Menu Recommended files section on Windows 11.",
                Category = "Shell & Explorer",
                RootKey = "HKCU",
                SubKey = @"Software\Policies\Microsoft\Windows\Explorer",
                ValueName = "HideRecommendedSection",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Start Recommended Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.system.long_paths",
                Name = "Enable Win32 Long File Paths",
                Description = "Removes legacy 260-character MAX_PATH restriction for modern applications.",
                Category = "System",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem",
                ValueName = "LongPathsEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Enabled)",
                RiskLevel = "Low",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.system.detailed_bsod",
                Name = "Enable Detailed BSoD Diagnostics",
                Description = "Displays detailed stop parameters during Windows bugcheck screens for troubleshooting.",
                Category = "System",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\CrashControl",
                ValueName = "DisplayParameters",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Detailed)",
                RiskLevel = "Low",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.system.verbose_logon",
                Name = "Enable Verbose Logon Status Messages",
                Description = "Shows detailed Windows startup, logon, and shutdown progress messages.",
                Category = "System",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
                ValueName = "VerboseStatus",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Enabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.cloud_search",
                Name = "Disable Windows Cloud Search Policy",
                Description = "Prevents Windows Search from sending cloud/account search requests to remote Microsoft endpoints while preserving local indexing.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search",
                ValueName = "AllowCloudSearch",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.web_search_policy",
                Name = "Disable Windows Search Web Results Policy",
                Description = "Sets machine Group Policy to stop routing local Start/desktop search queries to web results.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search",
                ValueName = "DisableWebSearch",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.cdp_platform",
                Name = "Disable Connected Devices Platform Policy",
                Description = "Disables cross-device Connected Devices Platform (CDP) background sync and shared experience beacons.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                ValueName = "EnableCdp",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.linguistic_collection",
                Name = "Disable Linguistic Data Collection Policy",
                Description = "Enforces machine policy disabling collection of typing and inking linguistic data for Microsoft personalization.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\TextInput",
                ValueName = "AllowLinguisticDataCollection",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.cloud_optimized_content",
                Name = "Disable Cloud Optimized Content Suggestions",
                Description = "Disables personalized cloud-delivered Windows UI recommendations via machine policy.",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent",
                ValueName = "DisableCloudOptimizedContent",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.dynamic_search_box",
                Name = "Disable Taskbar Search Highlights Box",
                Description = "Turns off dynamic Search Highlights illustrations and remote feed updates inside the taskbar search box.",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings",
                ValueName = "IsDynamicSearchBoxEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ui.logon_acrylic_blur",
                Name = "Disable Logon Screen Acrylic Blur Shader",
                Description = "Disables the acrylic frosted-glass compositor blur effect on the Windows sign-in screen to reduce GPU/UI transition overhead.",
                Category = "Windows UI",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                ValueName = "DisableAcrylicBackgroundOnLogon",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 (1903+) / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(18362, "Logon Screen Acrylic Blur Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ui.dynamic_scrollbars",
                Name = "Keep UWP Scrollbars Always Visible",
                Description = "Disables auto-hiding animated scrollbars in modern UWP apps and Windows Settings so scrollbars remain static and visible.",
                Category = "Windows UI",
                RootKey = "HKCU",
                SubKey = @"Control Panel\Accessibility",
                ValueName = "DynamicScrollbars",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Always Visible)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ui.no_new_app_alert",
                Name = "Disable New App Installed Toast Alerts",
                Description = "Suppresses Windows 'New app installed to open this file type' toast popups.",
                Category = "Windows UI",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
                ValueName = "NoNewAppAlert",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Suppressed)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ui.edge_compose_inline",
                Name = "Disable Microsoft Edge AI Compose Inline Popup",
                Description = "Disables Microsoft Edge's inline AI Rewrite/Compose popup prompt in web text fields via Enterprise policy.",
                Category = "Windows UI",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "ComposeInlineEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckEdgeInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.config.restart_signon",
                Name = "Disable Automatic Sign-In After Restart",
                Description = "Stops Windows Update restarts from automatically signing back in and pre-launching background user apps before manual logon.",
                Category = "Windows Configuration",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
                ValueName = "DisableAutomaticRestartSignOn",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.config.projection_to_pc",
                Name = "Disable Wireless Projection to This PC",
                Description = "Enforces policy disabling unsolicited Wireless Display / Miracast receiver projection connections to this PC.",
                Category = "Windows Configuration",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Connect",
                ValueName = "AllowProjectionToPC",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            // === Win11Debloat + WinUtil Verified Unique Safe Registry Tweaks ===
            new RegistryTweakDefinition
            {
                Id = "tweak.system.wpbt_disable",
                Name = "Disable ACPI Windows Platform Binary Table (WPBT)",
                Description = "Prevents OEM firmware from automatically dropping and launching persistent binaries via the ACPI WPBT table on boot (WinUtil WPFTweaksWPBT).",
                Category = "Security & Firmware",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager",
                ValueName = "DisableWpbtExecution",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = true,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.system.bsod_disable_emoticon",
                Name = "Classic Diagnostic BSoD (Hide Sad Emoticon)",
                Description = "Replaces the Windows bugcheck sad-face icon with clean diagnostic crash output (WinUtil WPFToggleDetailedBSoD).",
                Category = "System Diagnostics",
                RootKey = "HKLM",
                SubKey = @"SYSTEM\CurrentControlSet\Control\CrashControl",
                ValueName = "DisableEmoticon",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.location_sensor_disable",
                Name = "Disable System Location Sensor Override",
                Description = "Disables the Windows Sensor Location override permission globally (WinUtil WPFTweaksLocation).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Sensor\Overrides\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}",
                ValueName = "SensorPermissionState",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.settings_home_hide",
                Name = "Hide Windows Settings Home Promotion Page",
                Description = "Hides the promotional Home overview tab from the Windows 11 Settings app (Win11Debloat DisableSettingsHome).",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                ValueName = "SettingsPageVisibility",
                ValueKind = RegistryValueKind.String,
                DefaultValueStr = "",
                TargetValueStr = "hide:home",
                DisplayTargetStr = "hide:home",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Settings Home Visibility Policy")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.settings_365_banner",
                Name = "Disable Settings Microsoft 365 & OneDrive Upsell Banners",
                Description = "Suppresses Microsoft 365 and OneDrive account promotional banners inside the Settings header (Win11Debloat Disable_Settings_365_Ads).",
                Category = "Privacy",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\SystemSettings\AccountNotifications",
                ValueName = "DisableConsumerAccountStateContent",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Settings Account Notification Banners")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.paint_generative_fill",
                Name = "Disable Microsoft Paint AI Generative Fill",
                Description = "Disables AI Generative Fill policy in Microsoft Paint (Win11Debloat Disable_Paint_AI_Features).",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint",
                ValueName = "DisableGenerativeFill",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Microsoft Paint AI Policies")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.paint_image_creator",
                Name = "Disable Microsoft Paint AI Image Creator",
                Description = "Disables AI Image Creator policy in Microsoft Paint (Win11Debloat Disable_Paint_AI_Features).",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint",
                ValueName = "DisableImageCreator",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Microsoft Paint AI Policies")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.paint_generative_erase",
                Name = "Disable Microsoft Paint AI Generative Erase",
                Description = "Disables AI Generative Erase policy in Microsoft Paint (Win11Debloat Disable_Paint_AI_Features).",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint",
                ValueName = "DisableGenerativeErase",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Microsoft Paint AI Policies")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.paint_remove_background",
                Name = "Disable Microsoft Paint AI Remove Background",
                Description = "Disables AI Remove Background policy in Microsoft Paint (Win11Debloat Disable_Paint_AI_Features).",
                Category = "AI & Copilot",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint",
                ValueName = "DisableRemoveBackground",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Microsoft Paint AI Policies")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.edge_history_search",
                Name = "Disable Microsoft Edge AI History Search",
                Description = "Disables AI-powered browser history semantic search inside Microsoft Edge (Win11Debloat Disable_Edge_AI_Features).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "EdgeHistoryAISearchEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckEdgeInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.ai.edge_bing_chat_ntp",
                Name = "Disable Microsoft Edge New Tab Bing Chat AI",
                Description = "Removes Bing Chat AI button and integration from the Microsoft Edge New Tab Page (Win11Debloat Disable_Edge_AI_Features).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "NewTabPageBingChatEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckEdgeInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.edge_rewards_disable",
                Name = "Disable Microsoft Edge Rewards Prompts",
                Description = "Disables Microsoft Rewards banners and point notifications in Microsoft Edge (WinUtil WPFTweaksEdgeDebloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "ShowMicrosoftRewards",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckEdgeInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.edge_recommendations_disable",
                Name = "Disable Microsoft Edge Promotional Recommendations",
                Description = "Disables promotional browser recommendations and popups in Microsoft Edge (WinUtil WPFTweaksEdgeDebloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\Microsoft\Edge",
                ValueName = "ShowRecommendationsEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Microsoft Edge",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckEdgeInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.brave_rewards_disable",
                Name = "Disable Brave Browser Rewards Bloat Policy",
                Description = "Disables Brave Rewards promotional widgets without disabling Safe Browsing protections (WinUtil WPFTweaksBraveDebloat / Win11Debloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\BraveSoftware\Brave",
                ValueName = "BraveRewardsDisabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Brave Browser",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckBraveInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.brave_ai_leo_disable",
                Name = "Disable Brave Browser Leo AI Assistant Policy",
                Description = "Disables Brave Leo built-in AI assistant sidebar and prompts (WinUtil WPFTweaksBraveDebloat / Win11Debloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\BraveSoftware\Brave",
                ValueName = "BraveAIChatEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Brave Browser",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckBraveInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.brave_wallet_disable",
                Name = "Disable Brave Browser Crypto Wallet Policy",
                Description = "Disables Brave Crypto Wallet Web3 prompts while preserving browser security protections (WinUtil WPFTweaksBraveDebloat / Win11Debloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\BraveSoftware\Brave",
                ValueName = "BraveWalletDisabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Brave Browser",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckBraveInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.privacy.brave_vpn_disable",
                Name = "Disable Brave Browser Paid VPN Prompts Policy",
                Description = "Disables Brave integrated paid VPN toolbar integration (WinUtil WPFTweaksBraveDebloat / Win11Debloat).",
                Category = "Privacy",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Policies\BraveSoftware\Brave",
                ValueName = "BraveVPNDisabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "Brave Browser",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckBraveInstalledApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.shell.task_view_hide",
                Name = "Hide Taskbar Task View Button",
                Description = "Hides the desktop Task View button from the taskbar to reclaim taskbar space (WinUtil WPFToggleTaskView / Win11Debloat).",
                Category = "Windows UI",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "ShowTaskViewButton",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Hidden)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.shell.snap_assist_flyout_disable",
                Name = "Disable Window Maximize Snap Layouts Flyout",
                Description = "Disables the Snap Layouts hover overlay when hovering over window maximize buttons (Win11Debloat Disable_Snap_Layouts).",
                Category = "Windows UI",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "EnableSnapAssistFlyout",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Disabled)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22000+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22000, "Snap Layouts Flyout")
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.shell.alt_tab_hide_edge_tabs",
                Name = "Hide Microsoft Edge Tabs From Alt+Tab Switcher",
                Description = "Configures Alt+Tab to show only desktop application windows instead of individual Microsoft Edge browser tabs (Win11Debloat Hide_Tabs_In_Alt_Tab).",
                Category = "Windows UI",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "MultiTaskingAltTabFilter",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "3",
                DisplayTargetStr = "3 (Open Windows Only)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 10 / 11",
                HardwarePrerequisites = "None",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.shell.battery_percentage_show",
                Name = "Show System Tray Taskbar Battery Percentage",
                Description = "Displays native battery percentage beside the battery indicator icon on supported laptops (WinUtil WPFToggleBatteryPercentage).",
                Category = "Windows UI",
                RootKey = "HKCU",
                SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                ValueName = "IsBatteryPercentageEnabled",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "0",
                TargetValueStr = "1",
                DisplayTargetStr = "1 (Visible)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = false,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Battery Chassis + Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckBatteryPresentApplicability()
            },
            new RegistryTweakDefinition
            {
                Id = "tweak.system.wu_asap_opt_out",
                Name = "Opt Out of Preview 'Get Latest Updates As Soon As Available'",
                Description = "Disables continuous innovation preview toggle without interrupting regular Windows security updates (Win11Debloat Disable_Update_ASAP).",
                Category = "Windows Configuration",
                RootKey = "HKLM",
                SubKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings",
                ValueName = "IsContinuousInnovationOptedIn",
                ValueKind = RegistryValueKind.DWord,
                DefaultValueStr = "1",
                TargetValueStr = "0",
                DisplayTargetStr = "0 (Opted Out)",
                RiskLevel = "Low",
                RequiresRestart = false,
                RequiresAdmin = true,
                SupportedOS = "Windows 11",
                HardwarePrerequisites = "Windows 11 Build 22621+",
                MissingBehavior = MissingValueBehavior.SafeToCreate,
                PreferredView = RegistryView.Registry64,
                CustomApplicability = () => CheckMinBuildApplicability(22621, "Continuous Innovation Opt-Out")
            }
        };

        public RegistryTweakEngine(IBackupManager backupManager)
        {
            _backupManager = backupManager;
            _journal = new RegistryTransactionJournal();
        }

        #region Pre-Flight & Subsystem Applicability Checks

        public static bool IsRunningAsSystem()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.IsSystem;
            }
            catch
            {
                return false;
            }
        }

        public static List<string> GetInteractiveUserSids()
        {
            var sids = new List<string>();
            try
            {
                using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                foreach (var name in usersBase.GetSubKeyNames())
                {
                    if (name.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                    {
                        using var testSub = usersBase.OpenSubKey(name, false);
                        if (testSub != null)
                        {
                            sids.Add(name);
                        }
                    }
                }
            }
            catch { }
            return sids;
        }

        private static bool IsWindowsVersionSupported(string supportedOS)
        {
            try
            {
                var id = CanonicalSystemIdentity.GetWindowsIdentity();
                int build = id.Build > 0 ? id.Build : Environment.OSVersion.Version.Build;
                return CanonicalSystemIdentity.IsWindowsRuleSupported(supportedOS, build, id.Architecture, id.ProductName, id.Edition);
            }
            catch
            {
                return true;
            }
        }

        public static bool IsWindowsVersionSupportedForProfile(
            string supportedOS,
            int build,
            string architecture = "x64",
            string? productName = null,
            string? edition = null)
        {
            return CanonicalSystemIdentity.IsWindowsRuleSupported(supportedOS, build, architecture, productName, edition);
        }

        private static (bool IsApplicable, string Reason) CheckMinBuildApplicability(int minBuild, string featureName)
        {
            try
            {
                int build = CanonicalSystemIdentity.GetWindowsIdentity().Build;
                if (build <= 0) build = Environment.OSVersion.Version.Build;

                return build >= minBuild
                    ? (true, $"Windows Build {build} supports {featureName}.")
                    : (false, $"{featureName} requires Windows Build {minBuild}+ (detected build {build}).");
            }
            catch
            {
                return (true, $"{featureName} build check passed.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckEdgeInstalledApplicability()
        {
            try
            {
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                bool hasExe =
                    (!string.IsNullOrEmpty(pf86) && File.Exists(Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"))) ||
                    (!string.IsNullOrEmpty(pf64) && File.Exists(Path.Combine(pf64, @"Microsoft\Edge\Application\msedge.exe")));
                if (hasExe)
                    return (true, "Microsoft Edge installation verified.");

                using var hkLm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                using var k = hkLm.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}", false);
                if (k != null)
                    return (true, "Microsoft Edge registration verified.");

                return (false, "Microsoft Edge is not installed on this device.");
            }
            catch
            {
                return (false, "Unable to verify Microsoft Edge installation.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckBraveInstalledApplicability()
        {
            try
            {
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                bool hasExe =
                    (!string.IsNullOrEmpty(pf64) && File.Exists(Path.Combine(pf64, @"BraveSoftware\Brave-Browser\Application\brave.exe"))) ||
                    (!string.IsNullOrEmpty(pf86) && File.Exists(Path.Combine(pf86, @"BraveSoftware\Brave-Browser\Application\brave.exe"))) ||
                    (!string.IsNullOrEmpty(localAppData) && File.Exists(Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\Application\brave.exe")));
                if (hasExe)
                    return (true, "Brave Browser installation verified.");

                using var hkLm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = hkLm.OpenSubKey(@"SOFTWARE\Clients\StartMenuInternet\Brave", false);
                if (k != null)
                    return (true, "Brave Browser registration verified.");

                return (false, "Brave Browser is not installed on this device.");
            }
            catch
            {
                return (false, "Unable to verify Brave Browser installation.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckBatteryPresentApplicability()
        {
            var buildCheck = CheckMinBuildApplicability(22621, "Taskbar Battery Percentage");
            if (!buildCheck.IsApplicable)
                return buildCheck;

            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT BatteryStatus FROM Win32_Battery");
                using var results = searcher.Get();
                if (results.Count > 0)
                    return (true, "System battery detected.");
                return (false, "No system battery detected (desktop/AC-only chassis).");
            }
            catch
            {
                return (false, "Unable to detect system battery hardware.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckNtfsVolumeApplicability()
        {
            try
            {
                var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed);
                bool hasNtfs = drives.Any(d => string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase));
                return (hasNtfs, hasNtfs ? "Fixed NTFS volume detected." : "No active NTFS volumes detected on this machine.");
            }
            catch (Exception ex)
            {
                return (true, $"Volume check pass: {ex.Message}");
            }
        }

        private static (bool IsApplicable, string Reason) CheckMsmqApplicability()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\MSMQ", false);
                if (k != null) return (true, "Microsoft Message Queuing (MSMQ) subsystem detected.");
                return (false, "MSMQ subsystem is not installed on this Windows installation.");
            }
            catch
            {
                return (false, "MSMQ subsystem check unavailable.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckCoreParkingApplicability()
        {
            if (Environment.ProcessorCount <= 1)
                return (false, "Single-core processor detected; Core Parking is not applicable.");

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583", false);
                if (k != null) return (true, "Multi-core processor with configurable Core Parking power scheme detected.");

                return (false, "Core parking power settings key is not supported by current Windows power configuration.");
            }
            catch
            {
                return (false, "Core parking power settings key inaccessible.");
            }
        }

        
        private static (bool IsApplicable, string Reason) CheckLargeSystemCacheApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (hw.Memory.InstalledPhysicalGb < 16.0)
                    return (false, $"Requires at least 16 GB of physical RAM (Detected {hw.Memory.InstalledPhysicalGb:F1} GB).");
                return (true, "System has 16+ GB RAM suitable for expanded file system caching.");
            }
            catch
            {
                return (true, "Applicable on systems with adequate memory.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckDisablePagingExecutiveApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (hw.Memory.InstalledPhysicalGb < 16.0)
                    return (false, $"Requires at least 16 GB of physical RAM (Detected {hw.Memory.InstalledPhysicalGb:F1} GB) to prevent kernel pool exhaustion.");
                return (true, "System has 16+ GB RAM suitable for keeping kernel executive resident in physical memory.");
            }
            catch
            {
                return (true, "Applicable on systems with adequate memory.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckNtfsMemoryUsageApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (hw.Memory.InstalledPhysicalGb < 16.0)
                    return (false, $"Requires at least 16 GB of physical RAM (Detected {hw.Memory.InstalledPhysicalGb:F1} GB).");
                return (true, "System has 16+ GB RAM suitable for expanded NTFS paged-pool cache quota.");
            }
            catch
            {
                return (true, "Applicable on systems with adequate memory.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckHagsApplicability()
        {
            try
            {
                int osBuild = CanonicalSystemIdentity.GetWindowsIdentity().Build;
                if (osBuild <= 0) osBuild = Environment.OSVersion.Version.Build;
                if (osBuild < 19041)
                    return (false, $"Windows 10 Build 19041+ or Windows 11 required for Hardware Accelerated GPU Scheduling (detected build {osBuild}).");

                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", false);
                if (k == null) return (false, "GraphicsDrivers registry tree not found on this machine.");

                return (true, "Hardware Accelerated GPU Scheduling supported.");
            }
            catch (Exception ex)
            {
                return (false, $"HAGS check failed: {ex.Message}");
            }
        }

        private static (bool IsApplicable, string Reason) CheckGpuSchedulerApplicability()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var schedKey = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler", false);
                if (schedKey != null) return (true, "Graphics scheduler engine present and accessible.");

                return (false, "GraphicsDrivers\\Scheduler subkey is not supported or present in current display driver stack.");
            }
            catch (Exception ex)
            {
                return (false, $"GPU scheduler check failed: {ex.Message}");
            }
        }

        private static (bool IsApplicable, string Reason) CheckPagingExecApplicability()
        {
            try
            {
                var memBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
                bool has8Gb = memBytes >= (7L * 1024 * 1024 * 1024);
                return (has8Gb, has8Gb ? "Physical RAM is 8GB or greater." : "System has less than 8GB RAM; keeping paging executive enabled is recommended for low-memory stability.");
            }
            catch
            {
                return (true, "RAM check passed.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckBypassIoApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.Storage.HasNvmeDrive)
                    return (false, "BypassIO requires NVMe storage. SATA SSD / HDD storage cannot utilize BypassIO fast paths.");
                int osBuild = CanonicalSystemIdentity.GetWindowsIdentity().Build;
                if (osBuild <= 0) osBuild = Environment.OSVersion.Version.Build;
                if (osBuild < 22621)
                    return (false, $"BypassIO requires Windows 11 22H2 (Build 22621+); detected build {osBuild}.");
                return (true, "System has NVMe storage on Windows 11 supporting DirectStorage BypassIO.");
            }
            catch
            {
                return (false, "Unable to verify NVMe BypassIO storage prerequisites.");
            }
        }
        private static (bool IsApplicable, string Reason) CheckAmdProcessorApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.Cpu.IsAmd)
                    return (false, "Requires AMD Ryzen processor (Intel CPU detected).");
                return (true, "AMD Ryzen processor detected with CPPC preferred core capabilities.");
            }
            catch
            {
                return (false, "Unable to verify AMD processor prerequisites.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckIntelHeteroCpuApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.Cpu.IsIntel)
                    return (false, "Requires Intel Core processor (AMD CPU detected).");
                if (!hw.Cpu.IsHybridCpu)
                    return (false, "Requires Intel Hybrid Architecture with Performance and Efficient cores.");
                return (true, "Intel Hybrid processor with Thread Director scheduling detected.");
            }
            catch
            {
                return (false, "Unable to verify Intel Thread Director prerequisites.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckNvmeStorageApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.Storage.HasNvmeDrive)
                    return (false, "Requires NVMe solid-state storage (NVMe drive not detected).");
                return (true, "NVMe solid-state storage detected.");
            }
            catch
            {
                return (false, "Unable to verify NVMe storage prerequisites.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckNvmeOrSsdStorageApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.Storage.HasNvmeDrive && !hw.Storage.HasSataSsd)
                    return (false, "Requires solid-state storage (SSD/NVMe). Mechanical hard disk drives do not benefit from this configuration.");
                return (true, "Solid-state storage detected.");
            }
            catch
            {
                return (false, "Unable to verify solid-state storage prerequisites.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckDedicatedNvidiaGpuApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.HasNvidia)
                    return (false, "Requires NVIDIA GeForce graphics hardware (not detected on this PC).");
                return (true, "NVIDIA GeForce graphics hardware detected.");
            }
            catch
            {
                return (false, "Unable to verify NVIDIA GPU prerequisites.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckDedicatedAmdGpuApplicability()
        {
            try
            {
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                if (!hw.HasAmd)
                    return (false, "Requires AMD Radeon graphics hardware (not detected on this PC).");
                return (true, "AMD Radeon graphics hardware detected.");
            }
            catch
            {
                return (false, "Unable to verify AMD GPU prerequisites.");
            }
        }


        private static (bool IsRecommended, string Reason) CheckTdrRecommendation()
        {
            try
            {
                var procs = Process.GetProcesses();
                bool hasRendering = procs.Any(p =>
                {
                    string name = p.ProcessName.ToLowerInvariant();
                    return name.Contains("afterfx") || name.Contains("premiere") || name.Contains("resolve") ||
                           name.Contains("blender") || name.Contains("topaz");
                });

                if (hasRendering)
                    return (true, "Recommended for detected creative/rendering application to prevent premature TDR driver reset during heavy compute passes.");
                return (false, "Not recommended for general gaming or daily desktop use; 8s TDR delay will prolong screen freeze during driver recovery.");
            }
            catch
            {
                return (false, "TDR delay modification is reserved for heavy 3D/video rendering workloads.");
            }
        }

        private static (bool IsApplicable, string Reason) CheckServiceKeyExists(string subKey, string foundReason, string missingReason)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = baseKey.OpenSubKey(subKey, false);
                if (k != null) return (true, foundReason);
                return (false, missingReason);
            }
            catch
            {
                return (false, missingReason);
            }
        }

        private static bool IsRunningAsAdmin()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Robust Cross-PC Registry Access & Read-Back

        public static (RegistryKey? Key, RegistryView ResolvedView, string ErrorCode, string ErrorDetail) OpenTargetKeyWithPreflight(
            string root, string subKey, bool writable, RegistryView preferredView = RegistryView.Registry64)
        {
            var viewsToTry = new[] { preferredView, preferredView == RegistryView.Registry64 ? RegistryView.Registry32 : RegistryView.Registry64 };

            foreach (var view in viewsToTry)
            {
                try
                {
                    if (string.Equals(root, "HKCU", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1. If running under NT AUTHORITY\SYSTEM (Service), resolve active user profile in HKEY_USERS
                        if (IsRunningAsSystem())
                        {
                            var sids = GetInteractiveUserSids();
                            if (sids.Count > 0)
                            {
                                var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, view);
                                string primarySid = sids[0];
                                string userSubKey = $"{primarySid}\\{subKey}";

                                try
                                {
                                    var key = writable ? usersBase.CreateSubKey(userSubKey, true) : usersBase.OpenSubKey(userSubKey, false);
                                    if (key != null)
                                    {
                                        if (writable && sids.Count > 1)
                                        {
                                            for (int i = 1; i < sids.Count; i++)
                                            {
                                                try
                                                {
                                                    using var mirrorKey = usersBase.CreateSubKey($"{sids[i]}\\{subKey}", true);
                                                }
                                                catch { }
                                            }
                                        }
                                        return (key, view, "0x00000000", "Success via HKEY_USERS interactive SID");
                                    }
                                }
                                catch (UnauthorizedAccessException ex)
                                {
                                    return (null, view, "0x80070005", $"Access Denied opening HKCU\\{subKey}: {ex.Message}");
                                }
                                catch (Exception ex)
                                {
                                    return (null, view, "0x80004005", $"Error accessing HKEY_USERS: {ex.Message}");
                                }
                            }
                        }

                        // 2. Interactive user context (GUI or standard user)
                        try
                        {
                            var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                            var key = writable ? cuBase.CreateSubKey(subKey, true) : cuBase.OpenSubKey(subKey, false);
                            if (key != null) return (key, view, "0x00000000", "Success");
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            return (null, view, "0x80070005", $"Access Denied opening HKCU\\{subKey}: {ex.Message}");
                        }
                        catch (System.Security.SecurityException ex)
                        {
                            return (null, view, "0x80070005", $"Security error opening HKCU\\{subKey}: {ex.Message}");
                        }
                    }
                    else
                    {
                        // Local Machine hive via explicit RegistryView
                        try
                        {
                            var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                            var key = writable ? lmBase.CreateSubKey(subKey, true) : lmBase.OpenSubKey(subKey, false);
                            if (key != null) return (key, view, "0x00000000", "Success");
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            return (null, view, "0x80070005", $"Access Denied opening HKLM\\{subKey}: {ex.Message}");
                        }
                        catch (System.Security.SecurityException ex)
                        {
                            return (null, view, "0x80070005", $"Security error opening HKLM\\{subKey}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    return (null, view, "0x80004005", $"Exception opening base key: {ex.Message}");
                }
            }

            return (null, preferredView, "0x80070002", $"Registry key '{root}\\{subKey}' not found.");
        }

        private static DateTime GetSystemBootTimeUtc()
        {
            try
            {
                return DateTime.UtcNow - TimeSpan.FromMilliseconds((double)Environment.TickCount64);
            }
            catch
            {
                return DateTime.UtcNow;
            }
        }

        private static object ParseTargetValue(string targetStr, RegistryValueKind kind)
        {
            if (kind == RegistryValueKind.DWord)
            {
                string trimmed = targetStr.Trim();
                if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed.Substring(2);

                if (uint.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint uHex) &&
                    (targetStr.Contains("f", StringComparison.OrdinalIgnoreCase) || targetStr.Contains("x", StringComparison.OrdinalIgnoreCase)))
                {
                    return (int)uHex;
                }
                if (uint.TryParse(targetStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out uint uDec))
                {
                    return (int)uDec;
                }
                if (int.TryParse(targetStr, out int iDec))
                {
                    return iDec;
                }
                return 0;
            }
            else if (kind == RegistryValueKind.QWord)
            {
                if (long.TryParse(targetStr, out long qVal)) return qVal;
                if (ulong.TryParse(targetStr, out ulong uqVal)) return (long)uqVal;
                return 0L;
            }
            else if (kind == RegistryValueKind.String)
            {
                string s = targetStr.Trim();
                if (s.StartsWith("\"") && s.EndsWith("\"") && s.Length >= 2)
                {
                    s = s.Substring(1, s.Length - 2);
                }
                return s;
            }
            return targetStr;
        }

        private (bool Matches, string DisplayVal) EvaluateValue(RegistryTweakDefinition def, object? val)
        {
            if (val == null) return (false, "NOT CONFIGURED");

            string sVal = val.ToString() ?? "";
            bool isMatch = StateNormalizer.IsSatisfied(sVal, def.TargetValueStr);

            string display;
            if (sVal == "4294967295" || sVal == "-1" || (def.TargetValueStr.Equals("ffffffff", StringComparison.OrdinalIgnoreCase) && isMatch))
            {
                display = "0xFFFFFFFF (Disabled)";
            }
            else if (def.ValueKind == RegistryValueKind.String)
            {
                display = $"\"{sVal}\"";
            }
            else
            {
                display = sVal;
            }

            return (isMatch, display);
        }

        #endregion

        public async Task<RegistryTweakResponse> ReconcileStartupAsync()
        {
            return await Task.Run(() =>
            {
                var journalEntries = _journal.LoadEntries();
                var bootTime = GetSystemBootTimeUtc();

                foreach (var entry in journalEntries)
                {
                    var def = _tweakDatabase.FirstOrDefault(t => string.Equals(t.Id, entry.OptimizationId, StringComparison.OrdinalIgnoreCase));
                    if (def == null) continue;

                    var (key, _, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, def.PreferredView);
                    if (key != null)
                    {
                        using (key)
                        {
                            var liveVal = key.GetValue(def.ValueName);
                            var (matches, displayVal) = EvaluateValue(def, liveVal);
                            entry.CurrentValue = displayVal;

                            if (entry.RequiresReboot && (entry.ApplyState == "APPLIED_PENDING_REBOOT" || entry.VerificationState == "PENDING_REBOOT"))
                            {
                                if (bootTime > entry.Timestamp)
                                {
                                    if (matches)
                                    {
                                        entry.VerificationState = "VERIFIED";
                                        entry.ApplyState = "APPLIED";
                                        entry.RebootVerifiedTimestamp = DateTime.UtcNow;
                                    }
                                    else
                                    {
                                        entry.VerificationState = "VERIFICATION_FAILED";
                                    }
                                }
                            }
                            else if (entry.VerificationState == "VERIFIED" && !matches)
                            {
                                entry.VerificationState = "EXTERNALLY_CHANGED";
                            }

                            _journal.SaveEntry(entry);
                        }
                    }
                }

                return PlanRegistryTweakInternal();
            });
        }

        public async Task<RegistryTweakResponse> PlanRegistryTweakAsync()
        {
            return await Task.Run(() => PlanRegistryTweakInternal());
        }

        private List<RegistryTweakDefinition> GetUniqueOwnedTweaks()
        {
            var unique = new List<RegistryTweakDefinition>(_tweakDatabase.Count);
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var def in _tweakDatabase)
            {
                string canTarget = GlobalOptimizationRegistry.NormalizeTarget(
                    "SetRegistryValue",
                    $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");

                if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "RegistryIntelligence"))
                    continue;

                if (!seenTargets.Add(canTarget))
                    continue;

                unique.Add(def);
            }

            return unique;
        }

        private (bool Matches, string DisplayVal, bool TypeMatched) EvaluateKeyValueWithKind(RegistryTweakDefinition def, RegistryKey key)
        {
            var liveVal = key.GetValue(def.ValueName);
            if (liveVal == null)
                return (false, "NOT CONFIGURED", true);

            RegistryValueKind actualKind;
            try
            {
                actualKind = key.GetValueKind(def.ValueName);
            }
            catch
            {
                actualKind = def.ValueKind;
            }

            var (matches, displayVal) = EvaluateValue(def, liveVal);
            if (actualKind != def.ValueKind)
                return (false, $"{displayVal} (Type {actualKind}, expected {def.ValueKind})", false);

            return (matches, displayVal, true);
        }

        private (bool Verified, string DisplayVal) VerifyCommittedReadback(RegistryTweakDefinition def, RegistryView resolvedView)
        {
            var (verifyKey, _, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, resolvedView);
            if (verifyKey == null)
                return (false, "READBACK KEY UNREACHABLE");

            using (verifyKey)
            {
                var (matches, displayVal, typeMatched) = EvaluateKeyValueWithKind(def, verifyKey);
                return (matches && typeMatched, displayVal);
            }
        }

        private RegistryTweakResponse PlanRegistryTweakInternal()
        {
            var response = new RegistryTweakResponse { Success = true, Message = "Plan generated from authoritative live registry pre-flight." };
            var journalMap = _journal.LoadEntries().ToDictionary(x => x.OptimizationId, x => x, StringComparer.OrdinalIgnoreCase);
            var bootTime = GetSystemBootTimeUtc();
            bool isAdmin = IsRunningAsAdmin() || IsRunningAsSystem();
            string winVerStr = Environment.OSVersion.VersionString;

            var diagnosticsList = new List<RegistryDiagnosticEntry>();
            var uniqueTweaks = GetUniqueOwnedTweaks();

            int possibleCount = uniqueTweaks.Count;
            int applicableCount = 0;
            int recommendedCount = 0;
            int alreadyOptimizedCount = 0;
            int restartRequiredCount = 0;
            int pendingCount = 0;
            int notApplicableCount = 0;
            int unsupportedCount = 0;
            int blockedCount = 0;
            int attentionCount = 0;
            int failedCount = 0;

            foreach (var def in uniqueTweaks)
            {
                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                var dto = new RegistryTweakDto
                {
                    Id = def.Id,
                    Name = def.Name,
                    Description = def.Description,
                    Category = def.Category,
                    RiskLevel = def.RiskLevel,
                    DefaultValue = def.DefaultValueStr,
                    TargetValue = string.IsNullOrEmpty(def.DisplayTargetStr) ? def.TargetValueStr : def.DisplayTargetStr,
                    RootKey = def.RootKey,
                    SubKey = def.SubKey,
                    ValueName = def.ValueName,
                    ValueType = def.ValueKind == RegistryValueKind.DWord ? "REG_DWORD" : (def.ValueKind == RegistryValueKind.QWord ? "REG_QWORD" : "REG_SZ"),
                    SupportedOS = def.SupportedOS,
                    HardwarePrerequisites = def.HardwarePrerequisites,
                    RequiresAdmin = def.RequiresAdmin,
                    RequiresReboot = def.RequiresRestart,
                    RollbackSupported = true,
                    MissingBehavior = def.MissingBehavior.ToString(),
                    RegistryView = def.PreferredView.ToString(),
                    PermissionState = isAdmin ? "Elevated (Admin/Service)" : "Standard User"
                };

                // 0. Kernel & Security Safety Policy Pre-Flight
                var (isProtected, protectReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
                if (isProtected)
                {
                    dto.Applicability = "PROTECTED_BY_POLICY";
                    dto.Status = "BLOCKED";
                    dto.CurrentValue = "PROTECTED";
                    dto.ApplicabilityReason = protectReason;
                    dto.VerificationState = "BLOCKED";
                    dto.ErrorCode = "0x80070005";
                    dto.DiagnosticsDetail = protectReason;
                    blockedCount++;
                    response.Tweaks.Add(dto);
                    diagnosticsList.Add(CreateDiagEntry(def, dto, "BLOCKED_BY_POLICY"));
                    continue;
                }

                // 1. OS & Build compatibility pre-flight
                if (!IsWindowsVersionSupported(def.SupportedOS))
                {
                    dto.Applicability = "UNSUPPORTED";
                    dto.Status = "UNSUPPORTED";
                    dto.CurrentValue = "UNSUPPORTED OS BUILD";
                    dto.ApplicabilityReason = $"Requires {def.SupportedOS}. Current OS: {winVerStr}";
                    dto.VerificationState = "NOT_APPLICABLE";
                    dto.ErrorCode = "0x80070032";
                    dto.DiagnosticsDetail = "OS Version requirement not satisfied.";
                    unsupportedCount++;
                    response.Tweaks.Add(dto);

                    diagnosticsList.Add(CreateDiagEntry(def, dto, "SKIPPED_UNSUPPORTED"));
                    continue;
                }

                // 2. Custom Applicability Check (Hardware / Services / Volumes / Subsystems)
                if (def.CustomApplicability != null)
                {
                    var (appOk, appReason) = def.CustomApplicability();
                    if (!appOk)
                    {
                        dto.Applicability = "NOT_APPLICABLE";
                        dto.Status = "NOT APPLICABLE";
                        dto.CurrentValue = "NOT APPLICABLE ON THIS PC";
                        dto.ApplicabilityReason = appReason;
                        dto.VerificationState = "NOT_APPLICABLE";
                        dto.ErrorCode = "0x00000000";
                        dto.DiagnosticsDetail = appReason;

                        notApplicableCount++;
                        response.Tweaks.Add(dto);
                        diagnosticsList.Add(CreateDiagEntry(def, dto, "SKIPPED_NOT_APPLICABLE"));
                        continue;
                    }
                    dto.ApplicabilityReason = appReason;
                }

                // 2.5 Authoritative Global Applied-State Pre-flight
                var globalStatus = GlobalAppliedStateManager.Instance.EvaluateTargetState(canTarget, def.TargetValueStr, out var observedVal);
                if (!string.IsNullOrWhiteSpace(observedVal))
                {
                    dto.CurrentValue = observedVal;
                }

                if (globalStatus == GlobalAppliedStatus.ALREADY_APPLIED || globalStatus == GlobalAppliedStatus.ALREADY_OPTIMAL || globalStatus == GlobalAppliedStatus.ACTIVE_PROFILE)
                {
                    dto.Applicability = "ALREADY_OPTIMAL";
                    dto.Status = "ALREADY OPTIMIZED";
                    dto.VerificationState = "VERIFIED";
                    dto.ApplicabilityReason = globalStatus == GlobalAppliedStatus.ALREADY_APPLIED
                        ? "Previously applied by ERROR OPTIMIZER and verified in live registry."
                        : "Current registry value already matches optimal target.";
                    dto.ErrorCode = "0x00000000";
                    dto.DiagnosticsDetail = "Target state verified optimal.";
                    alreadyOptimizedCount++;
                    applicableCount++;
                    response.Tweaks.Add(dto);
                    diagnosticsList.Add(CreateDiagEntry(def, dto, dto.Applicability));
                    continue;
                }
                else if (globalStatus == GlobalAppliedStatus.CONFIGURATION_CHANGED || globalStatus == GlobalAppliedStatus.EXTERNALLY_MODIFIED)
                {
                    dto.Status = "EXTERNALLY CHANGED";
                    dto.Applicability = "APPLICABLE";
                }

                // 3. Target Key Read-Only Pre-Flight (Do not open writable during plan)
                var (readKey, resolvedView, readErrCode, readErrDetail) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, def.PreferredView);
                dto.RegistryView = resolvedView.ToString();

                if (readKey == null)
                {
                    if (def.MissingBehavior == MissingValueBehavior.SafeToCreate)
                    {
                        dto.CurrentValue = "NOT CONFIGURED (Default)";
                        dto.Applicability = "APPLICABLE";
                        dto.Status = "RECOMMENDED";
                        dto.VerificationState = "UNVERIFIED";
                        dto.ErrorCode = "0x00000000";
                        dto.DiagnosticsDetail = "Target key absent but supported and safe to create.";
                        applicableCount++;
                        recommendedCount++;
                        pendingCount++;
                    }
                    else
                    {
                        dto.CurrentValue = "KEY NOT PRESENT";
                        dto.Applicability = "NOT_APPLICABLE";
                        dto.Status = "NOT APPLICABLE";
                        dto.ApplicabilityReason = $"Subsystem key does not exist on this machine: {readErrDetail}";
                        dto.VerificationState = "NOT_APPLICABLE";
                        dto.ErrorCode = readErrCode;
                        dto.DiagnosticsDetail = readErrDetail;
                        notApplicableCount++;
                    }

                    response.Tweaks.Add(dto);
                    diagnosticsList.Add(CreateDiagEntry(def, dto, dto.Applicability));
                    continue;
                }

                // 4. Live Value Evaluation & State Verification
                using (readKey)
                {
                    var liveVal = readKey.GetValue(def.ValueName);
                    
                    if (liveVal == null)
                    {
                        if (def.MissingBehavior == MissingValueBehavior.SafeToCreate)
                        {
                            dto.CurrentValue = "NOT SET (Default)";
                            dto.Applicability = "APPLICABLE";
                            dto.Status = "RECOMMENDED";
                            dto.VerificationState = "UNVERIFIED";
                            dto.ErrorCode = "0x00000000";
                            dto.DiagnosticsDetail = "Value not set; Windows uses system default.";
                            applicableCount++;
                            recommendedCount++;
                            pendingCount++;
                        }
                        else
                        {
                            dto.CurrentValue = "NOT CONFIGURED";
                            dto.Applicability = "NOT_APPLICABLE";
                            dto.Status = "NOT APPLICABLE";
                            dto.ApplicabilityReason = "Value does not exist on this subsystem.";
                            dto.VerificationState = "NOT_APPLICABLE";
                            dto.ErrorCode = "0x00000000";
                            dto.DiagnosticsDetail = "Subsystem value absent.";
                            notApplicableCount++;
                        }
                    }
                    else
                    {
                        var (matches, displayVal, _) = EvaluateKeyValueWithKind(def, readKey);
                        dto.CurrentValue = displayVal;

                        journalMap.TryGetValue(def.Id, out var journalEntry);
                        dto.BeforeValue = journalEntry?.BeforeValue ?? def.DefaultValueStr;

                        if (matches)
                        {
                            if (journalEntry != null && def.RequiresRestart && (journalEntry.ApplyState == "APPLIED_PENDING_REBOOT" || journalEntry.VerificationState == "PENDING_REBOOT"))
                            {
                                if (bootTime > journalEntry.Timestamp)
                                {
                                    journalEntry.VerificationState = "VERIFIED";
                                    journalEntry.ApplyState = "APPLIED";
                                    journalEntry.RebootVerifiedTimestamp = DateTime.UtcNow;
                                    _journal.SaveEntry(journalEntry);

                                    dto.Applicability = "ALREADY_OPTIMAL";
                                    dto.Status = "ALREADY OPTIMIZED";
                                    dto.VerificationState = "VERIFIED";
                                    dto.ApplicabilityReason = "Optimal value verified following system reboot.";
                                    dto.ErrorCode = "0x00000000";
                                    dto.DiagnosticsDetail = "Target state fully verified after reboot.";
                                    alreadyOptimizedCount++;
                                    applicableCount++;
                                }
                                else
                                {
                                    dto.Applicability = "APPLICABLE";
                                    dto.Status = "RESTART REQUIRED";
                                    dto.VerificationState = "PENDING_REBOOT";
                                    dto.ApplicabilityReason = "Value written to registry; system restart required for full kernel effect.";
                                    dto.ErrorCode = "0x00000000";
                                    dto.DiagnosticsDetail = "Target state written; reboot pending.";
                                    applicableCount++;
                                    restartRequiredCount++;
                                }
                            }
                            else
                            {
                                dto.Applicability = "ALREADY_OPTIMAL";
                                dto.Status = "ALREADY OPTIMIZED";
                                dto.VerificationState = "VERIFIED";
                                dto.ApplicabilityReason = "Current registry value already matches optimal target.";
                                dto.ErrorCode = "0x00000000";
                                dto.DiagnosticsDetail = "Target state fully verified.";
                                alreadyOptimizedCount++;
                                applicableCount++;
                            }
                        }
                        else
                        {
                            dto.Applicability = "APPLICABLE";
                            dto.Status = (journalEntry != null && journalEntry.VerificationState == "VERIFIED") ? "EXTERNALLY CHANGED" : "RECOMMENDED";
                            dto.VerificationState = "UNVERIFIED";
                            dto.ErrorCode = "0x00000000";
                            dto.DiagnosticsDetail = "Key is applicable and ready to be optimized.";
                            applicableCount++;
                            recommendedCount++;
                            pendingCount++;
                        }
                    }
                }

                response.Tweaks.Add(dto);
                diagnosticsList.Add(CreateDiagEntry(def, dto, dto.Applicability));
            }

            response.TotalCount = possibleCount;
            response.ApplicableCount = applicableCount;
            response.RecommendedCount = recommendedCount;
            response.AlreadyOptimizedCount = alreadyOptimizedCount;
            response.RestartRequiredCount = restartRequiredCount;
            response.PendingCount = pendingCount;
            response.NotApplicableCount = notApplicableCount;
            response.UnsupportedCount = unsupportedCount;
            response.BlockedCount = blockedCount;
            response.AttentionCount = attentionCount;
            response.FailedCount = failedCount;

            _journal.SaveDiagnostics(diagnosticsList);

            return response;
        }

        private static RegistryDiagnosticEntry CreateDiagEntry(RegistryTweakDefinition def, RegistryTweakDto dto, string result)
        {
            return new RegistryDiagnosticEntry
            {
                OptimizationId = def.Id,
                Name = def.Name,
                Hive = def.RootKey,
                SubKey = def.SubKey,
                ValueName = def.ValueName,
                RequiredType = dto.ValueType,
                CurrentValue = dto.CurrentValue,
                TargetValue = def.TargetValueStr,
                WindowsBuild = Environment.OSVersion.VersionString,
                RegistryView = dto.RegistryView,
                PermissionState = dto.PermissionState,
                ApplicabilityResult = dto.Applicability,
                Status = dto.Status,
                VerificationState = dto.VerificationState,
                ErrorCode = dto.ErrorCode,
                DiagnosticDetail = dto.DiagnosticsDetail,
                Timestamp = DateTime.UtcNow
            };
        }

        public async Task<(bool Success, string Message, string Status, int AppliedCount, int VerifiedCount, int RestartRequiredCount, int FailedCount)> ApplyRegistryTweaksAsync(List<string> tweakIds)
        {
            return await Task.Run(() =>
            {
                int appliedCount = 0;
                int verifiedCount = 0;
                int restartRequiredCount = 0;
                int failedCount = 0;
                int skippedCount = 0;
                int blockedCount = 0;

                // 1. Resolve candidates strictly according to canonical ownership & applicability
                var ownedTweaks = GetUniqueOwnedTweaks();
                List<RegistryTweakDefinition> candidates;
                if (tweakIds == null || tweakIds.Count == 0)
                {
                    // Automatic Normal Mode: filter strictly to applicable tweaks
                    candidates = ownedTweaks.Where(def =>
                    {
                        string canTgt = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                        if (OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTgt).IsBlocked) return false;
                        if (!IsWindowsVersionSupported(def.SupportedOS)) return false;
                        if (def.CustomApplicability != null && !def.CustomApplicability().IsApplicable) return false;
                        return true;
                    }).ToList();
                }
                else
                {
                    // Explicit Selection: only include requested IDs owned by Registry Intelligence
                    candidates = ownedTweaks.Where(def => tweakIds.Contains(def.Id, StringComparer.OrdinalIgnoreCase)).ToList();
                }

                foreach (var def in candidates)
                {
                    string canTgt = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                    if (OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTgt).IsBlocked)
                    {
                        blockedCount++;
                        continue;
                    }

                    // Pre-flight check
                    if (!IsWindowsVersionSupported(def.SupportedOS))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (def.CustomApplicability != null)
                    {
                        var (appOk, _) = def.CustomApplicability();
                        if (!appOk)
                        {
                            skippedCount++;
                            continue;
                        }
                    }

                    try
                    {
                        // 2. Pre-flight Read: Check if already optimal
                        var (readKey, resolvedView, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, def.PreferredView);
                        if (readKey == null && def.MissingBehavior != MissingValueBehavior.SafeToCreate)
                        {
                            // Not applicable on this machine (subsystem key missing)
                            skippedCount++;
                            continue;
                        }

                        if (readKey != null)
                        {
                            using (readKey)
                            {
                                var (alreadyDone, currentDisplay, _) = EvaluateKeyValueWithKind(def, readKey);
                                if (alreadyDone)
                                {
                                    var optEntry = new RegistryTransactionEntry
                                    {
                                        OptimizationId = def.Id,
                                        Hive = def.RootKey,
                                        Path = def.SubKey,
                                        ValueName = def.ValueName,
                                        ValueType = def.ValueKind.ToString(),
                                        BeforeValue = currentDisplay,
                                        TargetValue = def.TargetValueStr,
                                        CurrentValue = currentDisplay,
                                        Applicability = "ALREADY_OPTIMAL",
                                        ApplyState = "ALREADY_OPTIMIZED",
                                        VerificationState = "VERIFIED",
                                        RegistryView = resolvedView.ToString(),
                                        ErrorCode = "0x00000000",
                                        Timestamp = DateTime.UtcNow
                                    };
                                    _journal.SaveEntry(optEntry);
                                    continue;
                                }
                            }
                        }

                        // 3. Open Writable Key with Explicit View
                        var (key, writeView, errCode, errDetail) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                        if (key == null)
                        {
                            if (errCode == "0x80070005")
                            {
                                blockedCount++;
                                var blockEntry = new RegistryTransactionEntry
                                {
                                    OptimizationId = def.Id,
                                    Hive = def.RootKey,
                                    Path = def.SubKey,
                                    ValueName = def.ValueName,
                                    ValueType = def.ValueKind.ToString(),
                                    TargetValue = def.TargetValueStr,
                                    ApplyState = "BLOCKED",
                                    VerificationState = "BLOCKED",
                                    RegistryView = writeView.ToString(),
                                    ErrorCode = errCode,
                                    ErrorMessage = $"Access Denied: {errDetail}",
                                    Timestamp = DateTime.UtcNow
                                };
                                _journal.SaveEntry(blockEntry);
                            }
                            else
                            {
                                failedCount++;
                                var failEntry = new RegistryTransactionEntry
                                {
                                    OptimizationId = def.Id,
                                    Hive = def.RootKey,
                                    Path = def.SubKey,
                                    ValueName = def.ValueName,
                                    ValueType = def.ValueKind.ToString(),
                                    TargetValue = def.TargetValueStr,
                                    ApplyState = "FAILED",
                                    VerificationState = "VERIFICATION_FAILED",
                                    RegistryView = writeView.ToString(),
                                    ErrorCode = errCode,
                                    ErrorMessage = errDetail,
                                    Timestamp = DateTime.UtcNow
                                };
                                _journal.SaveEntry(failEntry);
                            }
                            continue;
                        }

                        using (key)
                        {
                            // 4. Backup Original Value
                            var old = key.GetValue(def.ValueName);
                            var oldKind = old != null ? key.GetValueKind(def.ValueName) : def.ValueKind;
                            string oldStr = old == null ? "VALUE DID NOT EXIST" : BackupManager.FormatRegistryValue(old);
                            string ownerTag = $"AntiGravity.RegistryTweak.{def.Id}";
                            _backupManager.BackupRegistryValue(ownerTag, $"{def.RootKey}\\{def.SubKey}", def.ValueName, oldStr, oldKind.ToString(), def.TargetValueStr, $"Backup of {def.Name}");

                            // 5. Parse & Write Target Value with exact type
                            object valObj = ParseTargetValue(def.TargetValueStr, def.ValueKind);
                            key.SetValue(def.ValueName, valObj, def.ValueKind);
                            try { key.Flush(); } catch { }

                            // 6. IMMEDIATE REAL PERSISTED READ-BACK VERIFICATION (Fresh handle + ValueKind check)
                            var (verified, displayAfter) = VerifyCommittedReadback(def, writeView);

                            var entry = new RegistryTransactionEntry
                            {
                                OptimizationId = def.Id,
                                Hive = def.RootKey,
                                Path = def.SubKey,
                                ValueName = def.ValueName,
                                ValueType = def.ValueKind.ToString(),
                                BeforeValue = oldStr,
                                TargetValue = def.TargetValueStr,
                                CurrentValue = displayAfter,
                                Applicability = "APPLICABLE",
                                RequiresReboot = def.RequiresRestart,
                                RegistryView = writeView.ToString(),
                                ErrorCode = verified ? "0x00000000" : "0x80004005",
                                Timestamp = DateTime.UtcNow
                            };

                            if (verified)
                            {
                                appliedCount++;
                                if (def.RequiresRestart)
                                {
                                    entry.ApplyState = "APPLIED_PENDING_REBOOT";
                                    entry.VerificationState = "PENDING_REBOOT";
                                    restartRequiredCount++;
                                }
                                else
                                {
                                    entry.ApplyState = "APPLIED";
                                    entry.VerificationState = "VERIFIED";
                                    verifiedCount++;
                                }
                            }
                            else
                            {
                                entry.ApplyState = "FAILED";
                                entry.VerificationState = "VERIFICATION_FAILED";
                                entry.ErrorMessage = $"Read-back mismatch: Expected '{def.TargetValueStr}', got '{displayAfter}'.";
                                failedCount++;
                            }

                            _journal.SaveEntry(entry);
                        }
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        var errEntry = new RegistryTransactionEntry
                        {
                            OptimizationId = def.Id,
                            Hive = def.RootKey,
                            Path = def.SubKey,
                            ValueName = def.ValueName,
                            TargetValue = def.TargetValueStr,
                            ApplyState = "FAILED",
                            VerificationState = "VERIFICATION_FAILED",
                            ErrorCode = "0x80004005",
                            ErrorMessage = ex.Message,
                            Timestamp = DateTime.UtcNow
                        };
                        _journal.SaveEntry(errEntry);
                    }
                }

                bool isSuccess = failedCount == 0;
                string status = failedCount > 0 ? (appliedCount > 0 ? "PARTIAL_SUCCESS" : "FAILED")
                                                : (restartRequiredCount > 0 ? "RESTART_REQUIRED" : "SUCCESS");

                string msg = isSuccess
                    ? (appliedCount == 0 && verifiedCount > 0 
                        ? $"{verifiedCount} ALREADY OPTIMAL • 0 CHANGES NEEDED" 
                        : (restartRequiredCount > 0 
                            ? $"{appliedCount} APPLIED & VERIFIED ({restartRequiredCount} RESTART REQUIRED)" 
                            : $"{appliedCount} APPLIED & VERIFIED"))
                    : $"{appliedCount} APPLIED • {failedCount} FAILED";

                return (isSuccess, msg, status, appliedCount, verifiedCount, restartRequiredCount, failedCount);
            });
        }

        public async Task<RegistryTweakExecutionResponse> ExecuteRegistryTweaksAsync(List<string> tweakIds)
        {
            return await Task.Run(() =>
            {
                var ownedTweaks = GetUniqueOwnedTweaks();
                var tweaksToApply = (tweakIds == null || tweakIds.Count == 0)
                    ? ownedTweaks
                    : ownedTweaks.Where(t => tweakIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList();

                string regTxId = $"reg-tx-{Guid.NewGuid():N}";
                try
                {
                    var snapshot = _backupManager.CreateApplicationSnapshot("Registry Intelligence Backup", $"Backup before applying {tweaksToApply.Count} registry tweaks");
                    regTxId = snapshot.TransactionId;
                }
                catch { }

                var response = new RegistryTweakExecutionResponse
                {
                    RequestedCount = tweaksToApply.Count,
                    TransactionId = regTxId
                };

                foreach (var def in tweaksToApply)
                {
                    var op = new RegistryTweakOperationResult
                    {
                        Id = def.Id,
                        Title = def.Name,
                        TargetValue = def.TargetValueStr,
                        Hive = def.RootKey,
                        KeyPath = def.SubKey,
                        ValueName = def.ValueName,
                        RequestedValue = def.TargetValueStr
                    };

                    // Pre-flight Safety, OS & Custom Applicability checks
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                    var (isProtected, protectReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
                    if (isProtected)
                    {
                        op.Skipped = true;
                        op.Status = "skipped";
                        op.State = "BLOCKED";
                        op.Reason = protectReason;
                        op.Detail = protectReason;
                        op.VerificationResult = "BLOCKED";
                        response.SkippedCount++;
                        response.Operations.Add(op);
                        continue;
                    }

                    if (!IsWindowsVersionSupported(def.SupportedOS))
                    {
                        op.Skipped = true;
                        op.Status = "skipped";
                        op.State = "UNSUPPORTED";
                        op.Reason = $"Requires {def.SupportedOS}.";
                        op.Detail = op.Reason;
                        op.VerificationResult = "SKIPPED";
                        response.SkippedCount++;
                        response.Operations.Add(op);
                        continue;
                    }

                    if (def.CustomApplicability != null)
                    {
                        var (appOk, appReason) = def.CustomApplicability();
                        if (!appOk)
                        {
                            op.Skipped = true;
                            op.Status = "skipped";
                            op.State = "NOT_APPLICABLE";
                            op.Reason = appReason;
                            op.Detail = appReason;
                            op.VerificationResult = "SKIPPED";
                            response.SkippedCount++;
                            response.Operations.Add(op);
                            continue;
                        }
                    }

                    // Authoritative Global Ownership & Live State Execution Gating
                    if (!GlobalAppliedStateManager.Instance.CanExecute("RegistryIntelligence", canTarget, def.TargetValueStr, out string rejReason))
                    {
                        bool isAlreadyOptRejection =
                            rejReason.Contains("already optimal", StringComparison.OrdinalIgnoreCase) ||
                            rejReason.Contains("already verified", StringComparison.OrdinalIgnoreCase);

                        if (isAlreadyOptRejection)
                        {
                            op.AlreadyDesired = true;
                            op.ReadbackVerified = true;
                            op.WriteAttempted = false;
                            op.WriteSucceeded = false;
                            op.Status = "succeeded";
                            op.State = "ALREADY_OPTIMAL";
                            op.VerificationResult = "ALREADY_OPTIMAL";
                            op.Verification = "Already configured to optimal target value";
                            op.Reason = rejReason;
                            op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | State: ALREADY OPTIMIZED ({rejReason})";
                            response.AlreadyDesiredCount++;
                        }
                        else
                        {
                            op.WriteAttempted = false;
                            op.WriteSucceeded = false;
                            op.ReadbackVerified = false;
                            op.Status = "failed";
                            op.State = "REJECTED";
                            op.VerificationResult = "REJECTED";
                            op.FailureReason = rejReason;
                            op.Reason = rejReason;
                            op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | Rejected: {rejReason}";
                            response.FailedCount++;
                        }
                        response.AttemptedCount++;
                        response.Operations.Add(op);
                        continue;
                    }

                    try
                    {
                        var (readKey, resolvedView, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, def.PreferredView);
                        if (readKey == null && def.MissingBehavior != MissingValueBehavior.SafeToCreate)
                        {
                            op.Skipped = true;
                            op.Status = "skipped";
                            op.State = "SKIPPED";
                            op.Reason = "Subsystem key not present on this machine.";
                            op.WriteAttempted = false;
                            op.WriteSucceeded = false;
                            op.VerificationResult = "SKIPPED";
                            op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Key not present on this machine";
                            response.SkippedCount++;
                            response.Operations.Add(op);
                            continue;
                        }

                        if (readKey != null)
                        {
                            using (readKey)
                            {
                                var (alreadyDone, currentDisplay, _) = EvaluateKeyValueWithKind(def, readKey);
                                op.CurrentValue = currentDisplay;
                                op.OriginalValue = currentDisplay;
                                op.ReadbackValue = currentDisplay;

                                if (alreadyDone)
                                {
                                    op.AlreadyDesired = true;
                                    op.ReadbackVerified = true;
                                    op.WriteAttempted = false;
                                    op.WriteSucceeded = false;
                                    op.Status = "succeeded";
                                    op.State = "ALREADY_OPTIMAL";
                                    op.VerificationResult = "ALREADY_OPTIMAL";
                                    op.Verification = $"Already configured to optimal target value ({currentDisplay})";
                                    op.Reason = $"Value already optimal: current value '{currentDisplay}' matches target '{def.TargetValueStr}'";
                                    op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | Readback: {currentDisplay} | State: ALREADY OPTIMIZED";
                                    response.AttemptedCount++;
                                    response.AlreadyDesiredCount++;
                                    response.VerifiedCount++;

                                    var optEntry = new RegistryTransactionEntry
                                    {
                                        OptimizationId = def.Id,
                                        Hive = def.RootKey,
                                        Path = def.SubKey,
                                        ValueName = def.ValueName,
                                        ValueType = def.ValueKind.ToString(),
                                        BeforeValue = currentDisplay,
                                        TargetValue = def.TargetValueStr,
                                        CurrentValue = currentDisplay,
                                        Applicability = "ALREADY_OPTIMAL",
                                        ApplyState = "ALREADY_OPTIMIZED",
                                        VerificationState = "VERIFIED",
                                        RegistryView = resolvedView.ToString(),
                                        ErrorCode = "0x00000000",
                                        Timestamp = DateTime.UtcNow
                                    };
                                    _journal.SaveEntry(optEntry);
                                    response.Operations.Add(op);
                                    continue;
                                }
                            }
                        }

                        var (key, writeView, errCode, errDetail) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                        if (key == null)
                        {
                            response.AttemptedCount++;
                            response.FailedCount++;
                            op.Failed = true;
                            op.Status = "failed";
                            op.State = errCode == "0x80070005" ? "BLOCKED" : "FAILED";
                            op.FailureReason = errCode == "0x80070005" ? $"Access Denied: {errDetail}" : errDetail;
                            op.Reason = op.FailureReason;
                            op.WriteAttempted = true;
                            op.WriteSucceeded = false;
                            op.VerificationResult = "VERIFICATION_FAILED";
                            op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | Failed to open writable key: {op.FailureReason}";

                            var failEntry = new RegistryTransactionEntry
                            {
                                OptimizationId = def.Id,
                                Hive = def.RootKey,
                                Path = def.SubKey,
                                ValueName = def.ValueName,
                                ValueType = def.ValueKind.ToString(),
                                TargetValue = def.TargetValueStr,
                                ApplyState = op.State,
                                VerificationState = "VERIFICATION_FAILED",
                                RegistryView = writeView.ToString(),
                                ErrorCode = errCode,
                                ErrorMessage = errDetail,
                                Timestamp = DateTime.UtcNow
                            };
                            _journal.SaveEntry(failEntry);
                            response.Operations.Add(op);
                            continue;
                        }

                        using (key)
                        {
                            var old = key.GetValue(def.ValueName);
                            var oldKind = old != null ? key.GetValueKind(def.ValueName) : def.ValueKind;
                            string oldStr = old == null ? "VALUE DID NOT EXIST" : BackupManager.FormatRegistryValue(old);
                            op.OriginalValue = oldStr;
                            string ownerTag = $"AntiGravity.RegistryTweak.{def.Id}";
                            _backupManager.BackupRegistryValue(ownerTag, $"{def.RootKey}\\{def.SubKey}", def.ValueName, oldStr, oldKind.ToString(), def.TargetValueStr, $"Backup of {def.Name}");

                            op.WriteAttempted = true;
                            object valObj = ParseTargetValue(def.TargetValueStr, def.ValueKind);
                            key.SetValue(def.ValueName, valObj, def.ValueKind);
                            try { key.Flush(); } catch { }

                            var (verified, displayAfter) = VerifyCommittedReadback(def, writeView);
                            op.CurrentValue = displayAfter;
                            op.ReadbackValue = displayAfter;
                            op.WriteSucceeded = verified;

                            var entry = new RegistryTransactionEntry
                            {
                                OptimizationId = def.Id,
                                Hive = def.RootKey,
                                Path = def.SubKey,
                                ValueName = def.ValueName,
                                ValueType = def.ValueKind.ToString(),
                                BeforeValue = oldStr,
                                TargetValue = def.TargetValueStr,
                                CurrentValue = displayAfter,
                                Applicability = "APPLICABLE",
                                RequiresReboot = def.RequiresRestart,
                                RegistryView = writeView.ToString(),
                                ErrorCode = verified ? "0x00000000" : "0x80004005",
                                Timestamp = DateTime.UtcNow
                            };

                            response.AttemptedCount++;
                            if (verified)
                            {
                                response.AppliedCount++;
                                op.Applied = true;
                                op.ReadbackVerified = true;
                                op.RollbackAvailable = true;
                                op.Status = "succeeded";
                                op.VerificationResult = "VERIFIED";
                                op.Verification = $"Confirmed in registry via readback: {displayAfter}";
                                op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | Original: {oldStr} | Applied: {def.TargetValueStr} | Readback: {displayAfter}";

                                if (def.RequiresRestart)
                                {
                                    entry.ApplyState = "APPLIED_PENDING_REBOOT";
                                    entry.VerificationState = "PENDING_REBOOT";
                                    response.RestartRequiredCount++;
                                    op.State = "APPLIED_PENDING_REBOOT";
                                    op.Reason = "Optimization applied; restart required to activate";
                                }
                                else
                                {
                                    entry.ApplyState = "APPLIED";
                                    entry.VerificationState = "VERIFIED";
                                    response.VerifiedCount++;
                                    op.State = "APPLIED";
                                }

                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    def.Id,
                                    "RegistryIntelligence",
                                    "RegistryIntelligence",
                                    oldStr,
                                    def.TargetValueStr,
                                    verified: true,
                                    rollbackAvailable: true,
                                    regTxId,
                                    "SetRegistryValue");
                            }
                            else
                            {
                                entry.ApplyState = "FAILED";
                                entry.VerificationState = "VERIFICATION_FAILED";
                                entry.ErrorMessage = $"Read-back mismatch: Expected '{def.TargetValueStr}', got '{displayAfter}'.";
                                response.FailedCount++;
                                op.Failed = true;
                                op.Status = "failed";
                                op.State = "FAILED";
                                op.VerificationResult = "VERIFICATION_FAILED";
                                op.FailureReason = entry.ErrorMessage;
                                op.Reason = entry.ErrorMessage;
                                op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Value: {def.ValueName} | Original: {oldStr} | Expected: {def.TargetValueStr} | Got: {displayAfter}";
                            }

                            _journal.SaveEntry(entry);
                            response.Operations.Add(op);
                        }
                    }
                    catch (Exception ex)
                    {
                        response.AttemptedCount++;
                        response.FailedCount++;
                        op.Failed = true;
                        op.Status = "failed";
                        op.State = "FAILED";
                        op.VerificationResult = "VERIFICATION_FAILED";
                        op.FailureReason = ex.Message;
                        op.Reason = ex.Message;
                        op.Detail = $"Hive: {def.RootKey} | Key: {def.SubKey} | Exception: {ex.Message}";
                        response.Operations.Add(op);
                    }
                }

                if (response.Operations.Count == 0 || (response.AppliedCount == 0 && response.AlreadyDesiredCount == 0))
                {
                    response.Success = false;
                    response.Status = "NO_ELIGIBLE_OPERATIONS";
                    response.Message = "NO ELIGIBLE REGISTRY OPTIMIZATIONS";
                }
                else
                {
                    response.Success = response.FailedCount == 0;
                    response.Status = response.FailedCount > 0
                        ? (response.AppliedCount > 0 ? "PARTIAL_SUCCESS" : "FAILED")
                        : (response.RestartRequiredCount > 0 ? "RESTART_REQUIRED" : "SUCCESS");

                    response.Message = response.Success
                        ? (response.AppliedCount == 0
                            ? $"{response.AlreadyDesiredCount} ALREADY OPTIMAL • 0 NEW WRITES REQUIRED"
                            : (response.RestartRequiredCount > 0
                                ? $"{response.AppliedCount} APPLIED & VERIFIED • {response.AlreadyDesiredCount} ALREADY OPTIMAL ({response.RestartRequiredCount} RESTART REQUIRED)"
                                : (response.AlreadyDesiredCount > 0
                                    ? $"{response.AppliedCount} APPLIED & VERIFIED • {response.AlreadyDesiredCount} ALREADY OPTIMAL"
                                    : $"{response.AppliedCount} APPLIED & VERIFIED")))
                        : $"{response.AppliedCount} APPLIED • {response.FailedCount} FAILED";
                }

                return response;
            });
        }

        public async Task<(bool Success, string Message, string Status, int RestoredCount, int FailedCount)> RestoreRegistryTweaksAsync(List<string> tweakIds)
        {
            return await Task.Run(() =>
            {
                var ownedTweaks = GetUniqueOwnedTweaks();
                var tweaksToRestore = (tweakIds == null || tweakIds.Count == 0)
                    ? ownedTweaks
                    : ownedTweaks.Where(t => tweakIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList();

                int restoredCount = 0;
                int failedCount = 0;
                var journalMap = _journal.LoadEntries().ToDictionary(x => x.OptimizationId, x => x, StringComparer.OrdinalIgnoreCase);

                foreach (var def in tweaksToRestore)
                {
                    try
                    {
                        string ownerTag = $"AntiGravity.RegistryTweak.{def.Id}";
                        bool backupRestored = _backupManager.RestoreByOwner(ownerTag);

                        if (!backupRestored && journalMap.TryGetValue(def.Id, out var entry))
                        {
                            var (key, _, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                            if (key != null)
                            {
                                using (key)
                                {
                                    if (entry.BeforeValue == "VALUE DID NOT EXIST" || entry.BeforeValue == "NOT CONFIGURED" || string.IsNullOrEmpty(entry.BeforeValue))
                                    {
                                        try { key.DeleteValue(def.ValueName, false); } catch { }
                                    }
                                    else
                                    {
                                        if (def.ValueKind == RegistryValueKind.DWord && int.TryParse(entry.BeforeValue, out int iVal))
                                            key.SetValue(def.ValueName, iVal, RegistryValueKind.DWord);
                                        else
                                            key.SetValue(def.ValueName, entry.BeforeValue, def.ValueKind);
                                    }
                                    backupRestored = true;
                                }
                            }
                        }

                        if (backupRestored)
                        {
                            restoredCount++;
                            string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                            string restoredDisplay = journalMap.TryGetValue(def.Id, out var je) ? je.BeforeValue : def.DefaultValueStr;
                            GlobalAppliedStateManager.Instance.RecordRollback(canTarget, restoredDisplay);
                            if (journalMap.TryGetValue(def.Id, out var existingEntry))
                            {
                                existingEntry.ApplyState = "ROLLED_BACK";
                                existingEntry.VerificationState = "UNVERIFIED";
                                _journal.SaveEntry(existingEntry);
                            }
                        }
                    }
                    catch
                    {
                        failedCount++;
                    }
                }

                bool restoreOk = failedCount == 0 && restoredCount > 0;
                return (restoreOk,
                    restoreOk
                        ? $"Restored {restoredCount} registry tweaks to original state."
                        : $"Rollback incomplete: {restoredCount} restored, {failedCount} failed.",
                    restoreOk ? "SUCCESS" : (restoredCount > 0 ? "PARTIAL" : "FAILED"),
                    restoredCount,
                    failedCount);
            });
        }
    }
}

