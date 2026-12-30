#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BiosOptimizer.Core.Common;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    /// <summary>
    /// Atomic backup and history persistence for Emulator package operations & 83-tweak performance settings.
    /// Also generates exportable selected-package JSON backups and recovery guides.
    /// </summary>
    public sealed class EmulatorBackupService
    {
        private readonly string _packageStorePath;
        private readonly string _perfStorePath;
        private readonly string _fpsBoostStorePath;
        private readonly string _baseDir;
        private readonly object _lock = new();
        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        public EmulatorBackupService(string? customDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(customDir)
                ? AppEnvironment.ResolveWritableDataDirectory("EmulatorDebloater")
                : customDir;
            Directory.CreateDirectory(dir);
            _baseDir = dir;
            _packageStorePath = Path.Combine(dir, "package_transactions.json");
            _perfStorePath = Path.Combine(dir, "performance_transactions.json");
            _fpsBoostStorePath = Path.Combine(dir, "ff_fps_boost_transactions.json");
        }

        public List<EmulatorTransactionEntryDto> GetPackageHistory()
        {
            lock (_lock)
            {
                return LoadList<EmulatorTransactionEntryDto>(_packageStorePath)
                    .OrderByDescending(x => x.TimestampUtc)
                    .ToList();
            }
        }

        public void RecordPackageTransactions(IEnumerable<EmulatorTransactionEntryDto> entries)
        {
            lock (_lock)
            {
                var list = LoadList<EmulatorTransactionEntryDto>(_packageStorePath);
                list.AddRange(entries);
                SaveList(_packageStorePath, list.TakeLast(1500).ToList());
            }
        }

        public void MarkPackageTransactionsRestored(IEnumerable<string> txIds)
        {
            var idSet = new HashSet<string>(txIds, StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                var list = LoadList<EmulatorTransactionEntryDto>(_packageStorePath);
                foreach (var entry in list)
                {
                    if (idSet.Contains(entry.TransactionId))
                    {
                        entry.Restored = true;
                        entry.RestoredAtUtc = DateTime.UtcNow;
                    }
                }
                SaveList(_packageStorePath, list);
            }
        }

        public List<EmulatorPerformanceHistoryEntryDto> GetPerformanceHistory()
        {
            lock (_lock)
            {
                return LoadList<EmulatorPerformanceHistoryEntryDto>(_perfStorePath)
                    .OrderByDescending(x => x.TimestampUtc)
                    .ToList();
            }
        }

        public void RecordPerformanceTransactions(IEnumerable<EmulatorPerformanceHistoryEntryDto> entries)
        {
            lock (_lock)
            {
                var list = LoadList<EmulatorPerformanceHistoryEntryDto>(_perfStorePath);
                list.AddRange(entries);
                SaveList(_perfStorePath, list.TakeLast(2500).ToList());
            }
        }

        public void MarkPerformanceEntriesRolledBack(IEnumerable<string> entryIds)
        {
            var set = new HashSet<string>(entryIds, StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                var list = LoadList<EmulatorPerformanceHistoryEntryDto>(_perfStorePath);
                foreach (var item in list)
                {
                    if (set.Contains(item.EntryId))
                    {
                        item.RolledBack = true;
                        item.RolledBackAtUtc = DateTime.UtcNow;
                    }
                }
                SaveList(_perfStorePath, list);
            }
        }

        public static (string BackupJson, string RecoveryGuide) BuildPackageBackupAndRecoveryGuide(
            string instanceId,
            string deviceSerial,
            IEnumerable<EmulatorPackageDto> selectedPackages,
            EmulatorPackageOperation op)
        {
            var list = selectedPackages.ToList();
            string exportJson = JsonSerializer.Serialize(new
            {
                exportedAtUtc = DateTime.UtcNow,
                instanceId,
                deviceSerial,
                operation = op.ToString(),
                packages = list.Select(p => new
                {
                    p.PackageId,
                    p.ApplicationName,
                    p.Category,
                    p.IsSystemApp,
                    p.CurrentState
                })
            }, JsonOpts);

            var sb = new StringBuilder();
            sb.AppendLine($"Emulator Debloater Recovery Guide ({DateTime.UtcNow:u})");
            sb.AppendLine($"Target: {instanceId} ({deviceSerial})");
            sb.AppendLine();
            sb.AppendLine("To re-enable disabled system packages:");
            foreach (var p in list.Where(x => x.IsSystemApp))
            {
                sb.AppendLine($"  adb -s {deviceSerial} shell pm enable --user 0 {p.PackageId}");
                sb.AppendLine($"  (if uninstalled for user 0): adb -s {deviceSerial} shell cmd package install-existing --user 0 {p.PackageId}");
            }
            sb.AppendLine();
            sb.AppendLine("For removed user-installed APKs, reinstall from Google Play Store or local APK.");
            return (exportJson, sb.ToString());
        }

        public (bool HadBackup, string BackupPath) BackupExistingFile(string sourcePath, string label)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                return (false, string.Empty);

            lock (_lock)
            {
                try
                {
                    string backupDir = Path.Combine(_baseDir, "ff_fps_boost_backups");
                    Directory.CreateDirectory(backupDir);
                    string safeLabel = string.Concat(label.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
                    string dest = Path.Combine(backupDir, $"{safeLabel}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Path.GetFileName(sourcePath)}.bak");
                    File.Copy(sourcePath, dest, overwrite: true);
                    return (true, dest);
                }
                catch
                {
                    return (false, string.Empty);
                }
            }
        }

        public void RecordFpsBoostTransaction(FpsBoostTransactionRecord entry)
        {
            lock (_lock)
            {
                var list = LoadList<FpsBoostTransactionRecord>(_fpsBoostStorePath);
                list.Add(entry);
                SaveList(_fpsBoostStorePath, list.TakeLast(100).ToList());
            }
        }

        public sealed class FpsBoostTransactionRecord
        {
            public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
            public string Target { get; set; } = string.Empty;
            public string InstallDir { get; set; } = string.Empty;
            public string DeployedDllPath { get; set; } = string.Empty;
            public string DeployedDllSha256 { get; set; } = string.Empty;
            public string BackupPath { get; set; } = string.Empty;
            public bool Success { get; set; }
            public string Message { get; set; } = string.Empty;
        }

        private static List<T> LoadList<T>(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path));
                    if (items != null) return items;
                }
            }
            catch { }
            return new List<T>();
        }

        private static void SaveList<T>(string path, List<T> items)
        {
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
                if (File.Exists(path))
                    File.Replace(tmp, path, null, ignoreMetadataErrors: true);
                else
                    File.Move(tmp, path, true);
            }
            catch { }
        }
    }
}
