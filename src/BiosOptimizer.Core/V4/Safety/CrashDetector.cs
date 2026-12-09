#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Text.Json;

namespace BiosOptimizer.Core.V4.Safety
{
    public sealed class LastSessionLog
    {
        public string SessionId { get; set; } = string.Empty;
        public DateTimeOffset LastActionTimestampUtc { get; set; }
        public List<LastSessionAction> Actions { get; set; } = new();
    }

    public sealed class LastSessionAction
    {
        public string ActionSignature { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTimeOffset TimestampUtc { get; set; }
    }

    public class CrashDetector
    {
        private readonly BugcheckBlacklist _blacklist;
        private readonly string _lastSessionPath;

        public CrashDetector(BugcheckBlacklist? blacklist = null, string? lastSessionPath = null)
        {
            _blacklist = blacklist ?? BugcheckBlacklist.Instance;

            if (!string.IsNullOrEmpty(lastSessionPath))
            {
                _lastSessionPath = lastSessionPath;
            }
            else
            {
                string localAppData = BiosOptimizer.Core.Common.HostIsolation.LocalAppData;
                _lastSessionPath = Path.Combine(localAppData, "ErrorOptimizer", "last_session.json");
            }
        }

        public LastSessionLog? LoadLastSession()
        {
            try
            {
                if (File.Exists(_lastSessionPath))
                {
                    string json = File.ReadAllText(_lastSessionPath);
                    return JsonSerializer.Deserialize<LastSessionLog>(json);
                }
            }
            catch { }
            return null;
        }

        public void SaveLastSession(LastSessionLog session)
        {
            try
            {
                string dir = Path.GetDirectoryName(_lastSessionPath)!;
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string json = JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_lastSessionPath, json);
            }
            catch { }
        }

        /// <summary>
        /// Scans Windows System Event Log for EventID 1001 (BugCheck) within 120s of the last session's actions.
        /// </summary>
        public int CheckForRecentBugchecks(IEnumerable<(string Code, DateTimeOffset Timestamp)>? mockEvents = null)
        {
            var session = LoadLastSession();
            if (session == null || session.Actions.Count == 0) return 0;

            int blacklistedCount = 0;
            var bugcheckEvents = new List<(string Code, DateTimeOffset Timestamp)>();

            if (mockEvents != null)
            {
                bugcheckEvents.AddRange(mockEvents);
            }
            else
            {
                try
                {
                    string query = "*[System[(EventID=1001) and Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting' or @Name='BugCheck']]]";
                    var eventQuery = new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true };
                    using var reader = new EventLogReader(eventQuery);

                    int count = 0;
                    for (var ev = reader.ReadEvent(); ev != null && count < 10; ev = reader.ReadEvent())
                    {
                        using (ev)
                        {
                            count++;
                            DateTime? timeCreated = ev.TimeCreated;
                            if (timeCreated.HasValue)
                            {
                                var eventTime = new DateTimeOffset(timeCreated.Value.ToUniversalTime());
                                bool isRelevant = session.Actions.Any(a => Math.Abs((eventTime - a.TimestampUtc).TotalSeconds) <= 120.0);
                                if (isRelevant)
                                {
                                    string msg = ev.FormatDescription() ?? string.Empty;
                                    string code = ExtractBugcheckCode(msg);
                                    bugcheckEvents.Add((code, eventTime));
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (var bc in bugcheckEvents)
            {
                foreach (var action in session.Actions)
                {
                    double diffSeconds = Math.Abs((bc.Timestamp - action.TimestampUtc).TotalSeconds);
                    if (diffSeconds <= 120.0)
                    {
                        _blacklist.Add(action.ActionSignature, action.Description, bc.Code, session.SessionId);
                        blacklistedCount++;
                    }
                }
            }

            return blacklistedCount;
        }

        public static string ExtractBugcheckCode(string message)
        {
            if (string.IsNullOrEmpty(message)) return "0x00000000";

            string[] knownCodes = {
                "0x000000F4", "0xC000021A", "0x000000EF", "0x000000CE",
                "0x000000D1", "0x0000007E", "0x00000116", "0x0000003B"
            };

            foreach (var code in knownCodes)
            {
                if (message.Contains(code, StringComparison.OrdinalIgnoreCase))
                {
                    return code;
                }
            }

            // General 0x pattern
            int idx = message.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && idx + 10 <= message.Length)
            {
                return message.Substring(idx, 10);
            }

            return "0x000000F4";
        }

        /// <summary>
        /// Executes deferred recovery after an unexpected reboot or crash.
        /// Replays transactions idempotently, handles partial rollback failures,
        /// logs recovery diagnostics, and archives the last session log to prevent rollback loops.
        /// </summary>
        public bool ExecuteDeferredRecovery(BiosOptimizer.Core.V4.Rollback.V4RollbackEngine rollbackEngine, out string recoverySummary)
        {
            recoverySummary = string.Empty;
            var session = LoadLastSession();
            if (session == null || string.IsNullOrEmpty(session.SessionId))
            {
                recoverySummary = "No previous session recorded; deferred recovery skipped.";
                return false;
            }

            // Reject stale sessions older than 48 hours to avoid replaying unrelated historical mutations
            if (session.LastActionTimestampUtc != default &&
                (DateTimeOffset.UtcNow - session.LastActionTimestampUtc).TotalHours > 48.0)
            {
                recoverySummary = $"Previous session {session.SessionId} is stale (> 48 hours); deferred recovery skipped.";
                ArchiveLastSession("stale");
                return false;
            }

            try
            {
                // Validate journal transactions for this session
                var txs = rollbackEngine.GetTransactions(session.SessionId);
                if (txs.Count == 0)
                {
                    // Fall back to recovering any pending uncommitted transactions across all batches
                    bool incompleteOk = rollbackEngine.RecoverIncompleteTransactions(out int recCount, out int failCount);
                    recoverySummary = $"Deferred recovery processed pending transactions: {recCount} recovered, {failCount} failed.";
                    ArchiveLastSession("recovered");
                    return incompleteOk;
                }

                bool success = rollbackEngine.RollbackBatch(session.SessionId, out int restored, out int failed, out string batchSummary);
                recoverySummary = $"Deferred recovery executed for session {session.SessionId}: {batchSummary}";
                ArchiveLastSession(success ? "recovered" : "partial_failure");
                return success;
            }
            catch (Exception ex)
            {
                recoverySummary = $"Deferred recovery exception for session {session.SessionId}: {ex.Message}";
                ArchiveLastSession("error");
                return false;
            }
        }

        private void ArchiveLastSession(string outcomeTag)
        {
            try
            {
                if (File.Exists(_lastSessionPath))
                {
                    string dir = Path.GetDirectoryName(_lastSessionPath)!;
                    string archiveName = $"session_archive_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{outcomeTag}.json";
                    File.Move(_lastSessionPath, Path.Combine(dir, archiveName), overwrite: true);
                }
            }
            catch { }
        }
    }
}
