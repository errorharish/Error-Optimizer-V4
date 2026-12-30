#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Rollback
{
    public enum LegacyRecoveryStatus
    {
        Restored,
        AlreadyCorrect,
        SkippedUnknownOriginal,
        Unsupported,
        Failed
    }

    public enum LegacyRecoverySource
    {
        None,
        VerifiedBackup,
        DocumentedPolicyDefault
    }

    public sealed class LegacySettingRecoveryResult
    {
        public string SettingName { get; set; } = string.Empty;
        public string TargetIdentifier { get; set; } = string.Empty;
        public string InitialValue { get; set; } = string.Empty;
        public string RestoredValue { get; set; } = string.Empty;
        public string VerifiedFinalValue { get; set; } = string.Empty;
        public LegacyRecoveryStatus Status { get; set; }
        public LegacyRecoverySource Source { get; set; } = LegacyRecoverySource.None;
        public bool EoOwnershipDetected { get; set; }
        public string OwnershipEvidence { get; set; } = string.Empty;
        public string? TransactionId { get; set; }
        public string? RollbackBatchId { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class LegacyRecoveryReport
    {
        public string RecoveryBatchId { get; set; } = string.Empty;
        public DateTime ExecutedUtc { get; set; } = DateTime.UtcNow;
        public List<LegacySettingRecoveryResult> Items { get; set; } = new();
        public int RestoredCount => Items.Count(i => i.Status == LegacyRecoveryStatus.Restored);
        public int AlreadyCorrectCount => Items.Count(i => i.Status == LegacyRecoveryStatus.AlreadyCorrect);
        public int SkippedUnknownOriginalCount => Items.Count(i => i.Status == LegacyRecoveryStatus.SkippedUnknownOriginal);
        public int UnsupportedCount => Items.Count(i => i.Status == LegacyRecoveryStatus.Unsupported);
        public int FailedCount => Items.Count(i => i.Status == LegacyRecoveryStatus.Failed);
        public bool AllSucceededOrSafelySkipped => FailedCount == 0;
    }

    public sealed class LegacyRecoveryOptions
    {
        public Func<string, (bool Accessible, string CurrentValue, string? Error)>? RegistryReader { get; set; }
        public Func<string, string, string?, (bool Success, string? VerifiedValue, string Error)>? RegistryWriter { get; set; }
        public Func<string, (bool IsSupported, string Reason)>? SupportEvaluator { get; set; }
        public Func<IEnumerable<GlobalAppliedTargetRecord>>? AppliedStateProvider { get; set; }
        public string? RegistryJournalPath { get; set; }
        public string? BackupTransactionsDir { get; set; }
        public bool UpdateGlobalAppliedState { get; set; } = true;
    }

    public partial class V4RollbackEngine
    {
        private const string RecoveryBatchPrefix = "EO-LEGACY-RECOVERY-";
        private const string MissingValueToken = "VALUE_DID_NOT_EXIST";

        private sealed record LegacyHarmfulPolicy(
            string SettingName,
            string TargetIdentifier,
            string HarmfulValue,
            string DocumentedDefaultValue,
            string ValueKind,
            string[] CanonicalIds);

        private sealed record ProvenanceEvidence(
            DateTime TimestampUtc,
            string StoreName,
            string PreviousValue,
            string AppliedValue,
            bool IsEoOwned);

        private static readonly LegacyHarmfulPolicy[] KnownLegacyHarmfulPolicies =
        {
            new("OverlayTestMode", @"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode", "5", MissingValueToken, "DWord",
                new[] { "ultimate.compositor.dwm_latency_buffer_bypass", "TUNE_GPU_DWM_PRESENTATION", "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT" }),
            new("OverlayTestMode", @"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode", "5", MissingValueToken, "DWord",
                new[] { "TUNE_GPU_DWM_PRESENTATION", "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT", "ultimate.compositor.dwm_latency_buffer_bypass" }),
            new("EnablePreemption", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption", "0", MissingValueToken, "DWord",
                new[] { "tweak.gpu.preemption" }),
            new("PreemptionLevel", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\PreemptionLevel", "0", MissingValueToken, "DWord",
                new[] { "maxperf.bottleneck.gpu_bound_preemption_tuning", "tweak.gpu.preemption" }),
            new("PreemptionLevel", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\PreemptionLevel", "0", MissingValueToken, "DWord",
                new[] { "maxperf.bottleneck.gpu_bound_preemption_tuning" }),
            new("PowerThrottlingOff", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff", "1", "0", "DWord",
                new[] { "apex.power.throttling_disable", "maxperf.emulator.ecoqos_power_throttling_off", "POWER.DISABLE_POWER_THROTTLING", "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF", "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY" }),
            new("DoubleClickSpeed", @"HKCU\Control Panel\Mouse\DoubleClickSpeed", "200", "500", "String",
                new[] { "ult.reg.doubleclickspeed" }),
            new("EnablePrefetcher", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher", "0", "3", "DWord",
                new[] { "maxperf.registry.prefetch.ssd", "TUNE_STORAGE_SSD_PREFETCH_DISABLE" }),
            // Complete-elimination pass: values earlier EO builds wrote that are now blocked forward.
            new("DistributeTimers", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers", "1", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING" }),
            new("AdditionalWorkerThreads", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalWorkerThreads", "16", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST", "pro.kernel.system_worker_threads_increase" }),
            new("AdditionalCriticalWorkerThreads", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalCriticalWorkerThreads", "2", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD" }),
            new("DpcWatchdogPeriod", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Kernel\DpcWatchdogPeriod", "30000", MissingValueToken, "DWord",
                new[] { "CPU.KERNEL_DPC_WATCHDOG_LATENCY", "pro.system.kernel_dpc_watchdog" }),
            new("DisablePagingCombining", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingCombining", "1", MissingValueToken, "DWord",
                new[] { "TUNE_MEMORY_COMPRESSION_TUNING", "pro.memory.compression_tuning" }),
            new("GlobalUserDisabled", @"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\GlobalUserDisabled", "1", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN", "normal.power.background_app_throttling", "rec.profile.normal.bg_apps" }),
            // U2: earlier EO builds set the server cache model (1); restore the client desktop default (0) only with EO ownership.
            new("LargeSystemCache", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache", "1", "0", "DWord",
                new[] { "tweak.ram.largesystemcache", "rec.reg.large_system_cache", "rec.ai.adaptive_ram_working_set_limiter", "opt.ultimate.large_system_cache" }),
            // U3: values earlier EO builds wrote that are now blocked forward (restore = remove the override).
            new("TdrDelay", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay", "8", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION", "GPU.TDR_DELAY_EXTENSION", "apex.gpu.tdr_extension", "pro.gpu.tdr_delay_extension", "ultimate.gpu.tdr" }),
            new("NtfsMemoryUsage", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage", "2", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE", "pro.storage.nvme_io_queue_optimization" }),
            new("MaximumTunnelEntries", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries", "0", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE" }),
            new("NonBestEffortLimit", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit", "0", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION" }),
            // Global regression elimination pass: recover prior DisablePagingExecutive=1, TCP window cap, FSE override, PageCombining=0, D3Cold=0, QueueSize=20, and High IFEO
            new("DisablePagingExecutive", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive", "1", "0", "DWord",
                new[] { "TUNE_REG_DISABLE_PAGING_EXEC", "rec.reg.disable_paging_exec", "RAM.DISABLE_PAGING_EXECUTIVE" }),
            new("EnablePageCombining", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\EnablePageCombining", "0", "1", "DWord",
                new[] { "maxperf.memory.memorycompression" }),
            new("GlobalMaxTcpWindowSize", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\GlobalMaxTcpWindowSize", "65535", MissingValueToken, "DWord",
                new[] { "apex.network.tcp_autotuning" }),
            new("GameDVR_FSEBehaviorMode", @"HKCU\System\GameConfigStore\GameDVR_FSEBehaviorMode", "2", MissingValueToken, "DWord",
                new[] { "maxperf.display.fullscreen_optimizations_global_lock" }),
            new("D3ColdSupported", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\D3ColdSupported", "0", MissingValueToken, "DWord",
                new[] { "ultimate.system.device_idle_d3cold_disable_ac" }),
            new("WorkerThreads", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\WorkerThreads", "64", MissingValueToken, "DWord",
                new[] { "ultimate.kernel.thread_quantum_fixed" }),
            new("KMD_EnableFeatureTesting", @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\KMD_EnableFeatureTesting", "1", MissingValueToken, "DWord",
                new[] { "ultimate.gpu.res_bar_directx_acceleration" }),
            new("MouseDataQueueSize", @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", "20", "100", "DWord",
                new[] { "opt.input.mouclass_size", "queue.mouclass_size" }),
            new("KeyboardDataQueueSize", @"HKLM\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters\KeyboardDataQueueSize", "20", "100", "DWord",
                new[] { "opt.input.kbdclass_size", "queue.kbdclass_size" }),
            new("CpuPriorityClass", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\HD-Player.exe\PerfOptions\CpuPriorityClass", "3", MissingValueToken, "DWord",
                new[] { "TUNE_CORE_EMULATOR_HIGH_PRIORITY_ROUTING" })
        };

        private static readonly string[] RecoverySearchTokens =
        {
            "OverlayTestMode",
            "EnablePreemption",
            "PreemptionLevel",
            "PowerThrottlingOff",
            "DoubleClickSpeed",
            "EnablePrefetcher",
            "DistributeTimers",
            "AdditionalWorkerThreads",
            "AdditionalCriticalWorkerThreads",
            "DpcWatchdogPeriod",
            "DisablePagingCombining",
            "GlobalUserDisabled",
            "LargeSystemCache",
            "TdrDelay",
            "NtfsMemoryUsage",
            "MaximumTunnelEntries",
            "NonBestEffortLimit",
            "DisablePagingExecutive",
            "EnablePageCombining",
            "GlobalMaxTcpWindowSize",
            "GameDVR_FSEBehaviorMode",
            "D3ColdSupported",
            "WorkerThreads",
            "KMD_EnableFeatureTesting",
            "MouseDataQueueSize",
            "KeyboardDataQueueSize",
            "CpuPriorityClass"
        };

        /// <summary>
        /// Safely and idempotently recovers systems affected by previously applied harmful registry optimizations
        /// using verified EO backup/ownership records first, falling back to documented OS defaults only when
        /// EO ownership is confirmed and live state still matches the harmful EO configuration.
        /// </summary>
        public LegacyRecoveryReport RecoverLegacyHarmfulSettings(LegacyRecoveryOptions? options = null)
        {
            options ??= new LegacyRecoveryOptions();
            string recoveryBatchId = $"{RecoveryBatchPrefix}{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

            var report = new LegacyRecoveryReport
            {
                RecoveryBatchId = recoveryBatchId,
                ExecutedUtc = DateTime.UtcNow
            };

            // Load matching historical records once across configured stores.
            var v4Records = LoadLegacyRecoveryRelevantV4Transactions();
            var appliedRecords = LoadAppliedStateRecords(options);
            var journalEntries = LoadRegistryJournalEntries(options);
            var backupManagerTxs = LoadBackupManagerTransactions(options);

            foreach (var policy in KnownLegacyHarmfulPolicies)
            {
                var item = EvaluateAndRecoverSinglePolicy(
                    policy,
                    recoveryBatchId,
                    options,
                    v4Records,
                    appliedRecords,
                    journalEntries,
                    backupManagerTxs);

                report.Items.Add(item);
            }

            return report;
        }

        private LegacySettingRecoveryResult EvaluateAndRecoverSinglePolicy(
            LegacyHarmfulPolicy policy,
            string recoveryBatchId,
            LegacyRecoveryOptions options,
            List<V4TransactionRecord> v4Records,
            List<GlobalAppliedTargetRecord> appliedRecords,
            List<JournalEvidenceEntry> journalEntries,
            List<BackupTxEvidenceEntry> backupManagerTxs)
        {
            var result = new LegacySettingRecoveryResult
            {
                SettingName = policy.SettingName,
                TargetIdentifier = policy.TargetIdentifier
            };

            try
            {
                if (HardProtectRegistry.IsCoreSecurityOrDriverProtected(policy.TargetIdentifier, out string hardReason))
                {
                    result.Status = LegacyRecoveryStatus.Unsupported;
                    result.Reason = $"Target is hard-protected by SafetyKernel/HardProtectRegistry: {hardReason}";
                    return result;
                }

                if (options.SupportEvaluator != null)
                {
                    var (supported, supportReason) = options.SupportEvaluator(policy.TargetIdentifier);
                    if (!supported)
                    {
                        result.Status = LegacyRecoveryStatus.Unsupported;
                        result.Reason = string.IsNullOrWhiteSpace(supportReason)
                            ? "Setting is unsupported on this OS or hardware profile."
                            : supportReason;
                        return result;
                    }
                }

                var (accessible, rawCurrent, readErr) = ReadLiveRegistryValue(policy.TargetIdentifier, options);
                if (!accessible)
                {
                    result.Status = LegacyRecoveryStatus.Failed;
                    result.Reason = string.IsNullOrWhiteSpace(readErr)
                        ? $"Unable to read registry target '{policy.TargetIdentifier}'."
                        : readErr;
                    return result;
                }

                string currentLive = NormalizeStateToken(rawCurrent, policy.ValueKind);
                result.InitialValue = currentLive;
                result.VerifiedFinalValue = currentLive;

                // Collect chronological EO provenance & backup evidence for this target.
                var evidence = CollectProvenance(policy, v4Records, appliedRecords, journalEntries, backupManagerTxs);
                bool hasEoOwnership = evidence.Any(e => e.IsEoOwned);
                result.EoOwnershipDetected = hasEoOwnership;
                if (hasEoOwnership)
                {
                    result.OwnershipEvidence = string.Join(", ", evidence.Where(e => e.IsEoOwned).Select(e => e.StoreName).Distinct(StringComparer.OrdinalIgnoreCase));
                }

                string? verifiedOriginal = ResolveEarliestVerifiedOriginal(policy, evidence);
                bool hasVerifiedOriginal = verifiedOriginal != null;

                string targetRestoreValue;
                LegacyRecoverySource source;

                if (hasVerifiedOriginal)
                {
                    if (ValuesEqual(currentLive, verifiedOriginal!, policy.ValueKind))
                    {
                        result.Status = LegacyRecoveryStatus.AlreadyCorrect;
                        result.Source = LegacyRecoverySource.VerifiedBackup;
                        result.RestoredValue = verifiedOriginal!;
                        result.Reason = $"Setting already matches verified original backup ({verifiedOriginal}).";
                        return result;
                    }

                    if (!ValuesEqual(currentLive, policy.HarmfulValue, policy.ValueKind))
                    {
                        result.Status = LegacyRecoveryStatus.SkippedUnknownOriginal;
                        result.Source = LegacyRecoverySource.None;
                        result.Reason = $"Live value '{currentLive}' differs from ERROR OPTIMIZER target '{policy.HarmfulValue}' and original backup '{verifiedOriginal}'; preserving user-customized setting.";
                        return result;
                    }

                    targetRestoreValue = verifiedOriginal!;
                    source = LegacyRecoverySource.VerifiedBackup;
                }
                else if (hasEoOwnership)
                {
                    if (ValuesEqual(currentLive, policy.DocumentedDefaultValue, policy.ValueKind))
                    {
                        result.Status = LegacyRecoveryStatus.AlreadyCorrect;
                        result.Source = LegacyRecoverySource.DocumentedPolicyDefault;
                        result.RestoredValue = policy.DocumentedDefaultValue;
                        result.Reason = $"Setting already matches documented safe default ({policy.DocumentedDefaultValue}).";
                        return result;
                    }

                    if (!ValuesEqual(currentLive, policy.HarmfulValue, policy.ValueKind))
                    {
                        result.Status = LegacyRecoveryStatus.SkippedUnknownOriginal;
                        result.Source = LegacyRecoverySource.None;
                        result.Reason = $"Live value '{currentLive}' does not match harmful ERROR OPTIMIZER value '{policy.HarmfulValue}'; preserving user-customized value without verified non-harmful backup.";
                        return result;
                    }

                    targetRestoreValue = policy.DocumentedDefaultValue;
                    source = LegacyRecoverySource.DocumentedPolicyDefault;
                }
                else
                {
                    if (ValuesEqual(currentLive, policy.DocumentedDefaultValue, policy.ValueKind))
                    {
                        result.Status = LegacyRecoveryStatus.AlreadyCorrect;
                        result.Source = LegacyRecoverySource.None;
                        result.RestoredValue = currentLive;
                        result.Reason = "Setting is already at safe Windows baseline; no ERROR OPTIMIZER ownership detected.";
                        return result;
                    }

                    result.Status = LegacyRecoveryStatus.SkippedUnknownOriginal;
                    result.Source = LegacyRecoverySource.None;
                    result.Reason = $"No verified ERROR OPTIMIZER backup or ownership metadata found for '{policy.TargetIdentifier}' (live value '{currentLive}' preserved safely).";
                    return result;
                }

                // Record reversible pre-recovery backup transaction BEFORE applying mutation.
                var recoveryTx = new V4TransactionRecord
                {
                    BatchId = recoveryBatchId,
                    TargetType = "Registry",
                    TargetIdentifier = policy.TargetIdentifier,
                    PreviousState = currentLive,
                    NewState = targetRestoreValue,
                    ValueKind = policy.ValueKind,
                    RegistryView = "Registry64",
                    Reason = $"Recover legacy harmful setting ({source}) back to safe baseline '{targetRestoreValue}'",
                    Applied = false,
                    Restored = false
                };
                RecordTransaction(recoveryTx);

                var (writeOk, verifiedReadbackRaw, writeErr) = WriteAndVerifyRegistryValue(
                    policy.TargetIdentifier,
                    targetRestoreValue,
                    policy.ValueKind,
                    options);

                string verifiedAfter = NormalizeStateToken(verifiedReadbackRaw ?? string.Empty, policy.ValueKind);
                if (!writeOk || string.IsNullOrEmpty(verifiedReadbackRaw) || !ValuesEqual(verifiedAfter, targetRestoreValue, policy.ValueKind))
                {
                    // Rollback to pre-recovery live value on verification or write failure.
                    var (rbOk, rbReadback, rbErr) = WriteAndVerifyRegistryValue(
                        policy.TargetIdentifier,
                        currentLive,
                        policy.ValueKind,
                        options);

                    recoveryTx.Applied = false;
                    recoveryTx.Restored = rbOk;
                    recoveryTx.RestorationResult = rbOk
                        ? $"Recovery verification failed ({writeErr}); rolled back to '{currentLive}'."
                        : $"Recovery failed ({writeErr}) and rollback also failed ({rbErr}).";
                    RecordTransaction(recoveryTx);

                    result.TransactionId = recoveryTx.TransactionId;
                    result.RollbackBatchId = recoveryBatchId;
                    result.VerifiedFinalValue = NormalizeStateToken(rbReadback ?? currentLive, policy.ValueKind);
                    result.Status = LegacyRecoveryStatus.Failed;
                    result.Source = source;
                    result.Reason = recoveryTx.RestorationResult;
                    return result;
                }

                // Mark recovery transaction applied and complete.
                recoveryTx.Applied = true;
                recoveryTx.Restored = false;
                recoveryTx.RestorationResult = $"Verified post-recovery state '{verifiedAfter}' ({source}).";
                RecordTransaction(recoveryTx);

                // Supersede un-restored legacy harmful EO transactions for this target so old batches cannot re-apply harmful state.
                MarkLegacyHarmfulTransactionsSuperseded(policy, v4Records, recoveryBatchId);

                if (!_isCustomStorageDir && options.UpdateGlobalAppliedState)
                {
                    try
                    {
                        GlobalAppliedStateManager.Instance.RecordRollback(
                            $"REG:{policy.TargetIdentifier.ToUpperInvariant()}",
                            verifiedAfter);
                    }
                    catch { }
                }

                result.Status = LegacyRecoveryStatus.Restored;
                result.Source = source;
                result.RestoredValue = targetRestoreValue;
                result.VerifiedFinalValue = verifiedAfter;
                result.TransactionId = recoveryTx.TransactionId;
                result.RollbackBatchId = recoveryBatchId;
                result.Reason = source == LegacyRecoverySource.VerifiedBackup
                    ? $"Restored exact verified backup '{verifiedAfter}' from pre-optimization transaction history."
                    : $"Confirmed ERROR OPTIMIZER ownership; restored documented safe OS baseline '{verifiedAfter}'.";
                return result;
            }
            catch (Exception ex)
            {
                result.Status = LegacyRecoveryStatus.Failed;
                result.Reason = $"Unexpected recovery exception for '{policy.TargetIdentifier}': {ex.Message}";
                return result;
            }
        }

        private List<V4TransactionRecord> LoadLegacyRecoveryRelevantV4Transactions()
        {
            var results = new List<V4TransactionRecord>();
            lock (_lock)
            {
                try
                {
                    if (!Directory.Exists(_storageDir)) return results;
                    foreach (string file in Directory.GetFiles(_storageDir, "*.json"))
                    {
                        try
                        {
                            string raw = File.ReadAllText(file);
                            if (!ContainsAnyRecoveryToken(raw))
                                continue;

                            var tx = JsonSerializer.Deserialize<V4TransactionRecord>(raw);
                            if (tx != null && tx.TargetType.Equals("Registry", StringComparison.OrdinalIgnoreCase))
                            {
                                results.Add(tx);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return results;
        }

        private List<GlobalAppliedTargetRecord> LoadAppliedStateRecords(LegacyRecoveryOptions options)
        {
            try
            {
                if (options.AppliedStateProvider != null)
                    return options.AppliedStateProvider()?.ToList() ?? new List<GlobalAppliedTargetRecord>();

                if (!_isCustomStorageDir)
                    return GlobalAppliedStateManager.Instance.GetAllRecords().ToList();
            }
            catch { }
            return new List<GlobalAppliedTargetRecord>();
        }

        private sealed record JournalEvidenceEntry(
            string TargetIdentifier,
            string OptimizationId,
            string BeforeValue,
            string TargetValue,
            DateTime TimestampUtc);

        private sealed record BackupTxEvidenceEntry(
            string TargetKey,
            string ValueName,
            string BeforeState,
            string AfterState,
            DateTime TimestampUtc);

        private List<JournalEvidenceEntry> LoadRegistryJournalEntries(LegacyRecoveryOptions options)
        {
            var list = new List<JournalEvidenceEntry>();
            string? path = options.RegistryJournalPath;
            if (string.IsNullOrWhiteSpace(path) && !_isCustomStorageDir)
            {
                try
                {
                    string dir = AppEnvironment.ResolveWritableDataDirectory("RegistryOptimizer");
                    path = Path.Combine(dir, "registry_transaction_journal.json");
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return list;

            try
            {
                string raw = File.ReadAllText(path);
                if (!ContainsAnyRecoveryToken(raw))
                    return list;

                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return list;

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    string hive = GetJsonString(el, "Hive");
                    string subPath = GetJsonString(el, "Path");
                    string valName = GetJsonString(el, "ValueName");
                    if (string.IsNullOrWhiteSpace(hive) || string.IsNullOrWhiteSpace(subPath) || string.IsNullOrWhiteSpace(valName))
                        continue;

                    string fullTarget = $@"{hive}\{subPath.Trim('\\')}\{valName}";
                    string optId = GetJsonString(el, "OptimizationId");
                    string beforeVal = GetJsonString(el, "BeforeValue");
                    string targetVal = GetJsonString(el, "TargetValue");
                    DateTime ts = GetJsonDateTime(el, "Timestamp");
                    list.Add(new JournalEvidenceEntry(fullTarget, optId, beforeVal, targetVal, ts));
                }
            }
            catch { }
            return list;
        }

        private List<BackupTxEvidenceEntry> LoadBackupManagerTransactions(LegacyRecoveryOptions options)
        {
            var list = new List<BackupTxEvidenceEntry>();
            string? txDir = options.BackupTransactionsDir;
            if (string.IsNullOrWhiteSpace(txDir) && !_isCustomStorageDir)
            {
                try
                {
                    txDir = Path.Combine(AppEnvironment.BackupRoot, "Transactions");
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(txDir) || !Directory.Exists(txDir))
                return list;

            try
            {
                foreach (string file in Directory.GetFiles(txDir, "*.json"))
                {
                    try
                    {
                        string raw = File.ReadAllText(file);
                        if (!ContainsAnyRecoveryToken(raw))
                            continue;

                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object)
                            continue;

                        string targetKey = GetJsonString(root, "TargetKey");
                        string valueName = GetJsonString(root, "ValueName");
                        string beforeState = GetJsonString(root, "BeforeState");
                        string afterState = GetJsonString(root, "AfterState");
                        DateTime ts = GetJsonDateTime(root, "Timestamp");
                        if (!string.IsNullOrWhiteSpace(targetKey))
                        {
                            list.Add(new BackupTxEvidenceEntry(targetKey, valueName, beforeState, afterState, ts));
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        private static List<ProvenanceEvidence> CollectProvenance(
            LegacyHarmfulPolicy policy,
            List<V4TransactionRecord> v4Records,
            List<GlobalAppliedTargetRecord> appliedRecords,
            List<JournalEvidenceEntry> journalEntries,
            List<BackupTxEvidenceEntry> backupManagerTxs)
        {
            var evidence = new List<ProvenanceEvidence>();

            foreach (var tx in v4Records)
            {
                if (!tx.TargetIdentifier.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isPriorRecovery = tx.BatchId.StartsWith(RecoveryBatchPrefix, StringComparison.OrdinalIgnoreCase);
                if (isPriorRecovery)
                {
                    // Only treat an applied recovery transaction's NewState as ownership of prior recovery, never as pre-EO backup.
                    continue;
                }

                string prev = NormalizeStateToken(tx.PreviousState, policy.ValueKind);
                string next = NormalizeStateToken(tx.NewState, policy.ValueKind);
                bool eoOwned = ValuesEqual(next, policy.HarmfulValue, policy.ValueKind)
                    || (!string.IsNullOrWhiteSpace(prev) && IsTrustworthyOriginal(prev, policy));

                evidence.Add(new ProvenanceEvidence(tx.Timestamp, "V4Transactions", prev, next, eoOwned));
            }

            foreach (var rec in appliedRecords)
            {
                string canonicalTarget = rec.CanonicalTarget.StartsWith("REG:", StringComparison.OrdinalIgnoreCase)
                    ? rec.CanonicalTarget.Substring(4)
                    : rec.CanonicalTarget;

                bool targetMatch = canonicalTarget.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase)
                    || policy.CanonicalIds.Contains(rec.CanonicalId, StringComparer.OrdinalIgnoreCase);

                if (!targetMatch)
                    continue;

                string prev = NormalizeStateToken(rec.PreviousValue, policy.ValueKind);
                string applied = NormalizeStateToken(
                    !string.IsNullOrWhiteSpace(rec.AppliedValue) ? rec.AppliedValue : rec.IntendedValue,
                    policy.ValueKind);
                bool eoOwned = ValuesEqual(applied, policy.HarmfulValue, policy.ValueKind)
                    || (!string.IsNullOrWhiteSpace(prev) && IsTrustworthyOriginal(prev, policy));

                evidence.Add(new ProvenanceEvidence(rec.AppliedTimestampUtc, "GlobalAppliedState", prev, applied, eoOwned));
            }

            foreach (var j in journalEntries)
            {
                bool match = j.TargetIdentifier.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase)
                    || policy.CanonicalIds.Contains(j.OptimizationId, StringComparer.OrdinalIgnoreCase);
                if (!match)
                    continue;

                string prev = NormalizeStateToken(j.BeforeValue, policy.ValueKind);
                string next = NormalizeStateToken(j.TargetValue, policy.ValueKind);
                bool eoOwned = ValuesEqual(next, policy.HarmfulValue, policy.ValueKind)
                    || (!string.IsNullOrWhiteSpace(prev) && IsTrustworthyOriginal(prev, policy));

                evidence.Add(new ProvenanceEvidence(j.TimestampUtc, "RegistryTransactionJournal", prev, next, eoOwned));
            }

            foreach (var b in backupManagerTxs)
            {
                string combined = string.IsNullOrWhiteSpace(b.ValueName)
                    ? b.TargetKey
                    : $@"{b.TargetKey.TrimEnd('\\')}\{b.ValueName}";

                bool match = combined.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase)
                    || b.TargetKey.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase);
                if (!match)
                    continue;

                string prev = NormalizeStateToken(b.BeforeState, policy.ValueKind);
                string next = NormalizeStateToken(b.AfterState, policy.ValueKind);
                bool eoOwned = ValuesEqual(next, policy.HarmfulValue, policy.ValueKind)
                    || (!string.IsNullOrWhiteSpace(prev) && IsTrustworthyOriginal(prev, policy));

                evidence.Add(new ProvenanceEvidence(b.TimestampUtc, "BackupManager", prev, next, eoOwned));
            }

            return evidence.OrderBy(e => e.TimestampUtc).ToList();
        }

        private static string? ResolveEarliestVerifiedOriginal(LegacyHarmfulPolicy policy, List<ProvenanceEvidence> orderedEvidence)
        {
            foreach (var ev in orderedEvidence)
            {
                if (IsTrustworthyOriginal(ev.PreviousValue, policy))
                    return ev.PreviousValue;
            }
            return null;
        }

        private static bool IsTrustworthyOriginal(string? value, LegacyHarmfulPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string norm = NormalizeStateToken(value, policy.ValueKind);
            if (string.IsNullOrWhiteSpace(norm) ||
                norm.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // A prior value equal to the harmful value was captured on a repeat pass and is NOT the pre-EO baseline.
            if (ValuesEqual(norm, policy.HarmfulValue, policy.ValueKind))
                return false;

            if (norm.Equals(MissingValueToken, StringComparison.OrdinalIgnoreCase))
                return true;

            if (policy.ValueKind.Equals("DWord", StringComparison.OrdinalIgnoreCase))
                return TryParseIntFlexible(norm, out _);

            if (policy.SettingName.Equals("DoubleClickSpeed", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) && ms >= 100 && ms <= 5000;

            return true;
        }

        private void MarkLegacyHarmfulTransactionsSuperseded(
            LegacyHarmfulPolicy policy,
            List<V4TransactionRecord> v4Records,
            string recoveryBatchId)
        {
            foreach (var tx in v4Records)
            {
                if (tx.Restored ||
                    tx.BatchId.StartsWith(RecoveryBatchPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !tx.TargetIdentifier.Equals(policy.TargetIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string next = NormalizeStateToken(tx.NewState, policy.ValueKind);
                if (ValuesEqual(next, policy.HarmfulValue, policy.ValueKind))
                {
                    tx.Restored = true;
                    tx.RestorationResult = $"Superseded by legacy recovery {recoveryBatchId}";
                    RecordTransaction(tx);
                }
            }
        }

        private static (bool Accessible, string CurrentValue, string? Error) ReadLiveRegistryValue(
            string targetIdentifier,
            LegacyRecoveryOptions options)
        {
            if (options.RegistryReader != null)
                return options.RegistryReader(targetIdentifier);

            if (!TryParseRegistryTarget(targetIdentifier, "Registry64", out bool isHklm, out _, out string subKey, out string valueName, out var view, out string parseErr))
                return (false, string.Empty, parseErr);

            try
            {
                if (isHklm)
                {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var key = root.OpenSubKey(subKey, writable: false);
                    object? val = key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    return (true, val == null ? MissingValueToken : FormatRegistryObject(val), null);
                }
                else
                {
                    using var key = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out string cuErr);
                    if (key == null)
                    {
                        if (!string.IsNullOrEmpty(cuErr))
                            return (false, string.Empty, cuErr);
                        return (true, MissingValueToken, null);
                    }
                    object? val = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    return (true, val == null ? MissingValueToken : FormatRegistryObject(val), null);
                }
            }
            catch (Exception ex)
            {
                return (false, string.Empty, ex.Message);
            }
        }

        private static (bool Success, string? VerifiedValue, string Error) WriteAndVerifyRegistryValue(
            string targetIdentifier,
            string targetValue,
            string valueKind,
            LegacyRecoveryOptions options)
        {
            if (options.RegistryWriter != null)
                return options.RegistryWriter(targetIdentifier, targetValue, valueKind);

            bool ok = RollbackRegistry(targetIdentifier, targetValue, valueKind, "Registry64", out string err);
            if (!ok)
                return (false, null, err);

            var (readOk, readVal, readErr) = ReadLiveRegistryValue(targetIdentifier, options);
            if (!readOk)
                return (false, null, readErr ?? "Post-write readback failed.");

            return (true, readVal, string.Empty);
        }

        private static bool ContainsAnyRecoveryToken(string content)
        {
            foreach (string token in RecoverySearchTokens)
            {
                if (content.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string FormatRegistryObject(object value)
        {
            return value switch
            {
                int i => i.ToString(CultureInfo.InvariantCulture),
                uint u => unchecked((int)u).ToString(CultureInfo.InvariantCulture),
                long l => l.ToString(CultureInfo.InvariantCulture),
                string s => s,
                _ => value.ToString() ?? string.Empty
            };
        }

        private static string NormalizeStateToken(string? raw, string valueKind)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            string trimmed = raw.Trim();
            if (trimmed.Equals("VALUE_DID_NOT_EXIST", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("__NON_EXISTENT__", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("NOT_PRESENT", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("VALUE DID NOT EXIST", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("NOT CONFIGURED", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("<MISSING>", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("<KEY_MISSING>", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("ABSENT", StringComparison.OrdinalIgnoreCase))
            {
                return MissingValueToken;
            }

            if (valueKind.Equals("DWord", StringComparison.OrdinalIgnoreCase) && TryParseIntFlexible(trimmed, out int num))
                return num.ToString(CultureInfo.InvariantCulture);

            return trimmed;
        }

        private static bool ValuesEqual(string a, string b, string valueKind)
        {
            string na = NormalizeStateToken(a, valueKind);
            string nb = NormalizeStateToken(b, valueKind);
            if (valueKind.Equals("DWord", StringComparison.OrdinalIgnoreCase) &&
                TryParseIntFlexible(na, out int ia) &&
                TryParseIntFlexible(nb, out int ib))
            {
                return ia == ib;
            }
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseIntFlexible(string s, out int value)
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);

            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;

            if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u))
            {
                value = unchecked((int)u);
                return true;
            }
            value = 0;
            return false;
        }

        private static string GetJsonString(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? string.Empty;

            foreach (var p in obj.EnumerateObject())
            {
                if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString() ?? string.Empty;
            }
            return string.Empty;
        }

        private static DateTime GetJsonDateTime(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String && prop.TryGetDateTime(out var dt))
                return dt.ToUniversalTime();

            foreach (var p in obj.EnumerateObject())
            {
                if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String && p.Value.TryGetDateTime(out var dt2))
                    return dt2.ToUniversalTime();
            }
            return DateTime.MaxValue;
        }
    }
}
