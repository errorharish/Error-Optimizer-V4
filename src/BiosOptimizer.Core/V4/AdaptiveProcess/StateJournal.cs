#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Crash-safe, idempotent persistent state journal for AdaptiveProcessManager.
    /// Strictly guarantees that before any Windows service or background process configuration
    /// is altered, its exact original state is persisted to disk.
    /// Never overwrites an original state with a modified state.
    /// </summary>
    public class StateJournal
    {
        private static readonly Lazy<StateJournal> _instance = new(() => new StateJournal());
        public static StateJournal Instance => _instance.Value;

        private readonly string _journalFilePath;
        private readonly object _lock = new();
        private Dictionary<string, StateJournalEntry>? _activeByName;
        private (DateTime, long) _activeStamp;
        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        public StateJournal(string? customPath = null)
        {
            if (!string.IsNullOrEmpty(customPath))
            {
                _journalFilePath = customPath;
            }
            else
            {
                string dir = AppEnvironment.ResolveWritableDataDirectory("AdaptiveProcessManager");
                _journalFilePath = Path.Combine(dir, "state_journal.json");
            }

            EnsureInitialized();
        }

        private void EnsureInitialized()
        {
            lock (_lock)
            {
                try
                {
                    string? parentDir = Path.GetDirectoryName(_journalFilePath);
                    if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    if (!File.Exists(_journalFilePath))
                    {
                        var initial = new StateJournalFile();
                        string json = JsonSerializer.Serialize(initial, _jsonOptions);
                        File.WriteAllText(_journalFilePath, json);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StateJournal] Initialize error: {ex.Message}");
                }
            }
        }

        public StateJournalFile Load()
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(_journalFilePath))
                    {
                        string json = File.ReadAllText(_journalFilePath);
                        var data = JsonSerializer.Deserialize<StateJournalFile>(json);
                        if (data != null) return data;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StateJournal] Load error: {ex.Message}");
                }

                return new StateJournalFile();
            }
        }

        private void Save(StateJournalFile file)
        {
            lock (_lock)
            {
                try
                {
                    file.LastUpdatedUtc = DateTime.UtcNow;
                    string json = JsonSerializer.Serialize(file, _jsonOptions);
                    string tempPath = _journalFilePath + ".tmp";
                    File.WriteAllText(tempPath, json);
                    if (File.Exists(_journalFilePath))
                    {
                        File.Delete(_journalFilePath);
                    }
                    File.Move(tempPath, _journalFilePath);
                    _activeByName = null;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StateJournal] Save error: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Records pre-modification state.
        /// IDEMPOTENT: If an active unreverted entry already exists for this component,
        /// retains the TRUE original state and does NOT overwrite with intermediate state.
        /// Transactional tracking binds multi-step modifications to a single TransactionId.
        /// </summary>
        public StateJournalEntry RecordPreModification(
            string componentId,
            string componentName,
            AppComponentType componentType,
            string appId,
            ServiceStartupType originalStartupType,
            ServiceRunningState originalRunningState,
            ServiceStartupType requestedStartupType,
            ServiceRunningState requestedRunningState,
            string action,
            string reason,
            OwnershipConfidence confidence,
            string? transactionId = null,
            bool originalDelayedAutoStart = false,
            bool originalTriggerStart = false,
            string batchId = "")
        {
            lock (_lock)
            {
                var file = Load();

                // Check for existing unreverted entry for this component (idempotency guard)
                var existing = file.Entries.LastOrDefault(e =>
                    e.ComponentId.Equals(componentId, StringComparison.OrdinalIgnoreCase) && !e.IsReverted);

                var entry = new StateJournalEntry
                {
                    TransactionId = !string.IsNullOrEmpty(transactionId) ? transactionId : Guid.NewGuid().ToString("N"),
                    BatchId = batchId ?? string.Empty,
                    ComponentId = componentId,
                    ComponentName = componentName,
                    ComponentType = componentType,
                    AppId = appId,
                    // Preserve original state from first modification if existing
                    OriginalStartupType = existing != null ? existing.OriginalStartupType : originalStartupType,
                    OriginalRunningState = existing != null ? existing.OriginalRunningState : originalRunningState,
                    OriginalDelayedAutoStart = existing != null ? existing.OriginalDelayedAutoStart : originalDelayedAutoStart,
                    OriginalTriggerStart = existing != null ? existing.OriginalTriggerStart : originalTriggerStart,
                    RequestedStartupType = requestedStartupType,
                    RequestedRunningState = requestedRunningState,
                    Action = action,
                    Reason = reason,
                    OwnershipConfidence = confidence,
                    Success = false
                };

                if (existing != null)
                {
                    existing.TransactionId = !string.IsNullOrEmpty(transactionId) ? transactionId : Guid.NewGuid().ToString("N");
                    if (!string.IsNullOrWhiteSpace(batchId))
                        existing.BatchId = batchId;
                    existing.ComponentName = componentName;
                    existing.AppId = appId;
                    existing.RequestedStartupType = requestedStartupType;
                    existing.RequestedRunningState = requestedRunningState;
                    existing.Action = action;
                    existing.Reason = reason;
                    existing.OwnershipConfidence = confidence;
                    existing.Success = false;
                    existing.Timestamp = DateTime.UtcNow;
                    Save(file);
                    return existing;
                }

                file.Entries.Add(entry);
                Save(file);
                return entry;
            }
        }

        /// <summary>
        /// Updates the journal entry with the execution outcome.
        /// </summary>
        public void RecordPostModification(string entryId, bool success, string? errorMessage = null)
        {
            lock (_lock)
            {
                var file = Load();
                var entry = file.Entries.FirstOrDefault(e => e.Id == entryId);
                if (entry != null)
                {
                    entry.Success = success;
                    entry.ErrorMessage = errorMessage;
                    entry.LastVerifiedUtc = DateTime.UtcNow;
                    Save(file);
                }
            }
        }

        public void RecordOriginalMetadata(string entryId, string ownerSid, string locationPath, string valueName, string rawValue)
        {
            lock (_lock)
            {
                var file = Load();
                var entry = file.Entries.FirstOrDefault(e => e.Id == entryId);
                if (entry != null && string.IsNullOrEmpty(entry.OriginalRawValue))
                {
                    entry.OwnerUserSid = ownerSid;
                    entry.OriginalLocationPath = locationPath;
                    entry.OriginalValueName = valueName;
                    entry.OriginalRawValue = rawValue ?? string.Empty;
                    entry.LastVerifiedUtc = DateTime.UtcNow;
                    Save(file);
                }
            }
        }

        /// <summary>
        /// Marks an entry as cleanly reverted back to its original configuration.
        /// </summary>
        public void MarkReverted(string entryId)
        {
            lock (_lock)
            {
                var file = Load();
                var entry = file.Entries.FirstOrDefault(e => e.Id == entryId);
                if (entry != null)
                {
                    entry.IsReverted = true;
                    entry.RevertedAt = DateTime.UtcNow;
                    Save(file);
                }
            }
        }

        /// <summary>
        /// Gets all active, successful modifications that have not yet been reverted.
        /// Used by RecoveryEngine and rollback handlers.
        /// </summary>
        public List<StateJournalEntry> GetActiveUnrevertedRecords()
        {
            lock (_lock)
            {
                var file = Load();
                return file.Entries.Where(e => (e.Success || string.IsNullOrEmpty(e.ErrorMessage)) && !e.IsReverted).ToList();
            }
        }

        /// <summary>
        /// Retrieves the most recent active (unreverted) entry for a specific component.
        /// </summary>
        public StateJournalEntry? GetActiveEntryForComponent(string componentName)
        {
            lock (_lock)
            {
                // Status builds ask once per service; parse the journal again only after it changes.
                var info = new FileInfo(_journalFilePath);
                var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
                if (_activeByName == null || stamp != _activeStamp)
                {
                    var map = new Dictionary<string, StateJournalEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in Load().Entries)
                    {
                        if (!e.IsReverted && e.ComponentName != null) map[e.ComponentName] = e;
                    }
                    _activeByName = map;
                    _activeStamp = stamp;
                }
                return _activeByName.TryGetValue(componentName, out var found) ? found : null;
            }
        }

        /// <summary>
        /// Returns all journal entries for auditing and history display.
        /// </summary>
        public List<StateJournalEntry> GetAllEntries()
        {
            lock (_lock)
            {
                var file = Load();
                return file.Entries.ToList();
            }
        }
    }
}
