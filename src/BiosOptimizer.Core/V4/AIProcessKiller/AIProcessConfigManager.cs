#nullable enable
using System;
using System.IO;
using System.Text.Json;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Config;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Thread-safe configuration manager for AI Process Killer:
    /// Enable/Disable, configurable scan interval (default 1 minute), and Windows startup monitoring.
    /// Synchronizes cleanly with UnifiedSettingsStore without overwriting saved sub-preferences when Master AI is off.
    /// </summary>
    public sealed class AIProcessConfigManager
    {
        public const int DefaultIntervalMinutes = 1;
        public const int MinIntervalMinutes = 1;
        public const int MaxIntervalMinutes = 1;
        public const int FixedIntervalSeconds = 60;

        private readonly object _lock = new();
        private readonly string _configPath;
        private readonly bool _syncUnifiedSettings;
        private AIProcessConfig _config;

        public event Action<AIProcessConfig>? ConfigChanged;

        public AIProcessConfigManager(string? configPath = null, bool syncUnifiedSettings = true)
        {
            _configPath = string.IsNullOrWhiteSpace(configPath)
                ? Path.Combine(HostIsolation.LocalAppData, "ErrorOptimizer", "ai_process_killer_v4_config.json")
                : configPath;
            _syncUnifiedSettings = syncUnifiedSettings;
            _config = LoadInternal();
        }

        public AIProcessConfig GetSnapshot()
        {
            lock (_lock)
            {
                return new AIProcessConfig
                {
                    Enabled = _config.Enabled,
                    StartMonitoringOnLogin = _config.StartMonitoringOnLogin,
                    ScanIntervalMinutes = ClampInterval(_config.ScanIntervalMinutes),
                    ExecuteCleanupOnScheduledScan = _config.ExecuteCleanupOnScheduledScan,
                    LastModifiedUtc = _config.LastModifiedUtc
                };
            }
        }

        public bool IsEffectiveMonitoringEnabled()
        {
            lock (_lock)
            {
                if (_syncUnifiedSettings)
                {
                    var unified = UnifiedSettingsStore.LoadSafe();
                    return unified.AiOptimizationEnabled && unified.AiFeatures.ProcessKiller && _config.Enabled;
                }
                return _config.Enabled;
            }
        }

        public AIProcessConfig SetEnabled(bool enabled)
        {
            AIProcessConfig snap;
            lock (_lock)
            {
                _config.Enabled = enabled;
                _config.LastModifiedUtc = DateTime.UtcNow;
                SaveInternal();
                snap = GetSnapshot();
            }

            if (_syncUnifiedSettings)
            {
                try
                {
                    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        aiFeatures = new { processKiller = enabled },
                        policies = new { processKiller = enabled }
                    }));
                    UnifiedSettingsStore.MergeAndSave(doc.RootElement);
                }
                catch { }
            }

            ConfigChanged?.Invoke(snap);
            return snap;
        }

        public AIProcessConfig SetScanIntervalMinutes(int minutes)
        {
            AIProcessConfig snap;
            lock (_lock)
            {
                _config.ScanIntervalMinutes = DefaultIntervalMinutes;
                _config.LastModifiedUtc = DateTime.UtcNow;
                SaveInternal();
                snap = GetSnapshot();
            }

            ConfigChanged?.Invoke(snap);
            return snap;
        }

        public AIProcessConfig SetStartMonitoringOnLogin(bool enabled)
        {
            AIProcessConfig snap;
            lock (_lock)
            {
                _config.StartMonitoringOnLogin = enabled;
                _config.LastModifiedUtc = DateTime.UtcNow;
                SaveInternal();
                snap = GetSnapshot();
            }

            if (_syncUnifiedSettings)
            {
                try
                {
                    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        policies = new { processKillerAutoStart = enabled }
                    }));
                    UnifiedSettingsStore.MergeAndSave(doc.RootElement);
                }
                catch { }
            }

            ConfigChanged?.Invoke(snap);
            return snap;
        }

        public AIProcessConfig SyncFromUnifiedSettings(UnifiedAppSettings settings)
        {
            if (settings == null) return GetSnapshot();
            AIProcessConfig snap;
            bool changed;
            lock (_lock)
            {
                changed = _config.Enabled != settings.AiFeatures.ProcessKiller ||
                          _config.StartMonitoringOnLogin != settings.Policies.ProcessKillerAutoStart;
                if (changed)
                {
                    _config.Enabled = settings.AiFeatures.ProcessKiller;
                    _config.StartMonitoringOnLogin = settings.Policies.ProcessKillerAutoStart;
                    _config.LastModifiedUtc = DateTime.UtcNow;
                    SaveInternal();
                }
                snap = GetSnapshot();
            }
            if (changed)
            {
                ConfigChanged?.Invoke(snap);
            }
            return snap;
        }

        public static int ClampInterval(int minutes) => DefaultIntervalMinutes;

        private AIProcessConfig LoadInternal()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    var loaded = JsonSerializer.Deserialize<AIProcessConfig>(File.ReadAllText(_configPath));
                    if (loaded != null)
                    {
                        loaded.ScanIntervalMinutes = ClampInterval(loaded.ScanIntervalMinutes);
                        return loaded;
                    }
                }
            }
            catch { }

            if (_syncUnifiedSettings)
            {
                try
                {
                    var u = UnifiedSettingsStore.LoadSafe();
                    return new AIProcessConfig
                    {
                        Enabled = u.AiFeatures.ProcessKiller,
                        StartMonitoringOnLogin = u.Policies.ProcessKillerAutoStart,
                        ScanIntervalMinutes = DefaultIntervalMinutes
                    };
                }
                catch { }
            }

            return new AIProcessConfig { ScanIntervalMinutes = DefaultIntervalMinutes };
        }

        private void SaveInternal()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_configPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
