#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Thread-safe persistent JSONL + bounded ring-buffer logger for AI Process Killer scans,
    /// dynamic protection decisions, preflight blocks, cleanup executions, and state verification.
    /// </summary>
    public sealed class AIProcessOptimizationLogger
    {
        private readonly object _lock = new();
        private readonly string _logFilePath;
        private readonly List<AIProcessOptimizationLogEntry> _entries = new();
        private const int MaxInMemoryEntries = 500;

        public AIProcessOptimizationLogger(string? logFilePath = null)
        {
            _logFilePath = string.IsNullOrWhiteSpace(logFilePath)
                ? Path.Combine(HostIsolation.LocalAppData, "ErrorOptimizer", "logs", "ai_process_killer_v4.jsonl")
                : logFilePath;
            LoadTailFromDisk();
        }

        public void Log(string eventType, string target, string outcome, string message, string detail = "")
        {
            var entry = new AIProcessOptimizationLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = eventType ?? string.Empty,
                Target = target ?? string.Empty,
                Outcome = outcome ?? string.Empty,
                Message = message ?? string.Empty,
                Detail = detail ?? string.Empty
            };

            lock (_lock)
            {
                _entries.Add(entry);
                if (_entries.Count > MaxInMemoryEntries)
                    _entries.RemoveAt(0);

                try
                {
                    string? dir = Path.GetDirectoryName(_logFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(_logFilePath, JsonSerializer.Serialize(entry) + Environment.NewLine);
                }
                catch { }
            }
        }

        public List<AIProcessOptimizationLogEntry> GetRecentLogs(int limit = 100)
        {
            lock (_lock)
            {
                int take = Math.Clamp(limit, 1, MaxInMemoryEntries);
                return _entries
                    .Skip(Math.Max(0, _entries.Count - take))
                    .Reverse()
                    .ToList();
            }
        }

        public void ClearInMemory()
        {
            lock (_lock) { _entries.Clear(); }
        }

        private void LoadTailFromDisk()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_logFilePath)) return;
                    var lines = File.ReadLines(_logFilePath).TakeLast(MaxInMemoryEntries);
                    foreach (var line in lines)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var item = JsonSerializer.Deserialize<AIProcessOptimizationLogEntry>(line);
                        if (item != null) _entries.Add(item);
                    }
                }
                catch { }
            }
        }
    }
}
