#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Structured audit logger for all lifecycle decisions, classifications, and enforcement actions.
    /// Maintains an in-memory ring buffer and persists audit entries to disk.
    /// </summary>
    public class LifecycleAuditLogger
    {
        private static readonly Lazy<LifecycleAuditLogger> _instance = new(() => new LifecycleAuditLogger());
        public static LifecycleAuditLogger Instance => _instance.Value;

        private readonly ConcurrentQueue<LifecycleAuditEvent> _ringBuffer = new();
        private const int MaxBufferSize = 500;
        private readonly string _logFilePath;
        private readonly object _diskLock = new();

        public LifecycleAuditLogger(string? customLogPath = null)
        {
            if (string.IsNullOrEmpty(customLogPath))
            {
                string dir = AppEnvironment.ResolveWritableDataDirectory("AdaptiveProcessManager");
                _logFilePath = Path.Combine(dir, "lifecycle_audit_log.jsonl");
            }
            else
            {
                _logFilePath = customLogPath;
            }
        }

        /// <summary>
        /// Logs a lifecycle audit event.
        /// </summary>
        public void LogEvent(LifecycleAuditEvent evt)
        {
            _ringBuffer.Enqueue(evt);

            while (_ringBuffer.Count > MaxBufferSize)
            {
                _ringBuffer.TryDequeue(out _);
            }

            try
            {
                lock (_diskLock)
                {
                    string json = JsonSerializer.Serialize(evt);
                    string? dir = Path.GetDirectoryName(_logFilePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.AppendAllText(_logFilePath, json + Environment.NewLine);
                }
            }
            catch { }
        }

        /// <summary>
        /// Retrieves the most recent audit events.
        /// </summary>
        public List<LifecycleAuditEvent> GetRecentEvents(int limit = 50)
        {
            return _ringBuffer.Reverse().Take(limit).ToList();
        }

        /// <summary>
        /// Retrieves events associated with a specific application.
        /// </summary>
        public List<LifecycleAuditEvent> GetEventsForApp(string appId, int limit = 50)
        {
            return _ringBuffer
                .Where(e => e.OwningAppId != null && e.OwningAppId.Equals(appId, StringComparison.OrdinalIgnoreCase))
                .Reverse()
                .Take(limit)
                .ToList();
        }

        /// <summary>
        /// Retrieves events associated with a specific session ID.
        /// </summary>
        public List<LifecycleAuditEvent> GetEventsForSession(string sessionId, int limit = 50)
        {
            return _ringBuffer
                .Where(e => e.AssociatedSessionId != null && e.AssociatedSessionId.Equals(sessionId, StringComparison.OrdinalIgnoreCase))
                .Reverse()
                .Take(limit)
                .ToList();
        }
    }
}
