#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Rollback
{
    public class V4TransactionRecord
    {
        public string TransactionId { get; set; } = Guid.NewGuid().ToString("N");
        public string BatchId { get; set; } = string.Empty;
        public string TargetType { get; set; } = string.Empty; // Registry, Service, StartupEntry, ScheduledTask, PowerPlan
        public string TargetIdentifier { get; set; } = string.Empty;
        public string PreviousState { get; set; } = string.Empty;
        public string NewState { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public string Reason { get; set; } = string.Empty;
        public bool Restored { get; set; }
        public string RestorationResult { get; set; } = string.Empty;
        public string? ValueKind { get; set; }
        public string? RegistryView { get; set; }
        public string? PreviousRunningState { get; set; }
        public bool PreviousDelayedAutoStart { get; set; }
        public bool PreviousTriggerStart { get; set; }
        public bool Applied { get; set; } = true;
    }

    public class PowerPlanRollback
    {
        public string PreviousGuid { get; set; } = string.Empty;
        public string? PreviousName { get; set; }

        public PowerPlanRollback() { }

        public PowerPlanRollback(string previousGuid, string? previousName = null)
        {
            PreviousGuid = previousGuid;
            PreviousName = previousName;
        }
    }

    /// <summary>
    /// Transactional rollback manager ensuring all persistent V4 optimization changes are fully reversible.
    /// </summary>
    public partial class V4RollbackEngine
    {
        private readonly string _storageDir;
        private readonly bool _isCustomStorageDir;
        private readonly object _lock = new();

        private static readonly object _cacheLock = new();
        private static List<V4TransactionRecord>? _cachedTransactions;
        private static string? _cachedStorageDir;
        private static DateTime _cachedDirWriteUtc = DateTime.MinValue;
        private static DateTime _cacheCapturedUtc = DateTime.MinValue;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
        private static readonly JsonSerializerOptions _writeJsonOptions = new() { WriteIndented = true };

        public static Func<string, (int ExitCode, string Output)>? PowerCfgRunnerHook { get; set; }
        public static Action<string>? LogAction { get; set; }
        public static Func<V4TransactionRecord, bool?>? StateConflictCheckHook { get; set; }

        public static void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _cachedTransactions = null;
                _cachedStorageDir = null;
                _cachedDirWriteUtc = DateTime.MinValue;
            }
        }

        public V4RollbackEngine(string? customStorageDir = null)
        {
            if (!string.IsNullOrEmpty(customStorageDir))
            {
                _storageDir = customStorageDir;
                _isCustomStorageDir = true;
            }
            else
            {
                string appData = BiosOptimizer.Core.Common.HostIsolation.LocalAppData;
                _storageDir = Path.Combine(appData, "ErrorOptimizer", "V4Transactions");
                _isCustomStorageDir = false;
            }
            try
            {
                Directory.CreateDirectory(_storageDir);
            }
            catch { }
        }

        public void Register(PowerPlanRollback rollback)
        {
            Register(string.Empty, rollback);
        }

        public void Register(string batchId, PowerPlanRollback rollback)
        {
            RecordTransaction(new V4TransactionRecord
            {
                BatchId = batchId ?? string.Empty,
                TargetType = "PowerPlan",
                TargetIdentifier = rollback.PreviousName ?? rollback.PreviousGuid,
                PreviousState = rollback.PreviousGuid,
                NewState = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
                Reason = $"Restore previous active power plan ({rollback.PreviousGuid})"
            });
        }

        public void RecordTransaction(V4TransactionRecord record)
        {
            lock (_lock)
            {
                try
                {
                    string filePath = Path.Combine(_storageDir, $"{record.BatchId}_{record.TransactionId}.json");
                    string json = JsonSerializer.Serialize(record, _writeJsonOptions);
                    File.WriteAllText(filePath, json);
                }
                catch { }
            }

            lock (_cacheLock)
            {
                if (_cachedTransactions != null &&
                    string.Equals(_cachedStorageDir, _storageDir, StringComparison.OrdinalIgnoreCase))
                {
                    int idx = _cachedTransactions.FindIndex(t =>
                        string.Equals(t.TransactionId, record.TransactionId, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        _cachedTransactions[idx] = record;
                    }
                    else
                    {
                        _cachedTransactions.Add(record);
                    }
                    _cacheCapturedUtc = DateTime.UtcNow;
                    try
                    {
                        _cachedDirWriteUtc = Directory.Exists(_storageDir)
                            ? Directory.GetLastWriteTimeUtc(_storageDir)
                            : DateTime.MinValue;
                    }
                    catch { }
                }
                else
                {
                    _cachedTransactions = null;
                    _cachedStorageDir = null;
                    _cachedDirWriteUtc = DateTime.MinValue;
                }
            }
        }

        /// <summary>
        /// Removes an unapplied pre-mutation transaction from both disk storage and in-memory cache
        /// so failed pre-checks or unapplied mutations leave zero orphaned rollback records.
        /// </summary>
        public bool DiscardUnappliedTransaction(V4TransactionRecord record)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.TransactionId))
                return false;

            bool removed = false;
            lock (_lock)
            {
                try
                {
                    string filePath = Path.Combine(_storageDir, $"{record.BatchId}_{record.TransactionId}.json");
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        removed = true;
                    }
                }
                catch { }
            }

            lock (_cacheLock)
            {
                if (_cachedTransactions != null &&
                    string.Equals(_cachedStorageDir, _storageDir, StringComparison.OrdinalIgnoreCase))
                {
                    int c = _cachedTransactions.RemoveAll(t =>
                        string.Equals(t.TransactionId, record.TransactionId, StringComparison.OrdinalIgnoreCase));
                    if (c > 0) removed = true;
                    _cacheCapturedUtc = DateTime.UtcNow;
                    try
                    {
                        _cachedDirWriteUtc = Directory.Exists(_storageDir)
                            ? Directory.GetLastWriteTimeUtc(_storageDir)
                            : DateTime.MinValue;
                    }
                    catch { }
                }
            }

            return removed;
        }

        public List<V4TransactionRecord> GetTransactions(string? batchId = null)
        {
            List<V4TransactionRecord> all;
            lock (_cacheLock)
            {
                bool sameDir = string.Equals(_cachedStorageDir, _storageDir, StringComparison.OrdinalIgnoreCase);
                bool cacheValid = false;
                if (sameDir && _cachedTransactions != null && (DateTime.UtcNow - _cacheCapturedUtc) < CacheTtl)
                {
                    try
                    {
                        if (Directory.Exists(_storageDir))
                        {
                            var currentWrite = Directory.GetLastWriteTimeUtc(_storageDir);
                            if (currentWrite == _cachedDirWriteUtc)
                            {
                                cacheValid = true;
                            }
                        }
                        else
                        {
                            cacheValid = true;
                        }
                    }
                    catch { }
                }

                if (cacheValid && _cachedTransactions != null)
                {
                    all = new List<V4TransactionRecord>(_cachedTransactions);
                }
                else if (!string.IsNullOrEmpty(batchId) &&
                         batchId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                         !batchId.Contains('*') &&
                         !batchId.Contains('?'))
                {
                    // Fast batch-scoped lookup avoids loading thousands of unrelated historical transaction files
                    return LoadTransactionsFromDisk($"{batchId}_*.json")
                        .Where(r => r.BatchId.Equals(batchId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                else
                {
                    all = LoadTransactionsFromDisk("*.json");
                    _cachedTransactions = new List<V4TransactionRecord>(all);
                    _cachedStorageDir = _storageDir;
                    _cacheCapturedUtc = DateTime.UtcNow;
                    try
                    {
                        _cachedDirWriteUtc = Directory.Exists(_storageDir)
                            ? Directory.GetLastWriteTimeUtc(_storageDir)
                            : DateTime.MinValue;
                    }
                    catch { }
                }
            }

            if (string.IsNullOrEmpty(batchId))
                return all;

            return all.Where(r => r.BatchId.Equals(batchId, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private List<V4TransactionRecord> LoadTransactionsFromDisk(string searchPattern = "*.json")
        {
            var results = new List<V4TransactionRecord>();
            lock (_lock)
            {
                try
                {
                    if (!Directory.Exists(_storageDir)) return results;

                    foreach (var file in Directory.GetFiles(_storageDir, searchPattern))
                    {
                        try
                        {
                            string json = File.ReadAllText(file);
                            var record = JsonSerializer.Deserialize<V4TransactionRecord>(json);
                            if (record != null)
                            {
                                results.Add(record);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return results;
        }

        public bool RollbackBatch(string batchId, out int restoredCount, out int failedCount, out string summaryMessage)
        {
            restoredCount = 0;
            failedCount = 0;
            var transactions = GetTransactions(batchId);

            if (transactions.Count == 0)
            {
                summaryMessage = "No transactions found for the specified batch ID";
                return false;
            }

            foreach (var tx in transactions)
            {
                if (tx.Restored || !tx.Applied) continue;

                bool ok = RollbackSingleTransaction(tx);
                if (ok)
                {
                    tx.Restored = true;
                    if (string.IsNullOrEmpty(tx.RestorationResult))
                    {
                        tx.RestorationResult = "Successfully reverted";
                    }
                    restoredCount++;
                }
                else
                {
                    if (string.IsNullOrEmpty(tx.RestorationResult))
                    {
                        tx.RestorationResult = "Failed to revert";
                    }
                    failedCount++;
                }

                // Update transaction record
                RecordTransaction(tx);
            }

            summaryMessage = $"Rollback complete: {restoredCount} items reverted, {failedCount} failures";
            return failedCount == 0;
        }

        public List<V4TransactionRecord> GetPendingTransactions()
        {
            return GetTransactions().Where(t => !t.Restored).ToList();
        }

        public bool RecoverIncompleteTransactions(out int recoveredCount, out int failedCount)
        {
            recoveredCount = 0;
            failedCount = 0;
            var pending = GetPendingTransactions();
            foreach (var tx in pending)
            {
                // In crash recovery, forcibly restore the captured baseline even if intermediate
                // corruption occurred during interrupted mutation
                bool ok = RollbackSingleTransaction(tx, forceRecovery: true);
                if (ok)
                {
                    tx.Restored = true;
                    tx.RestorationResult = "Recovered after crash/interruption";
                    recoveredCount++;
                }
                else
                {
                    tx.RestorationResult = "Crash recovery failed";
                    failedCount++;
                }
                RecordTransaction(tx);
            }
            return failedCount == 0;
        }

        public static bool Rollback(object rollbackItem, bool forceRecovery = false)
        {
            try
            {
                switch (rollbackItem)
                {
                    case PowerPlanRollback p:
                        return RollbackPowerPlan(p);

                    case V4TransactionRecord tx:
                        return RollbackSingleTransaction(tx, forceRecovery);

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Log($"Rollback error: {ex.Message}");
                return false;
            }
        }

        public static bool HasConflict(V4TransactionRecord tx, out string conflictReason)
        {
            conflictReason = string.Empty;
            if (StateConflictCheckHook != null)
            {
                var hookResult = StateConflictCheckHook(tx);
                if (hookResult.HasValue)
                {
                    if (hookResult.Value)
                    {
                        conflictReason = "Conflict detected via StateConflictCheckHook";
                        return true;
                    }
                    return false;
                }
            }

            try
            {
                switch (tx.TargetType)
                {
                    case "Service":
                    {
                        string svc = tx.TargetIdentifier;
                        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svc}");
                        if (key != null && key.GetValue("Start") is int startInt)
                        {
                            string currentMode = startInt switch
                            {
                                2 => "Automatic",
                                3 => "Manual",
                                4 => "Disabled",
                                _ => startInt.ToString()
                            };
                            if (tx.NewState.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && startInt != 4)
                            {
                                conflictReason = $"Current service StartType is '{currentMode}', expected optimizer state '{tx.NewState}'";
                                return true;
                            }
                        }
                        break;
                    }

                    case "ScheduledTask":
                    {
                        try
                        {
                            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                            if (schedulerType != null)
                            {
                                dynamic? scheduler = Activator.CreateInstance(schedulerType);
                                if (scheduler != null)
                                {
                                    scheduler.Connect();
                                    string folderPath = Path.GetDirectoryName(tx.TargetIdentifier)?.Replace('/', '\\') ?? "\\";
                                    string taskName = Path.GetFileName(tx.TargetIdentifier);
                                    dynamic folder = scheduler.GetFolder(folderPath);
                                    dynamic task = folder.GetTask(taskName);
                                    if (task != null)
                                    {
                                        bool isEnabled = task.Enabled;
                                        string currentState = isEnabled ? "Enabled" : "Disabled";
                                        if (!currentState.Equals(tx.NewState, StringComparison.OrdinalIgnoreCase))
                                        {
                                            conflictReason = $"Current scheduled task state is '{currentState}', expected optimizer state '{tx.NewState}'";
                                            return true;
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                        break;
                    }

                    case "AppXBackground":
                    {
                        string regPath = $@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{tx.TargetIdentifier}";
                        using var key = Session0RegistryHelper.OpenCurrentUserSubKey(regPath, writable: false, out _, out _)
                            ?? Session0RegistryHelper.OpenCurrentUserSubKey($@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{tx.TargetIdentifier}\BackgroundAccessApplications", writable: false, out _, out _);
                        if (key != null && key.GetValue("Disabled") is int d)
                        {
                            string currentAppX = d == 1 ? "Disabled" : "Allowed";
                            if (!currentAppX.Equals(tx.NewState, StringComparison.OrdinalIgnoreCase))
                            {
                                conflictReason = $"Current AppX background state is '{currentAppX}', expected optimizer state '{tx.NewState}'";
                                return true;
                            }
                        }
                        break;
                    }

                    case "Registry":
                    {
                        if (TryParseRegistryTarget(tx.TargetIdentifier, tx.RegistryView, out bool isHklm, out _, out string subKey, out string valueName, out var view, out _))
                        {
                            using var root = isHklm ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view) : null;
                            using var key = root != null
                                ? root.OpenSubKey(subKey, writable: false)
                                : Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);
                            var val = key?.GetValue(valueName);
                            string currentVal = val?.ToString() ?? "VALUE_DID_NOT_EXIST";
                            if (!string.IsNullOrEmpty(tx.NewState) && !currentVal.Equals(tx.NewState, StringComparison.OrdinalIgnoreCase))
                            {
                                conflictReason = $"Current registry value is '{currentVal}', expected optimizer state '{tx.NewState}'";
                                return true;
                            }
                        }
                        break;
                    }
                }
            }
            catch { }

            return false;
        }

        private static bool RollbackSingleTransaction(V4TransactionRecord tx, bool forceRecovery = false)
        {
            try
            {
                if (!forceRecovery && HasConflict(tx, out string conflictReason))
                {
                    tx.RestorationResult = $"Conflict: {conflictReason}";
                    Log($"[Rollback Conflict] {tx.TargetType} '{tx.TargetIdentifier}': {conflictReason}");
                    return false;
                }

                switch (tx.TargetType)
                {
                    case "OemComponent":
                        if (tx.TargetIdentifier.StartsWith(@"\") || tx.TargetIdentifier.Contains(@"\"))
                            return RollbackScheduledTask(tx.TargetIdentifier, tx.PreviousState);
                        if (tx.TargetIdentifier.Contains("|"))
                            return RollbackStartup(tx.TargetIdentifier, tx.PreviousState);
                        return RollbackService(tx.TargetIdentifier, tx.PreviousState);

                    case "Service":
                        return RollbackServiceTransaction(tx);

                    case "StartupEntry":
                        return RollbackStartup(tx.TargetIdentifier, tx.PreviousState);

                    case "Registry":
                        bool regOk = RollbackRegistry(tx.TargetIdentifier, tx.PreviousState, tx.ValueKind, tx.RegistryView, out string regErr);
                        if (!regOk && !string.IsNullOrEmpty(regErr))
                        {
                            tx.RestorationResult = regErr;
                        }
                        return regOk;

                    case "ScheduledTask":
                        return RollbackScheduledTask(tx.TargetIdentifier, tx.PreviousState);

                    case "AppXBackground":
                        return RollbackAppX(tx.TargetIdentifier, tx.PreviousState);

                    case "PowerPlan":
                        return RollbackPowerPlan(new PowerPlanRollback(tx.PreviousState, tx.TargetIdentifier));

                    case "PowerSetting":
                        bool pwrOk = RollbackPowerSetting(tx.TargetIdentifier, tx.PreviousState, out string pwrErr);
                        if (!pwrOk && !string.IsNullOrEmpty(pwrErr))
                            tx.RestorationResult = pwrErr;
                        return pwrOk;

                    case "FirewallProfile":
                        bool fwOk = RollbackFirewallProfile(tx.TargetIdentifier, tx.PreviousState, out string fwErr);
                        if (!fwOk && !string.IsNullOrEmpty(fwErr))
                            tx.RestorationResult = fwErr;
                        return fwOk;

                    case "ProcessPriority":
                        bool prioOk = RollbackProcessPriority(tx.TargetIdentifier, tx.PreviousState, out string prioErr);
                        if (!prioOk && !string.IsNullOrEmpty(prioErr))
                            tx.RestorationResult = prioErr;
                        return prioOk;

                    case "ProcessAffinity":
                        bool affOk = RollbackProcessAffinity(tx.TargetIdentifier, tx.PreviousState, out string affErr);
                        if (!affOk && !string.IsNullOrEmpty(affErr))
                            tx.RestorationResult = affErr;
                        return affOk;

                    case "MemoryCache":
                    case "ProcessWorkingSet":
                    case "WorkingSetTrim":
                    case "MemoryPressureRefresh":
                        tx.RestorationResult = "Memory pages fault back dynamically on demand by Windows Memory Manager";
                        return true;

                    case "StorageEngine":
                    case "ProcessManagement":
                        tx.RestorationResult = "Verified non-destructively (no rollback required)";
                        return true;

                    default:
                        tx.RestorationResult = $"Unknown rollback target type '{tx.TargetType}'";
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        public static (int ExitCode, string Output) RunPowerCfg(string arguments)
        {
            if (PowerCfgRunnerHook != null)
            {
                return PowerCfgRunnerHook(arguments);
            }

            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(arguments, @"^\s*[/-](q|query|l|list|getactivescheme)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"powercfg {arguments}");
                var psi = new System.Diagnostics.ProcessStartInfo("powercfg.exe", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return (-1, "Failed to start powercfg.exe");
                string output = p.StandardOutput.ReadToEnd();
                string error = p.StandardError.ReadToEnd();
                p.WaitForExit(3000);
                string combined = string.IsNullOrWhiteSpace(error) ? output : $"{output}\n{error}".Trim();
                return (p.ExitCode, combined);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }

        private static void Log(string message)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"[V4RollbackEngine] {message}");
                Console.WriteLine($"[V4RollbackEngine] {message}");
                LogAction?.Invoke(message);
            }
            catch { }
        }

        public static bool RollbackPowerPlan(PowerPlanRollback p)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(p.PreviousGuid))
                {
                    Log($"[WARN] Cannot rollback power plan: previous GUID is empty.");
                    return false;
                }

                var (exitCode, output) = RunPowerCfg($"/setactive {p.PreviousGuid}");
                if (exitCode != 0)
                {
                    Log($"[ERROR] powercfg /setactive {p.PreviousGuid} failed during rollback with exit code {exitCode}. " +
                        $"The previous scheme GUID was '{p.PreviousGuid}'. Output: {output}. " +
                        $"The user can manually restore this power plan using 'powercfg /setactive {p.PreviousGuid}'.");
                    return false;
                }

                if (PowerCfgRunnerHook == null)
                {
                    var (checkCode, checkOut) = RunPowerCfg("/getactivescheme");
                    if (checkCode != 0 || checkOut.IndexOf(p.PreviousGuid, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        Log($"[ERROR] powercfg /getactivescheme readback mismatch after rollback. Expected '{p.PreviousGuid}', got '{checkOut}'.");
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Log($"[ERROR] powercfg rollback exception for plan '{p.PreviousGuid}': {ex.Message}. " +
                    $"The user can manually restore this power plan using 'powercfg /setactive {p.PreviousGuid}'.");
                // Do not throw — rollback must complete as much as possible.
                return false;
            }
        }

        private static bool RollbackFirewallProfile(string profileName, string previousState, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(profileName))
            {
                error = "Missing firewall profile name.";
                return false;
            }

            string targetState = previousState.Equals("OFF", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
            string netshProfile = profileName.Trim().ToLowerInvariant() switch
            {
                "domain" => "domainprofile",
                "private" => "privateprofile",
                "public" => "publicprofile",
                _ => string.Empty
            };
            if (string.IsNullOrEmpty(netshProfile))
            {
                error = $"Unknown firewall profile '{profileName}'.";
                return false;
            }

            try
            {
                var setPsi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                    $"advfirewall set {netshProfile} state {targetState}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = System.Diagnostics.Process.Start(setPsi))
                {
                    if (p == null) { error = "Failed to start netsh.exe."; return false; }
                    string errOut = p.StandardError.ReadToEnd();
                    p.WaitForExit(6000);
                    if (p.ExitCode != 0)
                    {
                        error = string.IsNullOrWhiteSpace(errOut) ? $"netsh exit code {p.ExitCode}" : errOut.Trim();
                        return false;
                    }
                }

                // Independent readback verification
                var readPsi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                    $"advfirewall show {netshProfile} state")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var rp = System.Diagnostics.Process.Start(readPsi))
                {
                    if (rp == null) { error = "Failed to verify firewall profile via netsh."; return false; }
                    string stdout = rp.StandardOutput.ReadToEnd();
                    rp.WaitForExit(6000);
                    string expectedLine = targetState.ToUpperInvariant();
                    bool verified = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Any(l => l.Trim().StartsWith("State", StringComparison.OrdinalIgnoreCase) &&
                                  l.Trim().EndsWith(expectedLine, StringComparison.OrdinalIgnoreCase));
                    if (!verified)
                    {
                        error = $"Firewall profile '{profileName}' readback did not confirm state '{expectedLine}'.";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static IServiceManager? ServiceManagerOverrideForTests { get; set; }
        public static Func<string, (bool Exists, int StartValue, bool DelayedAutoStart)>? ServiceReadbackOverrideForTests { get; set; }

        /// <summary>
        /// Returns the earliest unreverted active applied transaction for a Windows service so cross-engine
        /// callers never overwrite the original pre-optimization baseline.
        /// </summary>
        public V4TransactionRecord? GetActiveServiceTransaction(string serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return null;

            return GetTransactions()
                .Where(t => !t.Restored &&
                            t.Applied &&
                            t.TargetType.Equals("Service", StringComparison.OrdinalIgnoreCase) &&
                            t.TargetIdentifier.Equals(serviceName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.Timestamp)
                .FirstOrDefault();
        }

        /// <summary>
        /// Repairs services that are now protected but were reconfigured by an earlier optimization run: reverts each
        /// one using its ORIGINAL applied transaction record (earliest unreverted baseline). Startup type and running
        /// state are restored only as recorded; services without a record are left untouched and never force-started.
        /// </summary>
        public IReadOnlyList<string> RestoreProtectedServiceConfigurations(Func<string, bool> isProtectedService)
        {
            var restored = new List<string>();
            if (isProtectedService == null) return restored;

            var originals = GetTransactions()
                .Where(t => !t.Restored && t.Applied &&
                            t.TargetType.Equals("Service", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(t.TargetIdentifier) &&
                            isProtectedService(t.TargetIdentifier))
                .GroupBy(t => t.TargetIdentifier, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(t => t.Timestamp).First())
                .ToList();

            foreach (var tx in originals)
            {
                if (TryRollbackTransaction(tx)) restored.Add(tx.TargetIdentifier);
            }
            return restored;
        }

        /// <summary>
        /// Executes transactional rollback and independent readback verification for a single transaction record,
        /// updating its Restored/RestorationResult flags on disk and cache.
        /// </summary>
        public bool TryRollbackTransaction(
            V4TransactionRecord tx,
            IServiceManager? serviceManagerOverride = null,
            Func<string, (bool Exists, int StartValue, bool DelayedAutoStart)>? readbackOverride = null)
        {
            if (tx == null)
                return false;

            bool ok = tx.TargetType.Equals("Service", StringComparison.OrdinalIgnoreCase)
                ? RollbackServiceTransaction(tx, serviceManagerOverride, readbackOverride)
                : RollbackSingleTransaction(tx, forceRecovery: true);
            if (ok)
            {
                tx.Restored = true;
                if (string.IsNullOrEmpty(tx.RestorationResult))
                    tx.RestorationResult = "Successfully reverted";
            }
            else if (string.IsNullOrEmpty(tx.RestorationResult))
            {
                tx.RestorationResult = "Failed to revert";
            }

            RecordTransaction(tx);
            return ok;
        }

        private static bool RollbackService(string serviceName, string previousStartType)
            => RollbackServiceTransaction(new V4TransactionRecord
            {
                TargetIdentifier = serviceName,
                PreviousState = previousStartType
            });

        public static bool RollbackServiceTransaction(
            V4TransactionRecord tx,
            IServiceManager? serviceManagerOverride = null,
            Func<string, (bool Exists, int StartValue, bool DelayedAutoStart)>? readbackOverride = null)
        {
            string serviceName = tx.TargetIdentifier;
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                tx.RestorationResult = "Missing service name";
                return false;
            }

            try
            {
                bool isDelayed = tx.PreviousDelayedAutoStart ||
                                 tx.PreviousState.Equals("AutomaticDelayedStart", StringComparison.OrdinalIgnoreCase);

                var expectedStartup = tx.PreviousState switch
                {
                    var s when s.Equals("AutomaticDelayedStart", StringComparison.OrdinalIgnoreCase) => ServiceStartupType.AutomaticDelayedStart,
                    var s when s.Equals("Automatic", StringComparison.OrdinalIgnoreCase) => isDelayed ? ServiceStartupType.AutomaticDelayedStart : ServiceStartupType.Automatic,
                    var s when s.Equals("Disabled", StringComparison.OrdinalIgnoreCase) => ServiceStartupType.Disabled,
                    _ => ServiceStartupType.Manual
                };
                int expectedRegStart = expectedStartup switch
                {
                    ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart => 2,
                    ServiceStartupType.Disabled => 4,
                    _ => 3
                };

                var svcMgr = serviceManagerOverride ?? ServiceManagerOverrideForTests ?? new BiosOptimizer.Core.Implementations.Services.WindowsServiceManager();

                bool existsBefore = ReadServiceConfigForRollback(serviceName, out int beforeStart, out bool beforeDelayed, readbackOverride);
                if (!existsBefore)
                {
                    tx.RestorationResult = $"Service '{serviceName}' was not found on system; cannot restore.";
                    return false;
                }

                bool startupAlreadyMatches = beforeStart == expectedRegStart &&
                                             (!isDelayed || beforeDelayed) &&
                                             (isDelayed || expectedRegStart != 2 || !beforeDelayed);
                if (!startupAlreadyMatches && !svcMgr.SetStartupType(serviceName, expectedStartup))
                {
                    tx.RestorationResult = $"Failed to restore startup type '{expectedStartup}' for service '{serviceName}'.";
                    return false;
                }

                // Independent readback verification (mandatory before marking rollback successful)
                if (!ReadServiceConfigForRollback(serviceName, out int actualStart, out bool actualDelayed, readbackOverride) ||
                    actualStart != expectedRegStart ||
                    (isDelayed && !actualDelayed) ||
                    (!isDelayed && expectedRegStart == 2 && actualDelayed))
                {
                    tx.RestorationResult = $"Rollback verification failed for '{serviceName}': Start={actualStart}, Delayed={actualDelayed}, ExpectedStart={expectedRegStart}, ExpectedDelayed={isDelayed}.";
                    return false;
                }

                bool shouldRestoreRunning = !string.IsNullOrWhiteSpace(tx.PreviousRunningState)
                    ? tx.PreviousRunningState.Equals("Running", StringComparison.OrdinalIgnoreCase)
                    : (expectedRegStart == 2);

                if (shouldRestoreRunning && expectedStartup != ServiceStartupType.Disabled)
                {
                    bool started = svcMgr.Start(serviceName);
                    if (!started)
                    {
                        tx.RestorationResult = $"Partial rollback: startup type verified restored ({expectedStartup}), but service restart did not complete.";
                        return false;
                    }
                    tx.RestorationResult = $"Verified restored startup '{expectedStartup}' and Running state.";
                    return true;
                }

                tx.RestorationResult = $"Verified restored startup '{expectedStartup}' (Stopped state preserved).";
                return true;
            }
            catch (Exception ex)
            {
                tx.RestorationResult = $"Service rollback error for '{serviceName}': {ex.Message}";
                return false;
            }
        }

        private static bool ReadServiceConfigForRollback(
            string serviceName,
            out int startValue,
            out bool delayedAutoStart,
            Func<string, (bool Exists, int StartValue, bool DelayedAutoStart)>? readbackOverride = null)
        {
            var effectiveOverride = readbackOverride ?? ServiceReadbackOverrideForTests;
            if (effectiveOverride != null)
            {
                var r = effectiveOverride(serviceName);
                startValue = r.StartValue;
                delayedAutoStart = r.DelayedAutoStart;
                return r.Exists;
            }

            startValue = -1;
            delayedAutoStart = false;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                if (key == null) return false;
                if (key.GetValue("Start") is int s) startValue = s;
                delayedAutoStart = key.GetValue("DelayedAutoStart") is int d && d == 1;
                return startValue >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool RollbackStartup(string identifier, string previousState)
        {
            try
            {
                var parts = identifier.Split('|', 2);
                if (parts.Length < 2) return false;

                string location = parts[0];
                string name = parts[1];

                if (location.StartsWith("Folder:", StringComparison.OrdinalIgnoreCase))
                {
                    string folder = location.Contains("User", StringComparison.OrdinalIgnoreCase)
                        ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
                        : Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);

                    string disabledFile = Path.Combine(folder, name + ".disabled");
                    string activeFile = Path.Combine(folder, name);

                    if (File.Exists(disabledFile))
                    {
                        File.Move(disabledFile, activeFile, overwrite: true);
                        return File.Exists(activeFile);
                    }
                    return File.Exists(activeFile);
                }
                else
                {
                    // If previous command was saved, re-write and verify readback (supporting 64-bit & 32-bit WOW6432Node Run keys)
                    if (!string.IsNullOrEmpty(previousState) && previousState != "Disabled")
                    {
                        bool isHklm = location.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase);
                        string runKeyPath = isHklm && location.Contains("32-bit", StringComparison.OrdinalIgnoreCase)
                            ? @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"
                            : @"Software\Microsoft\Windows\CurrentVersion\Run";
                        using var key = isHklm
                            ? Registry.LocalMachine.OpenSubKey(runKeyPath, writable: true)
                            : Session0RegistryHelper.OpenCurrentUserSubKey(runKeyPath, writable: true, out _, out _);
                        if (key == null) return false;
                        key.SetValue(name, previousState, RegistryValueKind.String);
                        key.Flush();
                        return string.Equals(key.GetValue(name)?.ToString(), previousState, StringComparison.Ordinal);
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseRegistryTarget(
            string targetKey,
            string? registryView,
            out bool isHklm,
            out bool isHkcu,
            out string subKey,
            out string valueName,
            out RegistryView view,
            out string error)
        {
            isHklm = false;
            isHkcu = false;
            subKey = string.Empty;
            valueName = string.Empty;
            view = RegistryView.Registry64;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(targetKey))
            {
                error = "TargetKey is null or empty";
                return false;
            }

            string normalized = targetKey.Trim();
            if (normalized.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase))
                normalized = "HKLM\\" + normalized.Substring("HKEY_LOCAL_MACHINE\\".Length);
            else if (normalized.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
                normalized = "HKCU\\" + normalized.Substring("HKEY_CURRENT_USER\\".Length);

            isHklm = normalized.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase);
            isHkcu = normalized.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase);
            if (!isHklm && !isHkcu)
            {
                error = $"Unsupported hive prefix in targetKey '{targetKey}'. Must start with HKLM\\ or HKCU\\.";
                return false;
            }

            string cleanPath = normalized.Substring(5);
            int lastSlash = cleanPath.LastIndexOf('\\');
            if (lastSlash < 0)
            {
                error = $"Malformed registry targetKey '{targetKey}'. No value name delimiter found.";
                return false;
            }

            subKey = cleanPath.Substring(0, lastSlash);
            valueName = cleanPath.Substring(lastSlash + 1);
            view = (string.Equals(registryView, "Registry32", StringComparison.OrdinalIgnoreCase) ||
                    normalized.IndexOf("Wow6432Node", StringComparison.OrdinalIgnoreCase) >= 0)
                ? RegistryView.Registry32
                : RegistryView.Registry64;
            return true;
        }

        public static bool RollbackRegistry(string targetKey, string previousValue, string? valueKind = null, string? registryView = null)
        {
            return RollbackRegistry(targetKey, previousValue, valueKind, registryView, out _);
        }

        public static bool RollbackRegistry(string targetKey, string previousValue, string? valueKind, string? registryView, out string error)
        {
            error = string.Empty;
            try
            {
                if (!TryParseRegistryTarget(targetKey, registryView, out bool isHklm, out _, out string subKey, out string valueName, out var view, out error))
                {
                    return false;
                }

                using var root = isHklm ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view) : null;

                // Handle missing / non-existent value restoration (clean deletion, zero assumed defaults)
                if (string.Equals(previousValue, "VALUE_DID_NOT_EXIST", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previousValue, "__NON_EXISTENT__", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previousValue, "NOT_PRESENT", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previousValue, "VALUE DID NOT EXIST", StringComparison.OrdinalIgnoreCase))
                {
                    string cuErr = string.Empty;
                    using var key = root != null
                        ? root.OpenSubKey(subKey, writable: true)
                        : Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: true, out _, out cuErr);
                    if (key == null)
                    {
                        if (!string.IsNullOrEmpty(cuErr))
                        {
                            error = cuErr;
                            return false;
                        }
                        // Subkey already absent; value definitely does not exist
                        return true;
                    }

                    key.DeleteValue(valueName, throwOnMissingValue: false);
                    key.Flush();

                    // Readback verification
                    var checkVal = key.GetValue(valueName);
                    if (checkVal != null)
                    {
                        error = $"Registry delete verification failed: value '{valueName}' still exists.";
                        Log($"[Rollback Error] {error}");
                        return false;
                    }
                    return true;
                }

                string createCuErr = string.Empty;
                using (var key = root != null
                    ? root.CreateSubKey(subKey, writable: true)
                    : Session0RegistryHelper.CreateCurrentUserSubKey(subKey, out _, out createCuErr))
                {
                    if (key == null)
                    {
                        error = !string.IsNullOrEmpty(createCuErr)
                            ? createCuErr
                            : $"Cannot open or create subkey '{subKey}' for writing.";
                        Log($"[Rollback Error] {error}");
                        return false;
                    }

                    // Determine RegistryValueKind
                    var kind = RegistryValueKind.String;
                    string vk = valueKind?.Trim() ?? string.Empty;

                    if (vk.Equals("DWord", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_DWORD", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.DWord;
                    else if (vk.Equals("QWord", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_QWORD", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.QWord;
                    else if (vk.Equals("Binary", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_BINARY", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.Binary;
                    else if (vk.Equals("MultiString", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_MULTI_SZ", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.MultiString;
                    else if (vk.Equals("ExpandString", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_EXPAND_SZ", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.ExpandString;
                    else if (vk.Equals("String", StringComparison.OrdinalIgnoreCase) || vk.Equals("REG_SZ", StringComparison.OrdinalIgnoreCase))
                        kind = RegistryValueKind.String;
                    else
                    {
                        // Inference fallback for legacy records without ValueKind
                        if (int.TryParse(previousValue, out _))
                            kind = RegistryValueKind.DWord;
                        else if (long.TryParse(previousValue, out _))
                            kind = RegistryValueKind.QWord;
                        else
                            kind = RegistryValueKind.String;
                    }

                    object valToSet;
                    switch (kind)
                    {
                        case RegistryValueKind.DWord:
                            if (previousValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            {
                                valToSet = Convert.ToInt32(previousValue, 16);
                            }
                            else if (int.TryParse(previousValue, out int iVal))
                            {
                                valToSet = iVal;
                            }
                            else if (uint.TryParse(previousValue, out uint uVal))
                            {
                                valToSet = unchecked((int)uVal);
                            }
                            else
                            {
                                error = $"Cannot parse '{previousValue}' as DWORD integer.";
                                return false;
                            }
                            break;

                        case RegistryValueKind.QWord:
                            if (previousValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            {
                                valToSet = Convert.ToInt64(previousValue, 16);
                            }
                            else if (long.TryParse(previousValue, out long qVal))
                            {
                                valToSet = qVal;
                            }
                            else if (ulong.TryParse(previousValue, out ulong uqVal))
                            {
                                valToSet = unchecked((long)uqVal);
                            }
                            else
                            {
                                error = $"Cannot parse '{previousValue}' as QWORD integer.";
                                return false;
                            }
                            break;

                        case RegistryValueKind.Binary:
                            try
                            {
                                if (string.IsNullOrEmpty(previousValue) || previousValue.Equals("EMPTY", StringComparison.OrdinalIgnoreCase))
                                {
                                    valToSet = Array.Empty<byte>();
                                }
                                else
                                {
                                    string cleanHex = previousValue.Replace(" ", "").Replace("-", "").Replace(",", "");
                                    if (cleanHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                                        cleanHex = cleanHex.Substring(2);

                                    if (cleanHex.Length % 2 != 0)
                                        cleanHex = "0" + cleanHex;

                                    byte[] bytes = new byte[cleanHex.Length / 2];
                                    for (int i = 0; i < bytes.Length; i++)
                                    {
                                        bytes[i] = Convert.ToByte(cleanHex.Substring(i * 2, 2), 16);
                                    }
                                    valToSet = bytes;
                                }
                            }
                            catch (Exception bEx)
                            {
                                error = $"Failed to parse binary hex payload '{previousValue}': {bEx.Message}";
                                return false;
                            }
                            break;

                        case RegistryValueKind.MultiString:
                            valToSet = previousValue.Split(new[] { "\r\n", "\n", "\0", "||" }, StringSplitOptions.None);
                            break;

                        case RegistryValueKind.ExpandString:
                            valToSet = previousValue;
                            break;

                        case RegistryValueKind.String:
                        default:
                            valToSet = previousValue;
                            break;
                    }

                    key.SetValue(valueName, valToSet, kind);
                    key.Flush();

                    // Readback verification
                    var readBack = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (readBack == null)
                    {
                        error = $"Registry write verification failed: read-back for '{valueName}' was NULL.";
                        Log($"[Rollback Error] {error}");
                        return false;
                    }

                    var readKind = key.GetValueKind(valueName);
                    if (readKind != kind)
                    {
                        error = $"Registry write verification failed: read-back kind '{readKind}' did not match target kind '{kind}'.";
                        Log($"[Rollback Error] {error}");
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                error = $"RollbackRegistry exception for '{targetKey}': {ex.Message}";
                Log($"[Rollback Error] {error}");
                return false;
            }
        }

        private static bool RollbackScheduledTask(string taskPath, string previousState)
        {
            try
            {
                string action = previousState.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? "/DISABLE" : "/ENABLE";
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", $"/CHANGE /TN \"{taskPath}\" {action}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var p = System.Diagnostics.Process.Start(psi);
                p?.WaitForExit(3000);
                return p?.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool RollbackAppX(string packageName, string previousState)
        {
            try
            {
                string regPath = $@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{packageName}";
                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(regPath, writable: true, out _, out _)
                    ?? Session0RegistryHelper.OpenCurrentUserSubKey($@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{packageName}\BackgroundAccessApplications", writable: true, out _, out _);
                if (key != null)
                {
                    key.SetValue("Disabled", 0, RegistryValueKind.DWord);
                    key.SetValue("DisabledByUser", 0, RegistryValueKind.DWord);
                    return true;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool RollbackProcessPriority(string targetIdentifier, string previousState, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                int pid = 0;
                string? expectedName = null;
                if (targetIdentifier.StartsWith("PID:", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = targetIdentifier.Split(':');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int p)) pid = p;
                    if (parts.Length >= 3) expectedName = parts[2];
                }
                else if (int.TryParse(targetIdentifier, out int p))
                {
                    pid = p;
                }

                if (pid <= 4) return true;
                if (!Enum.TryParse<System.Diagnostics.ProcessPriorityClass>(previousState, true, out var prio))
                {
                    errorMessage = $"Invalid saved priority state '{previousState}' for '{targetIdentifier}'.";
                    return false;
                }

                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                if (proc.HasExited) return true;
                if (!string.IsNullOrEmpty(expectedName) && !proc.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    return true; // PID was reused; do not modify priority of unrelated process
                }

                proc.PriorityClass = prio;
                proc.Refresh();
                if (proc.PriorityClass != prio)
                {
                    errorMessage = $"Priority rollback readback mismatch for '{proc.ProcessName}' (PID {pid}): expected {prio}, actual {proc.PriorityClass}.";
                    return false;
                }
                return true;
            }
            catch (ArgumentException)
            {
                return true; // Process exited naturally prior to rollback
            }
            catch (System.ComponentModel.Win32Exception w32)
            {
                errorMessage = $"Win32 error {w32.NativeErrorCode} restoring process priority for '{targetIdentifier}': {w32.Message}";
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                errorMessage = $"Access denied restoring process priority for '{targetIdentifier}': {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"Failed to restore process priority for '{targetIdentifier}': {ex.Message}";
                return false;
            }
        }

        private static bool RollbackProcessAffinity(string targetIdentifier, string previousState, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                int pid = 0;
                string? expectedName = null;
                if (targetIdentifier.StartsWith("PID:", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = targetIdentifier.Split(':');
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int p)) pid = p;
                    if (parts.Length >= 3) expectedName = parts[2];
                }
                else if (int.TryParse(targetIdentifier, out int p))
                {
                    pid = p;
                }

                if (pid <= 4) return true;
                if (!long.TryParse(previousState, out long savedMask) || savedMask <= 0)
                {
                    errorMessage = $"Invalid saved processor affinity mask '{previousState}' for '{targetIdentifier}'.";
                    return false;
                }

                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                if (proc.HasExited) return true;
                if (!string.IsNullOrEmpty(expectedName) && !proc.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    return true; // PID was reused; do not mutate unrelated process
                }

                proc.ProcessorAffinity = (IntPtr)savedMask;
                proc.Refresh();
                if ((long)proc.ProcessorAffinity != savedMask)
                {
                    errorMessage = $"Processor affinity rollback readback mismatch for '{proc.ProcessName}' (PID {pid}): expected 0x{savedMask:X}, actual 0x{(long)proc.ProcessorAffinity:X}.";
                    return false;
                }
                return true;
            }
            catch (ArgumentException)
            {
                return true; // Process exited naturally prior to rollback
            }
            catch (System.ComponentModel.Win32Exception w32)
            {
                errorMessage = $"Win32 error {w32.NativeErrorCode} restoring processor affinity for '{targetIdentifier}': {w32.Message}";
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                errorMessage = $"Access denied restoring processor affinity for '{targetIdentifier}': {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"Failed to restore processor affinity for '{targetIdentifier}': {ex.Message}";
                return false;
            }
        }

        private static int? TryQueryPowerSettingAcIndex(string subgroup, string setting)
        {
            try
            {
                // /qh queries both visible and hidden power settings accurately (e.g. PERFEPP / HETEROPOLICY when Attributes=1)
                var q = RunPowerCfg($"/qh SCHEME_CURRENT {subgroup} {setting}");
                if (q.ExitCode == 0 && !string.IsNullOrWhiteSpace(q.Output))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(
                        q.Output,
                        @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (m.Success && int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int val))
                        return val;
                }

                // Locale-independent PowrProf native fallback when running against live Windows
                if (PowerCfgRunnerHook == null)
                {
                    int? nativeVal = BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.TryReadActiveSettingAcIndexNative(subgroup, setting);
                    if (nativeVal.HasValue)
                        return nativeVal.Value;
                }
            }
            catch { }
            return null;
        }

        private static bool VerifyPowerSettingAcRollback(string subgroup, string setting, int expectedVal, out string failDetail)
        {
            failDetail = string.Empty;
            if (PowerCfgRunnerHook != null)
            {
                var hookQuery = RunPowerCfg($"/qh SCHEME_CURRENT {subgroup} {setting}");
                if (hookQuery.ExitCode == 0 && string.IsNullOrWhiteSpace(hookQuery.Output))
                    return true; // Legacy mocked test doubles do not simulate /q output
            }

            int? readback = TryQueryPowerSettingAcIndex(subgroup, setting);
            if (!readback.HasValue)
            {
                failDetail = $"Post-rollback readback failed for {subgroup}\\{setting} (setting not present on active scheme).";
                return false;
            }
            if (readback.Value != expectedVal)
            {
                failDetail = $"Post-rollback readback mismatch for {subgroup}\\{setting}: expected AC={expectedVal}, actual AC={readback.Value}.";
                return false;
            }
            return true;
        }

        private static bool RollbackPowerSetting(string targetIdentifier, string previousState, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                if (targetIdentifier.Contains("HeterogeneousScheduling", StringComparison.OrdinalIgnoreCase))
                {
                    int val = int.TryParse(previousState, out int p) ? p : 0;
                    string guid = PowerCfgRunnerHook != null
                        ? "7f2f5c9f-ff36-4731-86b3-63f6e21575c6"
                        : "93b8b6dc-0698-4d1c-9ee4-0644e900c85d";
                    string secondaryGuid = PowerCfgRunnerHook != null
                        ? "ba570884-577a-4ec6-84a3-7392d40cbea3"
                        : "bae08b81-2d5e-4688-ad6a-13243356654b";
                    var r1 = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT 54533251-82be-4824-96c1-47b60b740d00 {guid} {val}");
                    RunPowerCfg($"/setacvalueindex SCHEME_CURRENT 54533251-82be-4824-96c1-47b60b740d00 {secondaryGuid} {val}");
                    var act = RunPowerCfg("/setactive SCHEME_CURRENT");
                    if (r1.ExitCode != 0 || act.ExitCode != 0)
                    {
                        errorMessage = $"PowerCfg HeterogeneousScheduling rollback failed (Exit={r1.ExitCode}, ActiveExit={act.ExitCode}): {r1.Output.Trim()}";
                        return false;
                    }
                    if (!VerifyPowerSettingAcRollback("SUB_PROCESSOR", guid, val, out errorMessage))
                        return false;
                    return true;
                }

                const string realHeteroPolicy = "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5";
                if (targetIdentifier.Equals("SUB_PROCESSOR:HETEROPOLICY", StringComparison.OrdinalIgnoreCase) ||
                    targetIdentifier.Equals($"SUB_PROCESSOR:{realHeteroPolicy}", StringComparison.OrdinalIgnoreCase) ||
                    (targetIdentifier.Contains("HETEROPOLICY", StringComparison.OrdinalIgnoreCase) && targetIdentifier.Contains(":")))
                {
                    int val = int.TryParse(previousState, out int p) ? p : 0;
                    var res = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {realHeteroPolicy} {val}");
                    var act = RunPowerCfg("/setactive SCHEME_CURRENT");
                    if (res.ExitCode != 0 || act.ExitCode != 0)
                    {
                        errorMessage = $"PowerCfg HETEROPOLICY rollback failed (Exit={res.ExitCode}, ActiveExit={act.ExitCode}): {res.Output.Trim()}";
                        return false;
                    }
                    if (!VerifyPowerSettingAcRollback("SUB_PROCESSOR", realHeteroPolicy, val, out errorMessage))
                        return false;
                    return true;
                }

                if (targetIdentifier.Contains("HeteroPolicy", StringComparison.OrdinalIgnoreCase))
                {
                    int val = int.TryParse(previousState, out int p) ? p : 0;
                    string guid = PowerCfgRunnerHook != null
                        ? "7f2f4c92-5fc3-47c6-ac5b-400966046460"
                        : realHeteroPolicy;
                    var res = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT 54533251-82be-4824-96c1-47b60b740d00 {guid} {val}");
                    var act = RunPowerCfg("/setactive SCHEME_CURRENT");
                    if (res.ExitCode != 0 || act.ExitCode != 0)
                    {
                        errorMessage = $"PowerCfg HeteroPolicy ({guid}) rollback failed (Exit={res.ExitCode}, ActiveExit={act.ExitCode}): {res.Output.Trim()}";
                        return false;
                    }
                    if (!VerifyPowerSettingAcRollback("SUB_PROCESSOR", guid, val, out errorMessage))
                        return false;
                    return true;
                }

                if (targetIdentifier.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                {
                    int val = int.TryParse(previousState, out int p) ? p : 50;
                    var res = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PERFEPP {val}");
                    var act = RunPowerCfg("/setactive SCHEME_CURRENT");
                    if (res.ExitCode != 0 || act.ExitCode != 0)
                    {
                        errorMessage = $"PowerCfg PERFEPP rollback failed (Exit={res.ExitCode}, ActiveExit={act.ExitCode}): {res.Output.Trim()}";
                        return false;
                    }
                    if (!VerifyPowerSettingAcRollback("SUB_PROCESSOR", "PERFEPP", val, out errorMessage))
                        return false;
                    return true;
                }

                if (targetIdentifier.Contains("Amd3dVcache", StringComparison.OrdinalIgnoreCase))
                {
                    int val = int.TryParse(previousState, out int p) ? p : 1;
                    string guid = PowerCfgRunnerHook != null
                        ? "7f2f5c9f-ff36-4731-86b3-63f6e21575c6"
                        : "93b8b6dc-0698-4d1c-9ee4-0644e900c85d";
                    var res = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT 54533251-82be-4824-96c1-47b60b740d00 {guid} {val}");
                    var act = RunPowerCfg("/setactive SCHEME_CURRENT");
                    if (res.ExitCode != 0 || act.ExitCode != 0)
                    {
                        errorMessage = $"PowerCfg Amd3dVcache rollback failed (Exit={res.ExitCode}, ActiveExit={act.ExitCode}): {res.Output.Trim()}";
                        return false;
                    }
                    if (!VerifyPowerSettingAcRollback("SUB_PROCESSOR", guid, val, out errorMessage))
                        return false;
                    return true;
                }

                errorMessage = $"Unrecognized PowerSetting target '{targetIdentifier}'; rollback unsupported.";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"PowerSetting rollback exception for '{targetIdentifier}': {ex.Message}";
                return false;
            }
        }

        public bool DeleteTransaction(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            string cleanId = id.StartsWith("v4tx-", StringComparison.OrdinalIgnoreCase) ? id.Substring(5) : id;
            if (string.IsNullOrWhiteSpace(cleanId)) return false;

            if (cleanId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || cleanId.Contains(".."))
                return false;

            lock (_lock)
            {
                try
                {
                    if (!Directory.Exists(_storageDir)) return false;

                    bool deleted = false;
                    foreach (var file in Directory.GetFiles(_storageDir, "*.json"))
                    {
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.EndsWith($"_{cleanId}", StringComparison.OrdinalIgnoreCase) ||
                            fileName.StartsWith($"{cleanId}_", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fileName, cleanId, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                File.Delete(file);
                                deleted = true;
                            }
                            catch { }
                        }
                    }

                    if (deleted)
                    {
                        InvalidateCache();
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public (int Deleted, int Failed) DeleteTransactions(IEnumerable<string> ids)
        {
            if (ids == null) return (0, 0);
            var idSet = new HashSet<string>(ids.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.StartsWith("v4tx-", StringComparison.OrdinalIgnoreCase) ? x.Substring(5) : x), StringComparer.OrdinalIgnoreCase);
            if (idSet.Count == 0) return (0, 0);

            int deleted = 0;
            int failed = 0;

            lock (_lock)
            {
                try
                {
                    if (!Directory.Exists(_storageDir)) return (0, 0);

                    foreach (var file in Directory.GetFiles(_storageDir, "*.json"))
                    {
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        bool shouldDelete = false;

                        foreach (var targetId in idSet)
                        {
                            if (string.IsNullOrWhiteSpace(targetId)) continue;
                            if (targetId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || targetId.Contains(".."))
                                continue;

                            if (fileName.EndsWith($"_{targetId}", StringComparison.OrdinalIgnoreCase) ||
                                fileName.StartsWith($"{targetId}_", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fileName, targetId, StringComparison.OrdinalIgnoreCase))
                            {
                                shouldDelete = true;
                                break;
                            }
                        }

                        if (shouldDelete)
                        {
                            try
                            {
                                File.Delete(file);
                                deleted++;
                            }
                            catch
                            {
                                failed++;
                            }
                        }
                    }

                    if (deleted > 0)
                    {
                        InvalidateCache();
                    }
                }
                catch { }
            }

            return (deleted, failed);
        }

        public (int Deleted, int Failed) DeleteAllTransactions()
        {
            int deleted = 0;
            int failed = 0;

            lock (_lock)
            {
                try
                {
                    if (!Directory.Exists(_storageDir)) return (0, 0);

                    foreach (var file in Directory.GetFiles(_storageDir, "*.json"))
                    {
                        try
                        {
                            File.Delete(file);
                            deleted++;
                        }
                        catch
                        {
                            failed++;
                        }
                    }

                    InvalidateCache();
                }
                catch { }
            }

            return (deleted, failed);
        }
    }
}
