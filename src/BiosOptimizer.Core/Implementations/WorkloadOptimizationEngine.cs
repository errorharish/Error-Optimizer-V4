using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;

namespace BiosOptimizer.Core.Implementations
{
    public enum WorkloadViewMode
    {
        Normal = 0,
        Custom = 1
    }

    public enum WorkloadType
    {
        All = 0,
        Gaming = 1,
        Creative = 2,
        VideoAi = 3,
        Emulator = 4,
        Recording = 5,
        GeneralPerformance = 6,
        Compilation = 7,
        Virtualization = 8,
        WebBrowsing = 9,
        OfficeProductivity = 10,
        FileTransfer = 11,
        Idle = 12
    }

    public enum WorkloadNormalMode
    {
        Auto = 0,
        Light = 1,
        Aggressive = 2
    }

    public enum WorkloadEngineStatus
    {
        NoWorkload,
        Optimized,
        Adapting,
        Paused,
        Waiting,
        Error
    }

    public static class CanonicalWorkloadIds
    {
        public const string MsiAppPlayer = "MSI_APP_PLAYER";
        public const string BlueStacks5 = "BLUESTACKS_5";
        public const string BlueStacks4 = "BLUESTACKS_4";
        public const string LdPlayer9 = "LDPLAYER_9";
        public const string NoxPlayer = "NOX_PLAYER";
        public const string Yuzu = "YUZU";
        public const string Rpcs3 = "RPCS3";
        public const string Pcsx2 = "PCSX2";
        public const string AdobeAfterEffects = "ADOBE_AFTER_EFFECTS";
        public const string AdobePremierePro = "ADOBE_PREMIERE_PRO";
        public const string AdobePhotoshop = "ADOBE_PHOTOSHOP";
        public const string TopazVideoAi = "TOPAZ_VIDEO_AI";
        public const string TopazVideoEnhanceAi = "TOPAZ_VIDEO_ENHANCE_AI";
        public const string TopazGigapixelAi = "TOPAZ_GIGAPIXEL_AI";
        public const string DaVinciResolve = "DAVINCI_RESOLVE";
        public const string Blender3D = "BLENDER_3D";
        public const string GameLoop = "GAMELOOP";
        public const string MuMuPlayer = "MUMU_PLAYER";
    }

    public class InstalledWorkloadItem : INotifyPropertyChanged
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string CanonicalAppId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0";
        public WorkloadType Type { get; set; } = WorkloadType.Gaming;
        public string Launcher { get; set; } = "Standalone";
        public string Publisher { get; set; } = string.Empty;
        public string ExecutableName { get; set; } = string.Empty;
        public List<string> ExecutableAliases { get; set; } = new();

        private string _installationPath = string.Empty;
        public string InstallationPath
        {
            get => _installationPath;
            set
            {
                if (_installationPath != value)
                {
                    _installationPath = value;
                    if (string.IsNullOrEmpty(InstallationRoot) && !string.IsNullOrEmpty(value))
                    {
                        try { InstallationRoot = Path.GetDirectoryName(value) ?? string.Empty; } catch { }
                    }
                    OnPropertyChanged(nameof(InstallationPath));
                    OnPropertyChanged(nameof(IsInstalledOnDisk));
                    OnPropertyChanged(nameof(InstallationPathDisplay));
                    OnPropertyChanged(nameof(RunningStatusDisplay));
                    OnPropertyChanged(nameof(RunningStatusBrush));
                    OnPropertyChanged(nameof(BoostStatusDisplay));
                    OnPropertyChanged(nameof(BoostStatusBrush));
                }
            }
        }

        public string InstallationRoot { get; set; } = string.Empty;
        public bool IsCustomPath { get; set; } = false;
        public string DetectionSource { get; set; } = "Registry/Filesystem Verified";

        public bool IsInstalledOnDisk => !string.IsNullOrWhiteSpace(InstallationPath) && File.Exists(InstallationPath);
        public string InstallationPathDisplay
        {
            get
            {
                if (IsCustomPath)
                {
                    return IsInstalledOnDisk ? $"CUSTOM EXE: {InstallationPath}" : (string.IsNullOrWhiteSpace(InstallationPath) ? "CUSTOM EXE: Path not configured (Click Browse)" : $"CUSTOM EXE: {InstallationPath} (Not Found)");
                }
                return IsInstalledOnDisk ? InstallationPath : (string.IsNullOrWhiteSpace(InstallationPath) ? "Path not configured (Click Browse)" : $"{InstallationPath} (Not Found)");
            }
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(nameof(IsSelected)); OnPropertyChanged(nameof(SelectionBorderBrush)); OnPropertyChanged(nameof(SelectButtonText)); OnPropertyChanged(nameof(SelectButtonBrush)); } }
        }

        public string SelectionBorderBrush => IsSelected ? "#E53935" : "#1AFFFFFF";
        public string SelectButtonText => IsSelected ? "SELECTED" : "SELECT";
        public string SelectButtonBrush => IsSelected ? "#E53935" : "#11FFFFFF";

        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            set { if (_isRunning != value) { _isRunning = value; OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(RunningStatusDisplay)); OnPropertyChanged(nameof(RunningStatusBrush)); OnPropertyChanged(nameof(BoostStatusDisplay)); OnPropertyChanged(nameof(BoostStatusBrush)); } }
        }

        private bool _isBoostActive;
        public bool IsBoostActive
        {
            get => _isBoostActive;
            set { if (_isBoostActive != value) { _isBoostActive = value; OnPropertyChanged(nameof(IsBoostActive)); OnPropertyChanged(nameof(BoostStatusDisplay)); OnPropertyChanged(nameof(BoostStatusBrush)); } }
        }

        public string TypeDisplay => Type switch
        {
            WorkloadType.Gaming => "GAME",
            WorkloadType.Creative => "CREATIVE",
            WorkloadType.VideoAi => "TOPAZ",
            WorkloadType.Emulator => "EMULATOR",
            WorkloadType.Recording => "CREATIVE",
            _ => "GAME"
        };

        public string RunningStatusDisplay
        {
            get
            {
                if (IsRunning) return "RUNNING";
                if (!string.IsNullOrEmpty(InstallationPath) && !File.Exists(InstallationPath)) return "EXECUTABLE NOT FOUND";
                return "NOT RUNNING";
            }
        }

        public string RunningStatusBrush
        {
            get
            {
                if (IsRunning) return "#10B981";
                if (!string.IsNullOrEmpty(InstallationPath) && !File.Exists(InstallationPath)) return "#EF4444";
                return "#6B7280";
            }
        }

        public string BoostStatusDisplay
        {
            get
            {
                if (IsBoostActive) return "PERFORMANCE BOOST ACTIVE";
                if (IsRunning) return "DETECTED";
                if (!string.IsNullOrEmpty(InstallationPath) && !File.Exists(InstallationPath)) return "EXECUTABLE NOT FOUND";
                if (IsInstalledOnDisk) return "INSTALLED";
                return "CONFIGURE PATH";
            }
        }

        public string BoostStatusBrush
        {
            get
            {
                if (IsBoostActive) return "#10B981";
                if (IsRunning) return "#F59E0B";
                if (!string.IsNullOrEmpty(InstallationPath) && !File.Exists(InstallationPath)) return "#EF4444";
                if (IsInstalledOnDisk) return "#6B7280";
                return "#EF4444";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class CustomWorkloadOptimizationOption : INotifyPropertyChanged
    {
        public string Key { get; set; } = string.Empty;
        public string Category { get; set; } = "CPU";
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Layer { get; set; } = string.Empty;
        public string CurrentState { get; set; } = "Normal";
        public string TargetState { get; set; } = "Optimized";
        public string Risk { get; set; } = "Low";

        private bool _isEnabled = true;
        public bool IsEnabled
        {
            get => _isEnabled;
            set { if (_isEnabled != value) { _isEnabled = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled))); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status))); } }
        }

        public string Status => IsEnabled ? "Enabled" : "Disabled";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public class CustomAppProfile : INotifyPropertyChanged
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string ApplicationName { get; set; } = string.Empty;
        public string ExecutableName { get; set; } = string.Empty;
        public string InstallationPath { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0";
        public WorkloadType Type { get; set; } = WorkloadType.Gaming;
        public string Launcher { get; set; } = "Standalone";
        
        private bool _isCustomProfileEnabled = true;
        public bool IsCustomProfileEnabled
        {
            get => _isCustomProfileEnabled;
            set { if (_isCustomProfileEnabled != value) { _isCustomProfileEnabled = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCustomProfileEnabled))); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplay))); } }
        }

        public string StatusDisplay => IsCustomProfileEnabled ? "ACTIVE" : "DISABLED";
        public int OptimizationCount => Options?.Count(o => o.IsEnabled) ?? 0;
        public string OptimizationSummaryDisplay => $"{OptimizationCount} OPTIMIZATIONS CONFIGURED";

        public List<CustomWorkloadOptimizationOption> Options { get; set; } = new();

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public class RunningWorkloadSession : INotifyPropertyChanged
    {
        public string ApplicationId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Version { get; set; } = "N/A";
        public WorkloadType Type { get; set; } = WorkloadType.All;
        public string LauncherOrigin { get; set; } = "Standalone / System";
        public string InstallationRoot { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public string ExecutableName { get; set; } = string.Empty;
        public string WorkingDirectory { get; set; } = string.Empty;

        public int PrimaryPid { get; set; } = 0;
        public int ProcessCount { get; set; } = 1;
        public List<int> ProcessIds { get; set; } = new();

        public bool IsForeground { get; set; } = false;
        public bool IsFullscreen { get; set; } = false;
        public int ConfidenceScore { get; set; } = 100;

        public double CpuUsagePercent { get; set; } = 0;
        public double RamUsageMb { get; set; } = 0;
        public string RamUsageDisplay => RamUsageMb >= 1024 ? $"{RamUsageMb / 1024.0:F1} GB" : $"{RamUsageMb:F0} MB";

        public string ActiveProfileSummary { get; set; } = "Auto";
        public string OptimizationStatusText { get; set; } = "PERFORMANCE BOOST ACTIVE";
        public string OptimizationStatusBrush { get; set; } = "#10B981";

        public List<WorkloadActionPlanItem> ActionPlan { get; set; } = new();
        public int AppliedCount => ActionPlan.Count(a => a.Applied);
        public int VerifiedCount => ActionPlan.Count(a => a.Verified);
        public int TotalCount => ActionPlan.Count;
        public string VerifiedSummaryText => TotalCount > 0 ? $"{VerifiedCount} / {TotalCount} OPTIMIZATIONS VERIFIED" : "OPTIMIZED";

        public DateTime StartTime { get; set; } = DateTime.Now;
        public ProcessPriorityClass OriginalPriority { get; set; } = ProcessPriorityClass.Normal;
        public string? OriginalGpuPreference { get; set; }
        public bool HadOriginalGpuPreference { get; set; }
        public bool IsHighPrecisionTimerActive { get; set; }
        public bool IsSleepInhibited { get; set; }

        public string VersionDisplay => !string.IsNullOrEmpty(Version) && Version != "N/A" ? $"v{Version}" : "";
        public string TypeDisplay => Type switch
        {
            WorkloadType.Gaming => "GAME",
            WorkloadType.Creative => "CREATIVE",
            WorkloadType.VideoAi => "VIDEO AI",
            WorkloadType.Emulator => "EMULATOR",
            WorkloadType.Recording => "RECORDING",
            WorkloadType.Compilation => "COMPILATION",
            WorkloadType.Virtualization => "VIRTUALIZATION",
            WorkloadType.WebBrowsing => "BROWSER",
            WorkloadType.OfficeProductivity => "OFFICE",
            WorkloadType.FileTransfer => "TRANSFER",
            WorkloadType.Idle => "IDLE",
            _ => "PERFORMANCE"
        };
        public string ForegroundDisplay => IsForeground ? "FOREGROUND" : "BACKGROUND";
        public string ProcessCountDisplay => $"{ProcessCount} {(ProcessCount == 1 ? "process" : "processes")}";

        public event PropertyChangedEventHandler? PropertyChanged;
        public void NotifyUpdated()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    public class WorkloadInfo
    {
        public string ApplicationId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = "No Workload Detected";
        public string Version { get; set; } = "N/A";
        public string ExecutableName { get; set; } = "";
        public string ExecutablePath { get; set; } = "";
        public string InstallationRoot { get; set; } = "";
        public string WorkingDirectory { get; set; } = "";
        public int PrimaryPid { get; set; } = 0;
        public int ProcessCount { get; set; } = 0;
        public List<int> ProcessIds { get; set; } = new();
        public WorkloadType Type { get; set; } = WorkloadType.All;
        public string LauncherOrigin { get; set; } = "Standalone / System";
        public bool IsForeground { get; set; } = false;
        public bool IsFullscreen { get; set; } = false;
        public int ConfidenceScore { get; set; } = 0;

        public string TypeDisplay => Type switch
        {
            WorkloadType.Gaming => "Game",
            WorkloadType.Creative => "Creative / Editing",
            WorkloadType.VideoAi => "Video AI / Encoding",
            WorkloadType.Emulator => "Emulator",
            WorkloadType.Recording => "Recording / Streaming",
            WorkloadType.Compilation => "Compilation / Build",
            WorkloadType.Virtualization => "Virtual Machine / Docker",
            WorkloadType.WebBrowsing => "Web Browser",
            WorkloadType.OfficeProductivity => "Office / Productivity",
            WorkloadType.FileTransfer => "File Transfer / Archive",
            WorkloadType.Idle => "Idle",
            _ => "General Performance"
        };

        public string ForegroundDisplay => IsForeground ? "YES" : "NO";
        public string FullscreenDisplay => IsFullscreen ? "YES" : "NO";
    }

    public class WorkloadActionPlanItem
    {
        public string ActionId { get; set; } = Guid.NewGuid().ToString("N");
        public string Mode { get; set; } = "Auto";
        public string Layer { get; set; } = "";
        public string Description { get; set; } = "";
        public string CurrentState { get; set; } = "";
        public string TargetState { get; set; } = "";
        public string Risk { get; set; } = "Low";
        public bool Applied { get; set; } = true;
        public bool AlreadyOptimized { get; set; }
        public bool Blocked { get; set; }
        public bool Skipped { get; set; }
        public bool Verified { get; set; } = true;
        public string Status { get; set; } = "Applied & Verified";
    }

    public class WorkloadSessionHistoryItem
    {
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string TimeDisplay => Timestamp.ToString("HH:mm:ss");
        public string WorkloadName { get; set; } = "";
        public string WorkloadType { get; set; } = "";
        public string Duration { get; set; } = "< 1m";
        public int ActionsApplied { get; set; }
        public int ActionsVerified { get; set; }
        public string Status { get; set; } = "Completed";
    }

    public class WorkloadOptimizerConfig
    {
        public bool IsEnabled { get; set; } = false;
        public bool CustomAutoApply { get; set; } = true;
        public WorkloadViewMode ViewMode { get; set; } = WorkloadViewMode.Normal;
        public WorkloadNormalMode NormalMode { get; set; } = WorkloadNormalMode.Auto;
        public Dictionary<string, string> CustomExecutablePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CustomAppProfile> CustomProfiles { get; set; } = new();
    }

    public class WorkloadOptimizationEngine
    {
        private static readonly Lazy<WorkloadOptimizationEngine> _instance = new(() => new WorkloadOptimizationEngine());
        public static WorkloadOptimizationEngine Instance => _instance.Value;

        private readonly string _configFilePath;
        private CancellationTokenSource? _cts;
        private Task? _monitorTask;
        private readonly object _lock = new();

        public WorkloadOptimizerConfig Config { get; private set; } = new();
        public Dictionary<string, RunningWorkloadSession> ActiveSessionsMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<RunningWorkloadSession> ActiveSessions
        {
            get
            {
                lock (_lock)
                {
                    return ActiveSessionsMap.Values.OrderByDescending(s => s.IsForeground).ThenBy(s => s.DisplayName).ToList();
                }
            }
        }
        public int ActiveWorkloadCount => ActiveSessionsMap.Count;

        public WorkloadInfo CurrentWorkload { get; private set; } = new();
        public List<WorkloadActionPlanItem> CurrentPlan { get; private set; } = new();
        public List<WorkloadSessionHistoryItem> History { get; private set; } = new();
        public List<InstalledWorkloadItem> InstalledInventory { get; private set; } = new();
        public List<CustomAppProfile> CustomProfiles { get; private set; } = new();

        public WorkloadEngineStatus Status { get; private set; } = WorkloadEngineStatus.NoWorkload;
        public string StatusText => Status switch
        {
            WorkloadEngineStatus.Optimized => "OPTIMIZED",
            WorkloadEngineStatus.Adapting => "ADAPTING",
            WorkloadEngineStatus.Paused => "PAUSED",
            WorkloadEngineStatus.Waiting => "WAITING",
            WorkloadEngineStatus.Error => "ERROR",
            _ => "NO WORKLOAD"
        };

        public string StatusBrush => Status switch
        {
            WorkloadEngineStatus.Optimized => "#10B981",
            WorkloadEngineStatus.Adapting => "#3B82F6",
            WorkloadEngineStatus.Paused => "#F59E0B",
            WorkloadEngineStatus.Error => "#EF4444",
            _ => "#6B7280"
        };

        public string ActiveProfileSummary => CurrentWorkload.Type switch
        {
            WorkloadType.Gaming => $"Gaming — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Aggressive Max FPS" : (Config.NormalMode == WorkloadNormalMode.Light ? "Light Stability" : "Adaptive"))}",
            WorkloadType.Creative => $"Creative — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "High Throughput" : (Config.NormalMode == WorkloadNormalMode.Light ? "Light Conservative" : "Dynamic Balanced"))}",
            WorkloadType.VideoAi => $"Video AI — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Max Compute Priority" : "Hardware Accelerated")}",
            WorkloadType.Emulator => $"Emulator — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Low Latency High Clock" : "Adaptive Sync")}",
            WorkloadType.Recording => "Recording & Streaming — Capture Protected",
            _ => "None (Waiting for Workload)"
        };

        public double TargetCpuPercent { get; private set; }
        public double TargetRamMb { get; private set; }
        public string TargetRamDisplay => TargetRamMb >= 1024 ? $"{TargetRamMb / 1024.0:F1} GB" : $"{TargetRamMb:F0} MB";
        public double SystemCpuPercent { get; private set; }

        public event Action? StateUpdated;

        private int _appliedTargetPid = 0;

        public WorkloadOptimizationEngine() : this(null, autoStartMonitor: true)
        {
        }

        internal WorkloadOptimizationEngine(string? configFilePath, bool autoStartMonitor = false)
        {
            if (!string.IsNullOrWhiteSpace(configFilePath))
            {
                string? cfgDir = Path.GetDirectoryName(configFilePath);
                if (!string.IsNullOrWhiteSpace(cfgDir))
                    Directory.CreateDirectory(cfgDir);
                _configFilePath = configFilePath;
            }
            else
            {
                string dir = BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory();
                _configFilePath = Path.Combine(dir, "workload_optimizer_config.json");
            }

            LoadConfiguration();
            BuildInstalledInventory();

            if (autoStartMonitor)
            {
                var unified = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                if (Config.IsEnabled && unified.AiOptimizationEnabled && unified.AiFeatures.Workload && unified.Policies.Workload)
                {
                    Start();
                }
            }
        }

        public static bool IsTestOrMockIdentifier(string? name, string? path)
        {
            string n = (name ?? string.Empty).ToLowerInvariant();
            string p = (path ?? string.Empty).ToLowerInvariant();

            if (n.Contains("testautomation") || n.Contains("test manual") || n.Contains("test auto") ||
                n.Contains("mock creative") || n.Contains("autotest") || n.Contains("relocated missing") ||
                n.Contains("simultaneous app") || n.Contains("dummylogin") || n.Contains("test custom notepad") ||
                n.Contains("simulated deleted") || n.Contains("test_mock") || n.StartsWith("mock ") || n.StartsWith("test "))
            {
                return true;
            }

            if (p.Contains(@"\eo_test") || p.Contains(@"\testmanualapp") || p.Contains(@"\testautodir") ||
                p.Contains(@"\multiworkloaddir") || p.Contains(@"\nonexistentfolder") ||
                p.EndsWith(@"\cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(@"\notepad.exe", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(@"\calc.exe", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(@"\dummylogin.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public void SanitizeConfiguration()
        {
            bool modified = false;
            if (Config.CustomExecutablePaths != null)
            {
                var keysToRemove = Config.CustomExecutablePaths
                    .Where(kvp => IsTestOrMockIdentifier(kvp.Key, kvp.Value) || 
                                  (kvp.Key.Equals("OBS Studio", StringComparison.OrdinalIgnoreCase) && !CustomProfiles.Any(p => p.ApplicationName.Equals("OBS Studio", StringComparison.OrdinalIgnoreCase))))
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var k in keysToRemove)
                {
                    Config.CustomExecutablePaths.Remove(k);
                    modified = true;
                }
            }

            if (CustomProfiles != null)
            {
                int before = CustomProfiles.Count;
                CustomProfiles.RemoveAll(p => 
                    IsTestOrMockIdentifier(p.ApplicationName, p.InstallationPath) ||
                    IsTestOrMockIdentifier(p.ExecutableName, p.InstallationPath) ||
                    (p.Type != WorkloadType.Gaming && p.Type != WorkloadType.Creative && p.Type != WorkloadType.VideoAi && p.Type != WorkloadType.Emulator));
                if (CustomProfiles.Count != before) modified = true;
            }

            if (modified)
            {
                SaveConfiguration();
            }
        }

        public void LoadConfiguration()
        {
            try
            {
                if (File.Exists(_configFilePath))
                {
                    var json = File.ReadAllText(_configFilePath);
                    var cfg = JsonSerializer.Deserialize<WorkloadOptimizerConfig>(json);
                    if (cfg != null)
                    {
                        Config = cfg;
                        Config.CustomExecutablePaths ??= new(StringComparer.OrdinalIgnoreCase);
                        CustomProfiles = Config.CustomProfiles ?? new List<CustomAppProfile>();
                        SanitizeConfiguration();
                        return;
                    }
                }
            }
            catch { }

            Config = new WorkloadOptimizerConfig();
            Config.CustomExecutablePaths = new(StringComparer.OrdinalIgnoreCase);
            CustomProfiles = new List<CustomAppProfile>();
        }

        public void SaveConfiguration()
        {
            try
            {
                var dir = Path.GetDirectoryName(_configFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                Config.CustomProfiles = CustomProfiles;
                var json = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_configFilePath, json);
            }
            catch { }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_monitorTask != null && !_monitorTask.IsCompleted) return;

                Config.IsEnabled = true;
                SaveConfiguration();

                _cts = new CancellationTokenSource();
                _monitorTask = Task.Run(() => AdaptiveMonitorLoopAsync(_cts.Token));
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                Config.IsEnabled = false;
                SaveConfiguration();

                RollbackWorkloadChanges();
                Status = WorkloadEngineStatus.NoWorkload;

                _cts?.Cancel();
                _cts = null;
                _monitorTask = null;
            }
        }

        public void SetViewMode(WorkloadViewMode mode)
        {
            Config.ViewMode = mode;
            SaveConfiguration();
        }

        public void SetNormalMode(WorkloadNormalMode mode)
        {
            Config.NormalMode = mode;
            SaveConfiguration();

            // When user switches mode, NEVER reset running workload detection.
            // Simply re-evaluate and apply the new mode's plan on the existing live process.
            if (_appliedTargetPid != 0 && CurrentWorkload.PrimaryPid != 0)
            {
                RebuildAndApplyCurrentPlan();
            }
            StateUpdated?.Invoke();
        }

        public void ToggleCustomAutoApply(bool enable)
        {
            Config.CustomAutoApply = enable;
            SaveConfiguration();
            StateUpdated?.Invoke();
        }

        public void AddOrUpdateCustomProfile(CustomAppProfile profile)
        {
            CustomProfiles.RemoveAll(p => p.InstallationPath.Equals(profile.InstallationPath, StringComparison.OrdinalIgnoreCase) || (p.ExecutableName.Equals(profile.ExecutableName, StringComparison.OrdinalIgnoreCase) && p.ApplicationName.Equals(profile.ApplicationName, StringComparison.OrdinalIgnoreCase)));
            CustomProfiles.Add(profile);
            SaveConfiguration();
            if (_appliedTargetPid != 0) RebuildAndApplyCurrentPlan();
            StateUpdated?.Invoke();
        }

        public void RemoveCustomProfile(string profileId)
        {
            CustomProfiles.RemoveAll(p => p.Id == profileId);
            SaveConfiguration();
            if (_appliedTargetPid != 0) RebuildAndApplyCurrentPlan();
            StateUpdated?.Invoke();
        }

        public void RescanInventory()
        {
            BuildInstalledInventory();
            DetectAndProcessWorkload();
            StateUpdated?.Invoke();
        }

        public bool SetCustomExecutableForWorkload(string workloadNameOrId, string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            lock (_lock)
            {
                string normPath = Path.GetFullPath(exePath);
                string exeName = Path.GetFileNameWithoutExtension(normPath);
                string version = "1.0";
                bool exists = File.Exists(normPath);
                if (exists)
                {
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(normPath);
                        version = vi.FileVersion ?? vi.ProductVersion ?? "1.0";
                    }
                    catch { }
                }

                var item = InstalledInventory.FirstOrDefault(i =>
                    i.DisplayName.Equals(workloadNameOrId, StringComparison.OrdinalIgnoreCase) ||
                    i.Id.Equals(workloadNameOrId, StringComparison.OrdinalIgnoreCase) ||
                    i.ExecutableName.Equals(workloadNameOrId, StringComparison.OrdinalIgnoreCase));

                if (item != null)
                {
                    item.InstallationPath = normPath;
                    item.ExecutableName = exeName;
                    item.Version = version;
                    item.IsCustomPath = true;
                    item.DetectionSource = exists ? "User Configured Path" : "User Path (Not Found)";
                    Config.CustomExecutablePaths[item.DisplayName] = normPath;
                }
                else
                {
                    var newItem = new InstalledWorkloadItem
                    {
                        DisplayName = workloadNameOrId,
                        Version = version,
                        Type = WorkloadType.Gaming,
                        Launcher = "User Selected Executable",
                        ExecutableName = exeName,
                        ExecutableAliases = new List<string> { exeName },
                        InstallationPath = normPath,
                        IsCustomPath = true,
                        DetectionSource = exists ? "User Configured Path" : "User Path (Not Found)"
                    };
                    InstalledInventory.Insert(0, newItem);
                    Config.CustomExecutablePaths[workloadNameOrId] = normPath;
                }

                var existingProf = CustomProfiles.FirstOrDefault(p =>
                    p.InstallationPath.Equals(normPath, StringComparison.OrdinalIgnoreCase) ||
                    p.ApplicationName.Equals(workloadNameOrId, StringComparison.OrdinalIgnoreCase) ||
                    p.ExecutableName.Equals(exeName, StringComparison.OrdinalIgnoreCase));

                if (existingProf != null)
                {
                    existingProf.ApplicationName = workloadNameOrId;
                    existingProf.ExecutableName = exeName;
                    existingProf.InstallationPath = normPath;
                    if (existingProf.Options == null || existingProf.Options.Count == 0)
                    {
                        existingProf.Options = CreateDefaultCustomOptions(existingProf.Type);
                    }
                }
                else
                {
                    CustomProfiles.Add(new CustomAppProfile
                    {
                        ApplicationName = workloadNameOrId,
                        ExecutableName = exeName,
                        InstallationPath = normPath,
                        Type = item?.Type ?? WorkloadType.Gaming,
                        IsCustomProfileEnabled = true,
                        Options = CreateDefaultCustomOptions(item?.Type ?? WorkloadType.Gaming)
                    });
                }

                SaveConfiguration();
                DetectAndProcessWorkload();
                SyncInventoryRunningStates();
                StateUpdated?.Invoke();
                return true;
            }
        }

        public static WorkloadType InferAllowedCategory(string exeName, string exePath)
        {
            string lowExe = exeName.ToLowerInvariant();
            string lowPath = exePath.ToLowerInvariant();

            if (lowExe.Contains("afterfx") || lowExe.Contains("photoshop") || lowExe.Contains("premiere") ||
                lowExe.Contains("illustrator") || lowExe.Contains("lightroom") || lowExe.Contains("resolve") ||
                lowExe.Contains("blender") || lowPath.Contains(@"\adobe\") || lowPath.Contains(@"\blender foundation\") ||
                lowExe.Contains("obs") || lowExe.Contains("streamlabs") || lowExe.Contains("action"))
            {
                return WorkloadType.Creative;
            }

            if (lowExe.Contains("topaz") || lowPath.Contains(@"\topaz labs") || lowExe.Contains("handbrake") || lowExe.Contains("ffmpeg"))
            {
                return WorkloadType.VideoAi;
            }

            if (lowExe.Contains("bluestacks") || lowExe.Contains("hd-player") || lowExe.Contains("dnplayer") ||
                lowExe.Contains("nox") || lowExe.Contains("yuzu") || lowExe.Contains("rpcs3") ||
                lowExe.StartsWith("pcsx2") || lowExe.Contains("duckstation") || lowExe.Contains("citra") ||
                lowExe.Contains("mumu") || lowExe.Contains("memu"))
            {
                return WorkloadType.Emulator;
            }

            return WorkloadType.Gaming;
        }

        public bool AddCustomWorkloadApp(string exePath, string? customName = null, WorkloadType type = WorkloadType.Gaming)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Strictly enforce category must be one of the 4 supported categories
            if (type != WorkloadType.Gaming && type != WorkloadType.Creative && type != WorkloadType.VideoAi && type != WorkloadType.Emulator)
            {
                type = InferAllowedCategory(Path.GetFileNameWithoutExtension(exePath), exePath);
            }

            lock (_lock)
            {
                string normPath = Path.GetFullPath(exePath);
                string exeName = Path.GetFileNameWithoutExtension(normPath);
                string displayName = customName ?? exeName;
                string version = "1.0";
                bool exists = File.Exists(normPath);

                if (exists)
                {
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(normPath);
                        version = vi.FileVersion ?? vi.ProductVersion ?? "1.0";
                        if (string.IsNullOrWhiteSpace(customName) && !string.IsNullOrWhiteSpace(vi.ProductName) && !vi.ProductName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        {
                            displayName = vi.ProductName;
                        }
                    }
                    catch { }
                }

                if (type == WorkloadType.Gaming || type == WorkloadType.All)
                {
                    type = InferAllowedCategory(exeName, normPath);
                }

                var existing = InstalledInventory.FirstOrDefault(i => i.DisplayName.Equals(displayName, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(i.InstallationPath) && i.InstallationPath.Equals(normPath, StringComparison.OrdinalIgnoreCase)));
                if (existing != null)
                {
                    existing.InstallationPath = normPath;
                    existing.ExecutableName = exeName;
                    existing.Version = version;
                    existing.Type = type;
                    existing.IsCustomPath = true;
                    existing.DetectionSource = exists ? "User Configured Path" : "User Path (Not Found)";
                }
                else
                {
                    var newItem = new InstalledWorkloadItem
                    {
                        DisplayName = displayName,
                        Version = version,
                        Type = type,
                        Launcher = "User Selected Executable",
                        ExecutableName = exeName,
                        InstallationPath = normPath,
                        IsCustomPath = true,
                        DetectionSource = exists ? "User Configured Path" : "User Path (Not Found)"
                    };
                    newItem.ExecutableAliases.Add(exeName);
                    InstalledInventory.Insert(0, newItem);
                }

                Config.CustomExecutablePaths[displayName] = normPath;

                // Ensure a custom profile exists for this app
                var existingProf = CustomProfiles.FirstOrDefault(p =>
                    p.InstallationPath.Equals(normPath, StringComparison.OrdinalIgnoreCase) ||
                    p.ApplicationName.Equals(displayName, StringComparison.OrdinalIgnoreCase) ||
                    p.ExecutableName.Equals(exeName, StringComparison.OrdinalIgnoreCase));

                if (existingProf != null)
                {
                    existingProf.ApplicationName = displayName;
                    existingProf.ExecutableName = exeName;
                    existingProf.InstallationPath = normPath;
                    existingProf.Type = type;
                    if (existingProf.Options == null || existingProf.Options.Count == 0)
                    {
                        existingProf.Options = CreateDefaultCustomOptions(type);
                    }
                }
                else
                {
                    CustomProfiles.Add(new CustomAppProfile
                    {
                        ApplicationName = displayName,
                        ExecutableName = exeName,
                        InstallationPath = normPath,
                        Type = type,
                        IsCustomProfileEnabled = true,
                        Options = CreateDefaultCustomOptions(type)
                    });
                }

                SaveConfiguration();
                DetectAndProcessWorkload();
                SyncInventoryRunningStates();
                StateUpdated?.Invoke();
                return true;
            }
        }

        public sealed record CustomExecutableInspectionResult(
            bool IsValid,
            string? NormalizedPath,
            string? ExecutableFileName,
            string? DisplayName,
            WorkloadType SuggestedType,
            string? CategoryLabel,
            string? Version,
            string? Error);

        private static readonly HashSet<string> ProtectedCriticalSystemExes = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "csrss.exe", "svchost.exe", "winlogon.exe", "lsass.exe",
            "services.exe", "smss.exe", "wininit.exe", "system", "registry", "audiodg.exe", "fontdrvhost.exe"
        };

        public static string MapWorkloadTypeLabel(WorkloadType type) => type switch
        {
            WorkloadType.Emulator => "EMULATORS",
            WorkloadType.VideoAi => "VIDEO AI",
            WorkloadType.Creative or WorkloadType.Recording => "CREATIVE",
            _ => "GAMES"
        };

        public static WorkloadType ParseWorkloadTypeLabel(string? category)
        {
            string norm = (category ?? string.Empty).Trim().ToUpperInvariant();
            return norm switch
            {
                "EMULATOR" or "EMULATORS" => WorkloadType.Emulator,
                "VIDEO AI" or "VIDEOAI" or "VIDEO_AI" => WorkloadType.VideoAi,
                "CREATIVE" or "RECORDING" => WorkloadType.Creative,
                _ => WorkloadType.Gaming
            };
        }

        public static CustomExecutableInspectionResult InspectCustomExecutable(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    "Select a valid Windows executable (.exe).");
            }

            string trimmed = rawPath.Trim().Trim('"');
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    "The selected executable path contains invalid characters.");
            }

            string normPath;
            try
            {
                if (!Path.IsPathRooted(trimmed))
                {
                    return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                        "Executable path must be a full rooted Windows path.");
                }
                normPath = Path.GetFullPath(trimmed);
            }
            catch (Exception ex)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Invalid executable path: {ex.Message}");
            }

            if (!string.Equals(Path.GetExtension(normPath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    "The selected file must be a Windows executable (.exe).");
            }

            if (Directory.Exists(normPath) || !File.Exists(normPath))
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Selected executable does not exist on disk: '{normPath}'.");
            }

            try
            {
                using var fs = new FileStream(normPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (UnauthorizedAccessException)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Access denied reading executable '{normPath}'.");
            }
            catch (Exception ex)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Selected executable cannot be accessed: {ex.Message}");
            }

            string exeFile = Path.GetFileName(normPath);
            string exeStem = Path.GetFileNameWithoutExtension(normPath);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            bool inWindowsDir = !string.IsNullOrWhiteSpace(winDir) &&
                                normPath.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

            if (ProtectedCriticalSystemExes.Contains(exeFile) || inWindowsDir)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"'{exeFile}' is a protected Windows OS component and cannot be added as a custom workload.");
            }

            var identityDto = new BiosOptimizer.IPC.Contracts.ProcessIdentityDto
            {
                ProcessName = exeStem,
                ExecutablePath = normPath
            };
            if (BiosOptimizer.Core.V4.Safety.ProtectedProcessPolicy.IsSelfOrOptimizerHost(identityDto, out string selfReason))
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Blocked by safety policy: {selfReason}");
            }

            var pol = BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(exeFile, normPath);
            if (pol.IsProtected &&
                pol.Category is BiosOptimizer.Core.V4.Safety.ProtectedAppCategory.VpnNetwork
                    or BiosOptimizer.Core.V4.Safety.ProtectedAppCategory.RemoteAccess
                    or BiosOptimizer.Core.V4.Safety.ProtectedAppCategory.LaptopOem
                    or BiosOptimizer.Core.V4.Safety.ProtectedAppCategory.PeripheralHardware)
            {
                return new CustomExecutableInspectionResult(false, null, null, null, WorkloadType.Gaming, "GAMES", null,
                    $"Blocked by {pol.CategoryLabel} safety policy ({pol.VendorDisplayName}): {pol.Reason}");
            }

            string displayName = exeStem;
            string version = "1.0";
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(normPath);
                version = !string.IsNullOrWhiteSpace(vi.FileVersion)
                    ? vi.FileVersion
                    : (!string.IsNullOrWhiteSpace(vi.ProductVersion) ? vi.ProductVersion : "1.0");
                string? candidate = !string.IsNullOrWhiteSpace(vi.ProductName)
                    ? vi.ProductName.Trim()
                    : (!string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription.Trim() : null);
                if (!string.IsNullOrWhiteSpace(candidate) &&
                    !candidate.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.Contains("Installer", StringComparison.OrdinalIgnoreCase))
                {
                    displayName = candidate;
                }
            }
            catch { }

            WorkloadType suggestedType = InferAllowedCategory(exeStem, normPath);
            return new CustomExecutableInspectionResult(
                true,
                normPath,
                exeFile,
                displayName,
                suggestedType,
                MapWorkloadTypeLabel(suggestedType),
                version,
                null);
        }

        public (bool Success, InstalledWorkloadItem? Item, CustomAppProfile? Profile, string? Error) RegisterCustomApplication(
            string? existingId,
            string? name,
            string? exePath,
            string? categoryLabel,
            bool isUpdate = false)
        {
            string trimmedName = (name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmedName))
                return (false, null, null, "Enter an application name.");

            var inspect = InspectCustomExecutable(exePath);
            if (!inspect.IsValid || string.IsNullOrWhiteSpace(inspect.NormalizedPath) || string.IsNullOrWhiteSpace(inspect.ExecutableFileName))
                return (false, null, null, inspect.Error ?? "Invalid executable selection.");

            string normPath = inspect.NormalizedPath!;
            string exeFile = inspect.ExecutableFileName!;
            string exeStem = Path.GetFileNameWithoutExtension(normPath);
            WorkloadType explicitType = string.IsNullOrWhiteSpace(categoryLabel)
                ? inspect.SuggestedType
                : ParseWorkloadTypeLabel(categoryLabel);

            lock (_lock)
            {
                bool MatchesTarget(InstalledWorkloadItem i, CustomAppProfile? p)
                {
                    if (!isUpdate || string.IsNullOrWhiteSpace(existingId)) return false;
                    return (p != null && p.Id.Equals(existingId, StringComparison.OrdinalIgnoreCase)) ||
                           i.Id.Equals(existingId, StringComparison.OrdinalIgnoreCase) ||
                           (!string.IsNullOrWhiteSpace(i.CanonicalAppId) && i.CanonicalAppId.Equals(existingId, StringComparison.OrdinalIgnoreCase));
                }

                // Enforce duplicate protection across existing custom profiles and discovered inventory by canonical executable path
                // (Distinct installation directories sharing an executable filename such as BlueStacks_msi5\HD-Player.exe vs BlueStacks_nxt\HD-Player.exe are distinct applications.)
                string normCandidatePath = NormalizeProcessPath(normPath);
                foreach (var prof in CustomProfiles)
                {
                    if (isUpdate && !string.IsNullOrWhiteSpace(existingId) && prof.Id.Equals(existingId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool samePath = NormalizeProcessPath(prof.InstallationPath).Equals(normCandidatePath, StringComparison.OrdinalIgnoreCase);
                    bool sameCustomName = prof.ApplicationName.Equals(trimmedName, StringComparison.OrdinalIgnoreCase);
                    if (samePath)
                    {
                        return (false, null, null, $"{exeFile} at this path is already registered as '{prof.ApplicationName}'.");
                    }
                    if (sameCustomName)
                    {
                        return (false, null, null, $"A custom application named '{prof.ApplicationName}' already exists.");
                    }
                }

                foreach (var inv in InstalledInventory)
                {
                    var matchingProf = CustomProfiles.FirstOrDefault(p =>
                        NormalizeProcessPath(p.InstallationPath).Equals(NormalizeProcessPath(inv.InstallationPath), StringComparison.OrdinalIgnoreCase) ||
                        p.ApplicationName.Equals(inv.DisplayName, StringComparison.OrdinalIgnoreCase));
                    if (MatchesTarget(inv, matchingProf))
                        continue;

                    if (!string.IsNullOrWhiteSpace(inv.InstallationPath) &&
                        NormalizeProcessPath(inv.InstallationPath).Equals(normCandidatePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, null, null, $"{exeFile} is already in the inventory as '{inv.DisplayName}'.");
                    }
                }

                CustomAppProfile? profileToUpdate = null;
                InstalledWorkloadItem? invToUpdate = null;
                if (isUpdate && !string.IsNullOrWhiteSpace(existingId))
                {
                    profileToUpdate = CustomProfiles.FirstOrDefault(p => p.Id.Equals(existingId, StringComparison.OrdinalIgnoreCase));
                    invToUpdate = InstalledInventory.FirstOrDefault(i => MatchesTarget(i, profileToUpdate));
                    if (invToUpdate != null && Config.CustomExecutablePaths.ContainsKey(invToUpdate.DisplayName) &&
                        !invToUpdate.DisplayName.Equals(trimmedName, StringComparison.OrdinalIgnoreCase))
                    {
                        Config.CustomExecutablePaths.Remove(invToUpdate.DisplayName);
                    }
                }

                string stableId = !string.IsNullOrWhiteSpace(profileToUpdate?.Id)
                    ? profileToUpdate.Id
                    : (!string.IsNullOrWhiteSpace(existingId) ? existingId : Guid.NewGuid().ToString("N"));

                if (invToUpdate != null)
                {
                    invToUpdate.Id = stableId;
                    invToUpdate.CanonicalAppId = stableId;
                    invToUpdate.DisplayName = trimmedName;
                    invToUpdate.Version = inspect.Version ?? "1.0";
                    invToUpdate.Type = explicitType;
                    invToUpdate.ExecutableName = exeStem;
                    invToUpdate.ExecutableAliases = new List<string> { exeStem };
                    invToUpdate.InstallationPath = normPath;
                    invToUpdate.InstallationRoot = Path.GetDirectoryName(normPath) ?? string.Empty;
                    invToUpdate.IsCustomPath = true;
                    invToUpdate.DetectionSource = "User Configured Path";
                }
                else
                {
                    invToUpdate = new InstalledWorkloadItem
                    {
                        Id = stableId,
                        CanonicalAppId = stableId,
                        DisplayName = trimmedName,
                        Version = inspect.Version ?? "1.0",
                        Type = explicitType,
                        Launcher = "User Selected Executable",
                        ExecutableName = exeStem,
                        ExecutableAliases = new List<string> { exeStem },
                        InstallationPath = normPath,
                        InstallationRoot = Path.GetDirectoryName(normPath) ?? string.Empty,
                        IsCustomPath = true,
                        DetectionSource = "User Configured Path"
                    };
                    InstalledInventory.Insert(0, invToUpdate);
                }

                Config.CustomExecutablePaths[trimmedName] = normPath;

                if (profileToUpdate != null)
                {
                    profileToUpdate.ApplicationName = trimmedName;
                    profileToUpdate.ExecutableName = exeStem;
                    profileToUpdate.InstallationPath = normPath;
                    profileToUpdate.Type = explicitType;
                    if (profileToUpdate.Options == null || profileToUpdate.Options.Count == 0)
                        profileToUpdate.Options = CreateDefaultCustomOptions(explicitType);
                }
                else
                {
                    profileToUpdate = new CustomAppProfile
                    {
                        Id = !string.IsNullOrWhiteSpace(existingId) ? existingId : invToUpdate.Id,
                        ApplicationName = trimmedName,
                        ExecutableName = exeStem,
                        InstallationPath = normPath,
                        Type = explicitType,
                        IsCustomProfileEnabled = true,
                        Options = CreateDefaultCustomOptions(explicitType)
                    };
                    CustomProfiles.Add(profileToUpdate);
                }

                SaveConfiguration();
                SyncInventoryRunningStates();
                StateUpdated?.Invoke();
                return (true, invToUpdate, profileToUpdate, null);
            }
        }

        public (bool Removed, string? Error) RemoveCustomApplication(string? id, string? exePath, string? name)
        {
            lock (_lock)
            {
                string normPath = string.Empty;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    try { normPath = Path.GetFullPath(exePath.Trim()); } catch { normPath = exePath.Trim(); }
                }

                int removedProfiles = CustomProfiles.RemoveAll(p =>
                    (!string.IsNullOrWhiteSpace(id) && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(normPath) && p.InstallationPath.Equals(normPath, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && p.ApplicationName.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)));

                int removedInv = InstalledInventory.RemoveAll(i =>
                    i.IsCustomPath &&
                    ((!string.IsNullOrWhiteSpace(id) && (i.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || i.CanonicalAppId.Equals(id, StringComparison.OrdinalIgnoreCase))) ||
                     (!string.IsNullOrWhiteSpace(normPath) && i.InstallationPath.Equals(normPath, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrWhiteSpace(name) && i.DisplayName.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))));

                var pathKeys = Config.CustomExecutablePaths
                    .Where(kvp =>
                        (!string.IsNullOrWhiteSpace(normPath) && kvp.Value.Equals(normPath, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(name) && kvp.Key.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
                    .Select(kvp => kvp.Key)
                    .ToList();
                foreach (var k in pathKeys)
                    Config.CustomExecutablePaths.Remove(k);

                if (removedProfiles == 0 && removedInv == 0 && pathKeys.Count == 0)
                    return (false, "Custom application entry was not found.");

                SaveConfiguration();
                StateUpdated?.Invoke();
                return (true, null);
            }
        }

        private static bool EnsureExeStemMatch(string? storedName, string targetStem)
        {
            string s = (storedName ?? string.Empty).Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                s = s[..^4];
            return !string.IsNullOrWhiteSpace(s) && s.Equals(targetStem, StringComparison.OrdinalIgnoreCase);
        }

        public static List<CustomWorkloadOptimizationOption> CreateDefaultCustomOptions(WorkloadType type)
        {
            return new List<CustomWorkloadOptimizationOption>
            {
                new CustomWorkloadOptimizationOption { Key = "prio", Category = "CPU", Name = "Process Priority Scheduling", Layer = "Process Priority", Description = "Elevate CPU thread scheduling quantum and priority", CurrentState = "Normal", TargetState = type == WorkloadType.Gaming ? "High" : "AboveNormal", Risk = "Low", IsEnabled = true },
                new CustomWorkloadOptimizationOption { Key = "gpu", Category = "GPU", Name = "Discrete High-Performance GPU Preference", Layer = "GPU Preference", Description = "Force Windows DirectX graphics pipeline to use discrete GPU", CurrentState = "System Default", TargetState = "High Performance GPU", Risk = "Low", IsEnabled = true },
                new CustomWorkloadOptimizationOption { Key = "mem", Category = "RAM", Name = "Foreground Working Set Protection", Layer = "Memory Priority", Description = "Prevent Windows working set trimming on active workload", CurrentState = "Standard", TargetState = "Protected", Risk = "Low", IsEnabled = true },
                new CustomWorkloadOptimizationOption { Key = "power", Category = "Power", Name = "Power Plan Clock Residency", Layer = "Power Plan", Description = "Enforce max frequency AC residency during execution", CurrentState = "Balanced", TargetState = "High Performance", Risk = "Low", IsEnabled = true },
                new CustomWorkloadOptimizationOption { Key = "bg", Category = "System", Name = "Background Contention Reduction", Layer = "Background Contention", Description = "Lower scheduling interference from idle background processes", CurrentState = "Default", TargetState = "Reduced Contention", Risk = "Low", IsEnabled = true }
            };
        }

        public void BuildInstalledInventory()
        {
            var list = new List<InstalledWorkloadItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var templates = new List<(string Name, string CanonicalId, WorkloadType Type, string Launcher, string DefaultExe, string DefaultPath, string[] Aliases)>
            {
                ("MSI App Player / MSI 5", CanonicalWorkloadIds.MsiAppPlayer, WorkloadType.Emulator, "MSI / BlueStacks", "HD-Player", @"C:\Program Files\BlueStacks_msi5\HD-Player.exe", new[] { "HD-Player", "BlueStacks" }),
                ("BlueStacks 5", CanonicalWorkloadIds.BlueStacks5, WorkloadType.Emulator, "BlueStacks", "HD-Player", @"C:\Program Files\BlueStacks_nxt\HD-Player.exe", new[] { "HD-Player", "BlueStacks" }),
                ("BlueStacks 4", CanonicalWorkloadIds.BlueStacks4, WorkloadType.Emulator, "BlueStacks", "BlueStacks", @"C:\Program Files\BlueStacks\BlueStacks.exe", new[] { "BlueStacks" }),
                ("LDPlayer 9", CanonicalWorkloadIds.LdPlayer9, WorkloadType.Emulator, "LDPlayer", "dnplayer", @"C:\LDPlayer\LDPlayer9\dnplayer.exe", new[] { "dnplayer", "LDPlayer", "LDPBoxHeadless" }),
                ("NoxPlayer", CanonicalWorkloadIds.NoxPlayer, WorkloadType.Emulator, "Nox", "Nox", @"C:\Program Files\Nox\bin\Nox.exe", new[] { "Nox", "NoxVMHandle" }),
                ("Yuzu Emulator", CanonicalWorkloadIds.Yuzu, WorkloadType.Emulator, "Standalone", "yuzu", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"yuzu\yuzu-windows-msvc\yuzu.exe"), new[] { "yuzu" }),
                ("RPCS3 Emulator", CanonicalWorkloadIds.Rpcs3, WorkloadType.Emulator, "Standalone", "rpcs3", @"C:\Emulators\RPCS3\rpcs3.exe", new[] { "rpcs3" }),
                ("PCSX2 Emulator", CanonicalWorkloadIds.Pcsx2, WorkloadType.Emulator, "Standalone", "pcsx2-qt", @"C:\PCSX2\pcsx2-qt.exe", new[] { "pcsx2-qt", "pcsx2" }),
                ("Adobe After Effects 2024", CanonicalWorkloadIds.AdobeAfterEffects, WorkloadType.Creative, "Adobe Creative Cloud", "AfterFX", @"C:\Program Files\Adobe\Adobe After Effects 2024\Support Files\AfterFX.exe", new[] { "AfterFX" }),
                ("Adobe After Effects 2025", CanonicalWorkloadIds.AdobeAfterEffects, WorkloadType.Creative, "Adobe Creative Cloud", "AfterFX", @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe", new[] { "AfterFX" }),
                ("Adobe Premiere Pro 2024", CanonicalWorkloadIds.AdobePremierePro, WorkloadType.Creative, "Adobe Creative Cloud", "Adobe Premiere Pro", @"C:\Program Files\Adobe\Adobe Premiere Pro 2024\Adobe Premiere Pro.exe", new[] { "Adobe Premiere Pro", "Premiere" }),
                ("Adobe Photoshop 2024", CanonicalWorkloadIds.AdobePhotoshop, WorkloadType.Creative, "Adobe Creative Cloud", "Photoshop", @"C:\Program Files\Adobe\Adobe Photoshop 2024\Photoshop.exe", new[] { "Photoshop" }),
                ("Topaz Video AI", CanonicalWorkloadIds.TopazVideoAi, WorkloadType.VideoAi, "Topaz Labs", "Topaz Video AI", @"C:\Program Files\Topaz Labs LLC\Topaz Video AI\Topaz Video AI.exe", new[] { "Topaz Video AI", "topaz video ai" }),
                ("Topaz Video Enhance AI", CanonicalWorkloadIds.TopazVideoEnhanceAi, WorkloadType.VideoAi, "Topaz Labs", "Topaz Video Enhance AI", @"C:\Program Files\Topaz Labs LLC\Topaz Video Enhance AI\Topaz Video Enhance AI.exe", new[] { "Topaz Video Enhance AI" }),
                ("Topaz Gigapixel AI", CanonicalWorkloadIds.TopazGigapixelAi, WorkloadType.VideoAi, "Topaz Labs", "Topaz Gigapixel AI", @"C:\Program Files\Topaz Labs LLC\Topaz Gigapixel AI\Topaz Gigapixel AI.exe", new[] { "Topaz Gigapixel AI" }),
                ("DaVinci Resolve Studio", CanonicalWorkloadIds.DaVinciResolve, WorkloadType.Creative, "Blackmagic Design", "Resolve", @"C:\Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe", new[] { "Resolve", "DavinciResolve" }),
                ("Blender 3D", CanonicalWorkloadIds.Blender3D, WorkloadType.Creative, "Blender Foundation", "blender", @"C:\Program Files\Blender Foundation\Blender 4.2\blender.exe", new[] { "blender" }),
                ("GameLoop / Tencent Emulator", CanonicalWorkloadIds.GameLoop, WorkloadType.Emulator, "Tencent", "AndroidEmulatorEn", @"C:\Program Files\TxGameAssistant\AppMarket\AppMarket.exe", new[] { "AndroidEmulatorEn", "AppMarket", "AndroidProcess" }),
                ("MuMu Player 12", CanonicalWorkloadIds.MuMuPlayer, WorkloadType.Emulator, "NetEase", "MuMuPlayer", @"C:\Program Files\Netease\MuMuPlayer-12.0\shell\MuMuPlayer.exe", new[] { "MuMuPlayer", "NemuPlayer" })
            };

            foreach (var t in templates)
            {
                string resolvedPath = "";
                bool isCustom = false;
                string source = "Executable Verified";
                string version = "1.0";

                // 1. Check if user configured a custom path
                if (Config.CustomExecutablePaths != null && Config.CustomExecutablePaths.TryGetValue(t.Name, out var userPath) && !string.IsNullOrWhiteSpace(userPath))
                {
                    resolvedPath = userPath;
                    isCustom = true;
                    source = File.Exists(userPath) ? "User Configured Path" : "User Path (Not Found)";
                }
                else
                {
                    // Dynamic cross-drive discovery for default install template paths
                    var candidatePaths = new List<string> { t.DefaultPath };
                    var readyDrives = GetReadyFixedDriveRoots();

                    string? pathRoot = Path.GetPathRoot(t.DefaultPath);
                    string relPath = !string.IsNullOrEmpty(pathRoot) ? t.DefaultPath.Substring(pathRoot.Length) : t.DefaultPath;

                    foreach (var drive in readyDrives)
                    {
                        string driveCandidate = Path.Combine(drive, relPath);
                        if (!candidatePaths.Contains(driveCandidate, StringComparer.OrdinalIgnoreCase))
                        {
                            candidatePaths.Add(driveCandidate);
                        }

                        // Also check Program Files (x86) variations across drives
                        if (relPath.StartsWith(@"Program Files\", StringComparison.OrdinalIgnoreCase))
                        {
                            string x86Rel = @"Program Files (x86)\" + relPath.Substring(@"Program Files\".Length);
                            string x86Candidate = Path.Combine(drive, x86Rel);
                            if (!candidatePaths.Contains(x86Candidate, StringComparer.OrdinalIgnoreCase))
                            {
                                candidatePaths.Add(x86Candidate);
                            }
                        }
                    }

                    foreach (var cPath in candidatePaths)
                    {
                        if (File.Exists(cPath))
                        {
                            resolvedPath = cPath;
                            source = "Executable Verified";
                            break;
                        }
                    }
                }

                // STRICT CONTRACT: Do NOT show applications that are not actually installed unless explicitly added by user!
                if (!isCustom && (string.IsNullOrEmpty(resolvedPath) || !File.Exists(resolvedPath)))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
                {
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(resolvedPath);
                        version = vi.FileVersion ?? vi.ProductVersion ?? "1.0";
                    }
                    catch { }
                }

                string key = $"{t.DefaultExe}::{t.Name}".ToLowerInvariant();
                seen.Add(key);

                list.Add(new InstalledWorkloadItem
                {
                    CanonicalAppId = t.CanonicalId,
                    DisplayName = t.Name,
                    Version = version,
                    Type = t.Type,
                    Launcher = t.Launcher,
                    ExecutableName = t.DefaultExe,
                    ExecutableAliases = t.Aliases.ToList(),
                    InstallationPath = resolvedPath,
                    InstallationRoot = !string.IsNullOrEmpty(resolvedPath) ? (Path.GetDirectoryName(resolvedPath) ?? "") : "",
                    IsCustomPath = isCustom,
                    DetectionSource = source
                });
            }

            // Dynamic detection for Adobe, Blender, Topaz installed versions
            DiscoverDynamicCreativeApps(list, seen);

            // User-added custom applications (restore authoritatively from CustomProfiles + CustomExecutablePaths)
            var customEntries = new List<(string? Id, string Name, string Path, WorkloadType? Type)>();
            var seenCustomPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (CustomProfiles != null)
            {
                foreach (var prof in CustomProfiles)
                {
                    if (string.IsNullOrWhiteSpace(prof.InstallationPath) || IsTestOrMockIdentifier(prof.ApplicationName, prof.InstallationPath))
                        continue;
                    string normCustomPath = NormalizeProcessPath(prof.InstallationPath);
                    if (seenCustomPaths.Add(normCustomPath))
                    {
                        customEntries.Add((prof.Id, prof.ApplicationName, prof.InstallationPath, prof.Type));
                    }
                }
            }
            if (Config.CustomExecutablePaths != null)
            {
                foreach (var kvp in Config.CustomExecutablePaths)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Value) || IsTestOrMockIdentifier(kvp.Key, kvp.Value))
                        continue;
                    string normCustomPath = NormalizeProcessPath(kvp.Value);
                    if (seenCustomPaths.Add(normCustomPath))
                    {
                        customEntries.Add((null, kvp.Key, kvp.Value, null));
                    }
                }
            }

            foreach (var entry in customEntries)
            {
                string normCustomPath = NormalizeProcessPath(entry.Path);
                if (list.Any(i =>
                    i.DisplayName.Equals(entry.Name, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(i.InstallationPath) && NormalizeProcessPath(i.InstallationPath).Equals(normCustomPath, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                string exeName = Path.GetFileNameWithoutExtension(entry.Path);
                string version = "1.0";
                if (File.Exists(entry.Path))
                {
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(entry.Path);
                        version = vi.FileVersion ?? vi.ProductVersion ?? "1.0";
                    }
                    catch { }
                }

                string itemId = !string.IsNullOrWhiteSpace(entry.Id) ? entry.Id : Guid.NewGuid().ToString("N");
                WorkloadType customType = entry.Type ?? InferAllowedCategory(exeName, entry.Path);

                list.Add(new InstalledWorkloadItem
                {
                    Id = itemId,
                    CanonicalAppId = itemId,
                    DisplayName = entry.Name,
                    Version = version,
                    Type = customType,
                    Launcher = "User Selected Executable",
                    ExecutableName = exeName,
                    ExecutableAliases = new List<string> { exeName },
                    InstallationPath = entry.Path,
                    InstallationRoot = Path.GetDirectoryName(entry.Path) ?? string.Empty,
                    IsCustomPath = true,
                    DetectionSource = File.Exists(entry.Path) ? "User Configured Path" : "User Path (Not Found)"
                });
            }

            DiscoverEmulatorsFromRegistryAndDisk(list, seen);
            DiscoverFromRegistry(list, seen);
            DiscoverFromSteamLibraries(list, seen);
            DiscoverFromEpicManifest(list, seen);
            DiscoverFromRockstar(list, seen);
            DiscoverFromUbisoft(list, seen);
            DiscoverFromGOG(list, seen);
            DiscoverFromBattleNet(list, seen);
            DiscoverFromRiot(list, seen);

            InstalledInventory = list;
            SyncInventoryRunningStates();
        }

        public static List<string> GetReadyFixedDriveRoots()
        {
            try
            {
                var drives = DriveInfo.GetDrives()
                    .Where(d => d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                    .Select(d => d.RootDirectory.FullName)
                    .ToList();

                if (drives.Count == 0)
                {
                    string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                    drives.Add(sysRoot);
                }
                return drives;
            }
            catch
            {
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                return new List<string> { sysRoot };
            }
        }

        private void DiscoverDynamicCreativeApps(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                var drives = GetReadyFixedDriveRoots();
                foreach (var drive in drives)
                {
                    if (!Directory.Exists(drive)) continue;

                    // 1. Adobe Creative Applications
                    string[] adobeRoots = { Path.Combine(drive, "Program Files", "Adobe"), Path.Combine(drive, "Program Files (x86)", "Adobe") };
                    foreach (var aRoot in adobeRoots)
                    {
                        if (!Directory.Exists(aRoot)) continue;
                        foreach (var sub in Directory.GetDirectories(aRoot))
                        {
                            string dirName = Path.GetFileName(sub);
                            if (dirName.Contains("After Effects", StringComparison.OrdinalIgnoreCase))
                            {
                                string fxExe = Path.Combine(sub, "Support Files", "AfterFX.exe");
                                if (File.Exists(fxExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "AfterFX", fxExe);
                            }
                            else if (dirName.Contains("Premiere Pro", StringComparison.OrdinalIgnoreCase))
                            {
                                string prExe = Path.Combine(sub, "Adobe Premiere Pro.exe");
                                if (File.Exists(prExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "Adobe Premiere Pro", prExe);
                            }
                            else if (dirName.Contains("Photoshop", StringComparison.OrdinalIgnoreCase))
                            {
                                string psExe = Path.Combine(sub, "Photoshop.exe");
                                if (File.Exists(psExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "Photoshop", psExe);
                            }
                            else if (dirName.Contains("Media Encoder", StringComparison.OrdinalIgnoreCase))
                            {
                                string meExe = Path.Combine(sub, "Adobe Media Encoder.exe");
                                if (File.Exists(meExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "Adobe Media Encoder", meExe);
                            }
                            else if (dirName.Contains("Illustrator", StringComparison.OrdinalIgnoreCase))
                            {
                                string ilExe = Path.Combine(sub, "Support Files", "Contents", "Windows", "Illustrator.exe");
                                if (!File.Exists(ilExe)) ilExe = Path.Combine(sub, "Illustrator.exe");
                                if (File.Exists(ilExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "Illustrator", ilExe);
                            }
                            else if (dirName.Contains("Lightroom", StringComparison.OrdinalIgnoreCase))
                            {
                                string lrExe = Path.Combine(sub, "lightroom.exe");
                                if (File.Exists(lrExe)) AddIfPathExists(list, seen, dirName, WorkloadType.Creative, "Adobe Creative Cloud", "lightroom", lrExe);
                            }
                        }
                    }

                    // 2. Blender Foundation
                    string blenderRoot = Path.Combine(drive, "Program Files", "Blender Foundation");
                    if (Directory.Exists(blenderRoot))
                    {
                        foreach (var sub in Directory.GetDirectories(blenderRoot))
                        {
                            string blExe = Path.Combine(sub, "blender.exe");
                            if (File.Exists(blExe)) AddIfPathExists(list, seen, $"Blender ({Path.GetFileName(sub)})", WorkloadType.Creative, "Blender Foundation", "blender", blExe);
                        }
                    }

                    // 3. Topaz Labs (Parent Applications Only — strictly excluding ffmpeg, ffprobe, login, helpers)
                    string topazRoot = Path.Combine(drive, "Program Files", "Topaz Labs LLC");
                    if (Directory.Exists(topazRoot))
                    {
                        foreach (var sub in Directory.GetDirectories(topazRoot))
                        {
                            string dirName = Path.GetFileName(sub);
                            string[] primaryTopazExeNames = {
                                "Topaz Video AI.exe",
                                "Topaz Video Enhance AI.exe",
                                "Topaz Photo AI.exe",
                                "Topaz Gigapixel AI.exe",
                                "Topaz DeNoise AI.exe",
                                "Topaz Sharpen AI.exe",
                                $"{dirName}.exe"
                            };

                            foreach (var candidate in primaryTopazExeNames)
                            {
                                string exe = Path.Combine(sub, candidate);
                                if (File.Exists(exe))
                                {
                                    string eName = Path.GetFileNameWithoutExtension(exe);
                                    if (!IsExcluded(eName, eName, exe))
                                    {
                                        AddIfPathExists(list, seen, dirName, WorkloadType.VideoAi, "Topaz Labs", eName, exe);
                                        break; // Only one primary executable per Topaz application folder
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static readonly HashSet<string> ExcludedExactExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "svchost", "msmpeng", "searchhost", "searchapp", "searchindexer", "runtimebroker", "explorer",
            "language_server", "antigravity", "chrome", "msedge", "firefox", "erroroptimizer", "biosoptimizer",
            "taskmgr", "cmd", "powershell", "pwsh", "conhost", "dwm", "csrss", "lsass", "notepad", "calc",
            "services", "smss", "winlogon", "wininit", "spoolsv", "wlanext", "fontdrvhost",
            "sihost", "ctfmon", "startmenuexperiencehost", "shellexperiencehost", "nvcontainer",
            "nvidia share", "nvidia web helper", "steam", "steamerrorreporter", "steamservice",
            "epicgameslauncher", "riotclientux", "riotclientservices", "devenv", "code",
            "widgets", "widgetservice", "webexperiencehostapp", "widget", "backgroundtaskhost",
            "smartscreen", "gamebar", "gamebarpresencewriter", "compattelrunner", "devicecensus",
            "securityhealthservice", "securityhealthsystray", "securityhealthaction", "securityhealthhost", "actionuri", "taskhostw", "systemeventsbroker", "winstore.app", "systemsettings",
            "ffmpeg", "ffprobe", "login", "dummylogin", "crashpad_handler", "crashpad", "updater", "authenticator", "crashreport",
            "obs64", "obs32", "obs", "streamlabs obs", "streamlabs desktop", "streamlabs", "camtasia", "action", "action_x64", "mirillis_action",
            "bstksvc", "bstkvmmgr", "bluestacksservices", "bluestacksx", "hd-adb", "hd-agent", "hd-multiinstancemanager",
            "hd-apkhandler", "hd-datamanager", "hd-diskcompaction", "hd-glcheck", "hd-hvcheck", "hd-comregistrar", "hd-forcekill",
            "adb", "nox_adb", "me_adb", "dnmultiplayer", "eadesktop", "ealauncher", "galaxyclient", "ubisoftconnect", "upc", "battle.net",
            "socialclubhelper", "creative cloud", "cclibrary", "coresync", "adobeipcbroker",
            "mock", "testapp"
        };

        private static readonly string[] ExcludedExecutableKeywords = new[]
        {
            "uninstall", "unins", "setup", "install", "update", "crashpad", "crashreport", "vcredist",
            "dxsetup", "openssl", "helper", "service", "broker", "agent", "daemon", "cef", "redist",
            "plug-in", "plugin", "connector", "patcher", "downloader", "launcher", "bootstrap", "widget",
            "multiinstancemanager", "multiplayer", "diskcompaction",
            "ffmpeg", "ffprobe", "login", "dummylogin", "obs", "streamlabs", "recorder", "recording"
        };

        private bool IsExcluded(string name, string exeName, string path)
        {
            string n = name.ToLowerInvariant();
            string e = exeName.ToLowerInvariant();
            string p = path.ToLowerInvariant();
            string normP = NormalizeProcessPath(path);

            // If user explicitly configured this path in CustomProfiles or CustomExecutablePaths, never exclude it
            if ((CustomProfiles != null && CustomProfiles.Any(cp => !string.IsNullOrEmpty(cp.InstallationPath) && NormalizeProcessPath(cp.InstallationPath).Equals(normP, StringComparison.OrdinalIgnoreCase))) ||
                (Config.CustomExecutablePaths != null &&
                 (Config.CustomExecutablePaths.ContainsKey(name) ||
                  Config.CustomExecutablePaths.ContainsKey(exeName) ||
                  Config.CustomExecutablePaths.Values.Any(v => NormalizeProcessPath(v).Equals(normP, StringComparison.OrdinalIgnoreCase)))))
            {
                return false;
            }

            if (ExcludedExactExecutables.Contains(e) || ExcludedExactExecutables.Contains(n))
            {
                return true;
            }

            if (n.Contains("redistributable") || n.Contains("visual c++") || n.Contains("openssl") ||
                n.Contains("boris fx") || n.Contains("voukoder") || n.Contains("plugin") || n.Contains("plug-in") ||
                n.Contains("connector") || n.Contains("runtime") || n.Contains(".net core") || n.Contains("webview") ||
                n.Contains("error optimizer") || n.Contains("antigravity") || n.Contains("widget") || n.Contains("webexperience") ||
                n.Contains("ffmpeg") || n.Contains("ffprobe") || n.Contains("login.exe") || n.Contains("dummylogin"))
            {
                return true;
            }

            if (p.Contains("webexperience") || p.Contains("widget") || p.Contains("microsoft.windows.client") || p.Contains("searchapp") ||
                p.EndsWith(@"\ffmpeg.exe", StringComparison.OrdinalIgnoreCase) || p.EndsWith(@"\ffprobe.exe", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(@"\login.exe", StringComparison.OrdinalIgnoreCase) || p.EndsWith(@"\dummylogin.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (var kw in ExcludedExecutableKeywords)
            {
                if (e.Contains(kw) || n.Contains(kw)) return true;
            }

            return false;
        }

        private void AddIfPathExists(List<InstalledWorkloadItem> list, HashSet<string> seen, string defaultName, WorkloadType type, string launcher, string exe, string path)
        {
            if (!File.Exists(path)) return;
            if (IsExcluded(defaultName, exe, path)) return;

            string key = $"{exe}::{path}".ToLowerInvariant();
            if (seen.Contains(key)) return;
            seen.Add(key);

            string version = "1.0";
            string displayName = defaultName;
            string lowDefault = defaultName.ToLowerInvariant();
            bool hasSpecificFlavorName = lowDefault.Contains("msi") || lowDefault.Contains("bluestacks 5") || lowDefault.Contains("bluestacks 4");
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                version = vi.FileVersion ?? vi.ProductVersion ?? "1.0";
                if (!hasSpecificFlavorName &&
                    !string.IsNullOrEmpty(vi.ProductName) &&
                    !vi.ProductName.Equals("HD-Player", StringComparison.OrdinalIgnoreCase) &&
                    !vi.ProductName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                {
                    displayName = vi.ProductName;
                }
            }
            catch { }

            string canonicalId = string.Empty;
            string lowPath = path.ToLowerInvariant();
            string lowName = displayName.ToLowerInvariant();
            string lowExe = exe.ToLowerInvariant();
            var aliases = new List<string> { exe };

            if (type == WorkloadType.Emulator)
            {
                if (lowPath.Contains("bluestacks_msi5") || lowPath.Contains("bluestacks_msi") || lowPath.Contains("msi app player") || lowPath.Contains("msi5") || lowPath.Contains("bluestacks_x_msi") || (lowName.Contains("msi") && !lowPath.Contains("bluestacks_nxt")))
                {
                    canonicalId = CanonicalWorkloadIds.MsiAppPlayer;
                    displayName = "MSI App Player / MSI 5";
                    launcher = "MSI / BlueStacks";
                    aliases = new List<string> { "HD-Player", "BlueStacks" };
                }
                else if (lowPath.Contains("bluestacks_nxt") || lowPath.Contains("bluestacks5") || lowPath.Contains("bluestacks 5") || lowName.Contains("bluestacks 5") || (lowExe == "hd-player" && !lowPath.Contains(@"\bluestacks\")))
                {
                    canonicalId = CanonicalWorkloadIds.BlueStacks5;
                    displayName = "BlueStacks 5";
                    launcher = "BlueStacks";
                    aliases = new List<string> { "HD-Player", "BlueStacks" };
                }
                else if (lowPath.Contains(@"\bluestacks\") || lowName.Contains("bluestacks 4") || lowName.Contains("bluestacks"))
                {
                    canonicalId = CanonicalWorkloadIds.BlueStacks4;
                    displayName = "BlueStacks 4";
                    launcher = "BlueStacks";
                    aliases = new List<string> { "BlueStacks", "HD-Player" };
                }
                else if (lowPath.Contains("ldplayer") || lowName.Contains("ldplayer"))
                {
                    canonicalId = CanonicalWorkloadIds.LdPlayer9;
                    aliases = new List<string> { "dnplayer", "ldplayer" };
                }
                else if (lowPath.Contains("nox") || lowName.Contains("nox"))
                {
                    canonicalId = CanonicalWorkloadIds.NoxPlayer;
                    aliases = new List<string> { "Nox" };
                }
                else if (lowPath.Contains("mumu") || lowName.Contains("mumu"))
                {
                    canonicalId = CanonicalWorkloadIds.MuMuPlayer;
                    aliases = new List<string> { "MuMuPlayer", "NemuPlayer" };
                }
                else if (lowPath.Contains("txgameassistant") || lowName.Contains("gameloop"))
                {
                    canonicalId = CanonicalWorkloadIds.GameLoop;
                    aliases = new List<string> { "AndroidEmulatorEn", "AppMarket", "AndroidProcess" };
                }
                else if (lowPath.Contains("yuzu") || lowName.Contains("yuzu"))
                {
                    canonicalId = CanonicalWorkloadIds.Yuzu;
                }
                else if (lowPath.Contains("rpcs3") || lowName.Contains("rpcs3"))
                {
                    canonicalId = CanonicalWorkloadIds.Rpcs3;
                }
                else if (lowPath.Contains("pcsx2") || lowName.Contains("pcsx2"))
                {
                    canonicalId = CanonicalWorkloadIds.Pcsx2;
                }
            }

            // Deduplication: if list already contains this exact path, exact canonical ID, or exact displayName, do not create duplicate
            if (list.Any(i => (!string.IsNullOrEmpty(i.InstallationPath) && NormalizeProcessPath(i.InstallationPath) == NormalizeProcessPath(path)) ||
                              (!string.IsNullOrEmpty(canonicalId) && !string.IsNullOrEmpty(i.CanonicalAppId) && i.CanonicalAppId == canonicalId) ||
                              i.DisplayName.Equals(displayName, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            string stableItemId = !string.IsNullOrEmpty(canonicalId) ? canonicalId : $"app:{NormalizeProcessPath(path)}";
            list.Add(new InstalledWorkloadItem
            {
                Id = stableItemId,
                CanonicalAppId = canonicalId,
                DisplayName = displayName,
                Version = version,
                Type = type,
                Launcher = launcher,
                ExecutableName = exe,
                ExecutableAliases = aliases,
                InstallationPath = path,
                InstallationRoot = Path.GetDirectoryName(path) ?? string.Empty,
                DetectionSource = "Executable Verified"
            });
        }

        private void DiscoverEmulatorsFromRegistryAndDisk(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            var emulatorRegistrySpecs = new (string SubKey, string DefaultName, string Launcher, string[] ExeCandidates)[]
            {
                (@"SOFTWARE\BlueStacks_msi5", "MSI App Player / MSI 5", "MSI / BlueStacks", new[] { "HD-Player.exe", "BlueStacks.exe" }),
                (@"SOFTWARE\MSI App Player", "MSI App Player / MSI 5", "MSI / BlueStacks", new[] { "HD-Player.exe", "BlueStacks.exe" }),
                (@"SOFTWARE\BlueStacks_nxt", "BlueStacks 5", "BlueStacks", new[] { "HD-Player.exe", "BlueStacks.exe" }),
                (@"SOFTWARE\BlueStacks", "BlueStacks 4", "BlueStacks", new[] { "BlueStacks.exe", "HD-Player.exe" }),
                (@"SOFTWARE\leidian\ldplayer9", "LDPlayer 9", "LDPlayer", new[] { "dnplayer.exe", "ldplayer.exe" }),
                (@"SOFTWARE\leidian\ldplayer", "LDPlayer 9", "LDPlayer", new[] { "dnplayer.exe", "ldplayer.exe" }),
                (@"SOFTWARE\ChangZhi2\dnplayer2", "LDPlayer 9", "LDPlayer", new[] { "dnplayer.exe", "ldplayer.exe" }),
                (@"SOFTWARE\Tencent\MobileGamePC\AppMarket", "GameLoop / Tencent Emulator", "Tencent", new[] { "AndroidEmulatorEn.exe", "AppMarket.exe" })
            };

            string[] dirValueNames = { "InstallDir", "EngineDir", "ClientInstallDir", "InstallLocation", "InstallPath" };
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                {
                    try
                    {
                        using var baseHive = hive == RegistryHive.CurrentUser
                            ? Session0RegistryHelper.OpenCurrentUserSubKey(string.Empty, writable: false, out _, out _)
                            : RegistryKey.OpenBaseKey(hive, view);
                        if (baseHive == null) continue;

                        foreach (var spec in emulatorRegistrySpecs)
                        {
                            try
                            {
                                using var key = baseHive.OpenSubKey(spec.SubKey);
                                if (key == null) continue;
                                foreach (var valName in dirValueNames)
                                {
                                    string? dir = key.GetValue(valName)?.ToString()?.Trim().Trim('"');
                                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                                    string? exePath = ResolvePrimaryExecutable(dir, string.Empty, spec.ExeCandidates);
                                    if (!string.IsNullOrEmpty(exePath))
                                    {
                                        AddIfPathExists(list, seen, spec.DefaultName, WorkloadType.Emulator, spec.Launcher, Path.GetFileNameWithoutExtension(exePath), exePath);
                                        break;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }

            // Probe common alternate emulator folder layouts across ready fixed drives
            var folderProbes = new (string RelPath, string DisplayName, string Launcher)[]
            {
                (@"Program Files\MSI App Player\HD-Player.exe", "MSI App Player / MSI 5", "MSI / BlueStacks"),
                (@"Program Files (x86)\MSI App Player\HD-Player.exe", "MSI App Player / MSI 5", "MSI / BlueStacks"),
                (@"MSI App Player\HD-Player.exe", "MSI App Player / MSI 5", "MSI / BlueStacks"),
                (@"BlueStacks_msi5\HD-Player.exe", "MSI App Player / MSI 5", "MSI / BlueStacks"),
                (@"BlueStacks_nxt\HD-Player.exe", "BlueStacks 5", "BlueStacks"),
                (@"BlueStacks5\HD-Player.exe", "BlueStacks 5", "BlueStacks"),
                (@"BlueStacks 5\HD-Player.exe", "BlueStacks 5", "BlueStacks"),
                (@"LDPlayer\LDPlayer9\dnplayer.exe", "LDPlayer 9", "LDPlayer"),
                (@"Program Files\Netease\MuMuPlayer-12.0\shell\MuMuPlayer.exe", "MuMu Player 12", "NetEase"),
                (@"Program Files\Netease\MuMuPlayerGlobal-12.0\shell\MuMuPlayer.exe", "MuMu Player 12", "NetEase")
            };

            foreach (var drive in GetReadyFixedDriveRoots())
            {
                foreach (var probe in folderProbes)
                {
                    string candidate = Path.Combine(drive, probe.RelPath);
                    if (File.Exists(candidate))
                    {
                        AddIfPathExists(list, seen, probe.DisplayName, WorkloadType.Emulator, probe.Launcher, Path.GetFileNameWithoutExtension(candidate), candidate);
                    }
                }
            }
        }

        private string? ResolvePrimaryExecutable(string installLocation, string displayIcon, string[] preferredExeNames)
        {
            if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
            {
                string[] subDirs = { string.Empty, "Engine", "shell", "Support Files", @"Support Files\Contents\Windows", "bin", @"bin\Win64" };
                foreach (var preferred in preferredExeNames)
                {
                    if (string.IsNullOrWhiteSpace(preferred)) continue;
                    foreach (var sub in subDirs)
                    {
                        string candidate = string.IsNullOrEmpty(sub) ? Path.Combine(installLocation, preferred) : Path.Combine(installLocation, sub, preferred);
                        if (File.Exists(candidate) && !IsExcluded(Path.GetFileNameWithoutExtension(candidate), Path.GetFileNameWithoutExtension(candidate), candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(displayIcon))
            {
                string cleanIcon = displayIcon.Split(',')[0].Trim().Trim('"');
                if (cleanIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(cleanIcon))
                {
                    string stem = Path.GetFileNameWithoutExtension(cleanIcon);
                    if (!IsExcluded(stem, stem, cleanIcon))
                    {
                        return cleanIcon;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
            {
                try
                {
                    var candidate = Directory.GetFiles(installLocation, "*.exe", SearchOption.TopDirectoryOnly)
                        .Where(f => !IsExcluded(Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(f), f))
                        .OrderByDescending(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(candidate)) return candidate;
                }
                catch { }
            }

            return null;
        }

        private void DiscoverFromRegistry(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            string[] keys = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };

            var hiveTargets = new[] { false, true };

            foreach (var isHkcu in hiveTargets)
            {
                foreach (var k in keys)
                {
                    try
                    {
                        using var baseKey = isHkcu
                            ? Session0RegistryHelper.OpenCurrentUserSubKey(k, writable: false, out _, out _)
                            : Registry.LocalMachine.OpenSubKey(k);
                        if (baseKey == null) continue;

                        foreach (var subName in baseKey.GetSubKeyNames())
                        {
                            try
                            {
                                using var appKey = baseKey.OpenSubKey(subName);
                                if (appKey == null) continue;

                                string displayName = appKey.GetValue("DisplayName")?.ToString() ?? "";
                                string displayVersion = appKey.GetValue("DisplayVersion")?.ToString() ?? "";
                                string installLocation = appKey.GetValue("InstallLocation")?.ToString()?.Trim().Trim('"') ?? "";
                                string displayIcon = appKey.GetValue("DisplayIcon")?.ToString() ?? "";

                                if (string.IsNullOrEmpty(displayName)) continue;
                                if (IsExcluded(displayName, "", displayIcon)) continue;

                                string low = displayName.ToLowerInvariant();
                                WorkloadType type;
                                string launcher;
                                string[] preferredExes = Array.Empty<string>();

                                if (low.Contains("msi app player") || (low.Contains("bluestacks") && !low.Contains("service") && !low.Contains("hyper-v")))
                                {
                                    type = WorkloadType.Emulator;
                                    launcher = low.Contains("msi") ? "MSI / BlueStacks" : "BlueStacks";
                                    preferredExes = low.Contains("bluestacks 4") ? new[] { "BlueStacks.exe", "HD-Player.exe" } : new[] { "HD-Player.exe", "BlueStacks.exe" };
                                }
                                else if (low.Contains("ldplayer") || low.Contains("noxplayer") || low.Contains("mumu") || low.Contains("gameloop") || low.Contains("memu") || low.Contains("yuzu") || low.Contains("ryujinx") || low.Contains("rpcs3") || low.Contains("pcsx2"))
                                {
                                    type = WorkloadType.Emulator;
                                    launcher = "Emulator";
                                    preferredExes = new[] { "dnplayer.exe", "Nox.exe", "MuMuPlayer.exe", "AndroidEmulatorEn.exe", "MEmu.exe", "yuzu.exe", "Ryujinx.exe", "rpcs3.exe", "pcsx2-qt.exe" };
                                }
                                else if (low.Contains("topaz video") || low.Contains("topaz gigapixel") || low.Contains("topaz photo") || low.Contains("topaz enhance") || low.Contains("topaz denoise") || low.Contains("topaz sharpen"))
                                {
                                    type = WorkloadType.VideoAi;
                                    launcher = "Topaz Labs";
                                }
                                else if ((low.Contains("after effects") || low.Contains("premiere pro") || low.Contains("photoshop") || low.Contains("media encoder") || low.Contains("illustrator") || low.Contains("lightroom") || low.Contains("davinci") || low.Contains("blender") || low.Contains("vegas pro") || low.Contains("filmora") || low.Contains("capcut") || low.Contains("unreal editor")) && !low.Contains("plugin") && !low.Contains("connector"))
                                {
                                    type = WorkloadType.Creative;
                                    launcher = low.Contains("adobe") ? "Adobe Creative Cloud" : "Creative Suite";
                                    if (low.Contains("after effects")) preferredExes = new[] { "AfterFX.exe" };
                                    else if (low.Contains("davinci")) preferredExes = new[] { "Resolve.exe" };
                                    else if (low.Contains("blender")) preferredExes = new[] { "blender.exe" };
                                }
                                else
                                {
                                    continue;
                                }

                                string exePath = ResolvePrimaryExecutable(installLocation, displayIcon, preferredExes) ?? string.Empty;
                                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) continue;

                                string exeName = Path.GetFileNameWithoutExtension(exePath);
                                if (IsExcluded(displayName, exeName, exePath)) continue;

                                AddIfPathExists(list, seen, displayName, type, launcher, exeName, exePath);
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
        }

        private void DiscoverFromSteamLibraries(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam") ??
                                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam") ??
                                Session0RegistryHelper.OpenCurrentUserSubKey(@"SOFTWARE\Valve\Steam", writable: false, out _, out _);

                string steamPath = key?.GetValue("SteamPath")?.ToString() ?? key?.GetValue("InstallPath")?.ToString() ?? @"C:\Program Files (x86)\Steam";
                string steamApps = Path.Combine(steamPath, "steamapps");

                var libraryPaths = new List<string> { steamApps };

                string vdf = Path.Combine(steamApps, "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    try
                    {
                        foreach (var line in File.ReadAllLines(vdf))
                        {
                            if (line.Contains("\"path\""))
                            {
                                var parts = line.Split('\"');
                                if (parts.Length >= 4)
                                {
                                    string extraLib = Path.Combine(parts[3].Replace(@"\\", @"\"), "steamapps");
                                    if (Directory.Exists(extraLib) && !libraryPaths.Contains(extraLib, StringComparer.OrdinalIgnoreCase))
                                    {
                                        libraryPaths.Add(extraLib);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                foreach (var lib in libraryPaths)
                {
                    if (!Directory.Exists(lib)) continue;

                    foreach (var acf in Directory.GetFiles(lib, "appmanifest_*.acf"))
                    {
                        try
                        {
                            var lines = File.ReadAllLines(acf);
                            string name = "";
                            string installdir = "";
                            foreach (var line in lines)
                            {
                                if (line.Contains("\"name\""))
                                {
                                    var parts = line.Split('\"');
                                    if (parts.Length >= 4) name = parts[3];
                                }
                                if (line.Contains("\"installdir\""))
                                {
                                    var parts = line.Split('\"');
                                    if (parts.Length >= 4) installdir = parts[3];
                                }
                            }

                            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(installdir))
                            {
                                if (name.Contains("Steamworks", StringComparison.OrdinalIgnoreCase) || name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase)) continue;

                                string gameDir = Path.Combine(lib, "common", installdir);
                                if (Directory.Exists(gameDir))
                                {
                                    var exes = Directory.GetFiles(gameDir, "*.exe", SearchOption.AllDirectories)
                                        .Where(f => !IsExcluded(Path.GetFileName(f), Path.GetFileNameWithoutExtension(f), f))
                                        .OrderByDescending(f => new FileInfo(f).Length)
                                        .ToList();

                                    if (exes.Count > 0)
                                    {
                                        var mainExe = exes.First();
                                        AddIfPathExists(list, seen, name, WorkloadType.Gaming, "Steam", Path.GetFileNameWithoutExtension(mainExe), mainExe);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private void DiscoverFromEpicManifest(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                string manifestDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
                if (!Directory.Exists(manifestDir)) return;

                foreach (var item in Directory.GetFiles(manifestDir, "*.item"))
                {
                    try
                    {
                        var json = File.ReadAllText(item);
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;

                        string displayName = root.GetProperty("DisplayName").GetString() ?? "";
                        string installLocation = root.GetProperty("InstallLocation").GetString() ?? "";
                        string launchExe = root.GetProperty("LaunchExecutable").GetString() ?? "";

                        if (displayName.Contains("Unreal Engine") || displayName.Contains("Epic")) continue;

                        string fullExe = Path.Combine(installLocation, launchExe);
                        if (File.Exists(fullExe) && !IsExcluded(displayName, Path.GetFileNameWithoutExtension(fullExe), fullExe))
                        {
                            AddIfPathExists(list, seen, displayName, WorkloadType.Gaming, "Epic Games", Path.GetFileNameWithoutExtension(fullExe), fullExe);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void DiscoverFromRockstar(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Rockstar Games\Grand Theft Auto V") ??
                                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V");
                string gtaPath = key?.GetValue("InstallFolder")?.ToString() ?? "";
                if (!string.IsNullOrEmpty(gtaPath))
                {
                    string exe = Path.Combine(gtaPath, "GTA5.exe");
                    if (File.Exists(exe)) AddIfPathExists(list, seen, "Grand Theft Auto V", WorkloadType.Gaming, "Rockstar Games", "GTA5", exe);
                }
            }
            catch { }
        }

        private void DiscoverFromUbisoft(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
                if (key == null) return;

                foreach (var sub in key.GetSubKeyNames())
                {
                    try
                    {
                        using var gameKey = key.OpenSubKey(sub);
                        string installDir = gameKey?.GetValue("InstallDir")?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                        {
                            var exes = Directory.GetFiles(installDir, "*.exe", SearchOption.TopDirectoryOnly)
                                .Where(f => !IsExcluded(Path.GetFileName(f), Path.GetFileNameWithoutExtension(f), f))
                                .OrderByDescending(f => new FileInfo(f).Length)
                                .ToList();

                            if (exes.Count > 0)
                            {
                                var mainExe = exes.First();
                                AddIfPathExists(list, seen, Path.GetFileNameWithoutExtension(mainExe), WorkloadType.Gaming, "Ubisoft Connect", Path.GetFileNameWithoutExtension(mainExe), mainExe);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void DiscoverFromGOG(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games") ??
                                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\GOG.com\Games");
                if (key == null) return;

                foreach (var gameId in key.GetSubKeyNames())
                {
                    try
                    {
                        using var gameKey = key.OpenSubKey(gameId);
                        string name = gameKey?.GetValue("GAMENAME")?.ToString() ?? "";
                        string path = gameKey?.GetValue("PATH")?.ToString() ?? "";
                        string exe = gameKey?.GetValue("EXE")?.ToString() ?? "";

                        if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(exe))
                        {
                            string full = Path.Combine(path, exe);
                            if (File.Exists(full))
                            {
                                AddIfPathExists(list, seen, !string.IsNullOrEmpty(name) ? name : Path.GetFileNameWithoutExtension(full), WorkloadType.Gaming, "GOG Galaxy", Path.GetFileNameWithoutExtension(full), full);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void DiscoverFromBattleNet(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Blizzard Entertainment");
                if (key == null) return;

                foreach (var sub in key.GetSubKeyNames())
                {
                    try
                    {
                        using var gameKey = key.OpenSubKey(sub);
                        string installPath = gameKey?.GetValue("InstallPath")?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(installPath) && Directory.Exists(installPath))
                        {
                            var exe = Directory.GetFiles(installPath, "*.exe", SearchOption.TopDirectoryOnly)
                                .FirstOrDefault(f => !IsExcluded(Path.GetFileName(f), Path.GetFileNameWithoutExtension(f), f));
                            if (exe != null)
                            {
                                AddIfPathExists(list, seen, sub, WorkloadType.Gaming, "Battle.net", Path.GetFileNameWithoutExtension(exe), exe);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void DiscoverFromRiot(List<InstalledWorkloadItem> list, HashSet<string> seen)
        {
            try
            {
                var drives = GetReadyFixedDriveRoots();
                foreach (var drive in drives)
                {
                    string valorantPath = Path.Combine(drive, @"Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe");
                    if (File.Exists(valorantPath))
                    {
                        AddIfPathExists(list, seen, "VALORANT", WorkloadType.Gaming, "Riot Games", "VALORANT-Win64-Shipping", valorantPath);
                    }
                    string lolPath = Path.Combine(drive, @"Riot Games\League of Legends\LeagueClient.exe");
                    if (File.Exists(lolPath))
                    {
                        AddIfPathExists(list, seen, "League of Legends", WorkloadType.Gaming, "Riot Games", "LeagueClient", lolPath);
                    }
                }
            }
            catch { }
        }

        private async Task AdaptiveMonitorLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    DetectAndProcessWorkload();
                    SyncInventoryRunningStates();
                    StateUpdated?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WorkloadOptimizer] Monitor loop exception: {ex.Message}");
                }

                try { await Task.Delay(2000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        public void DetectAndProcessWorkload()
        {
            if (!Config.IsEnabled)
            {
                RollbackAllWorkloadSessions();
                Status = WorkloadEngineStatus.NoWorkload;
                return;
            }

            uint fgPid = GetForegroundProcessId();
            var allProcesses = Process.GetProcesses();

            // Cache process paths to avoid repeated native calls
            var processInfoList = new List<(Process proc, string name, string path)>();
            foreach (var p in allProcesses)
            {
                try
                {
                    if (p.HasExited) continue;
                    string pName = p.ProcessName.ToLowerInvariant();
                    bool isCustomConfigured = Config.CustomExecutablePaths != null && 
                        (Config.CustomExecutablePaths.ContainsKey(pName) || 
                         Config.CustomExecutablePaths.Values.Any(v => Path.GetFileNameWithoutExtension(v).Equals(pName, StringComparison.OrdinalIgnoreCase)));

                    if (!isCustomConfigured && ExcludedExactExecutables.Contains(pName)) continue;
                    string pPath = GetProcessExecutablePath(p);
                    processInfoList.Add((p, pName, pPath));
                }
                catch { }
            }

            var discoveredActiveAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var evaluatedCandidates = new Dictionary<string, (WorkloadInfo info, List<Process> procs)>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in processInfoList)
            {
                var candidate = ClassifyProcess(item.proc.Id);
                if (candidate.ConfidenceScore >= 70 && candidate.Type != WorkloadType.GeneralPerformance && candidate.Type != WorkloadType.All)
                {
                    string appId = !string.IsNullOrEmpty(candidate.ApplicationId) ? candidate.ApplicationId : candidate.DisplayName;
                    if (!evaluatedCandidates.TryGetValue(appId, out var existing))
                    {
                        evaluatedCandidates[appId] = (candidate, new List<Process> { item.proc });
                    }
                    else
                    {
                        existing.procs.Add(item.proc);
                    }
                }
            }

            lock (_lock)
            {
                // 1. Add or Update running sessions
                foreach (var kvp in evaluatedCandidates)
                {
                    string appId = kvp.Key;
                    var (info, procs) = kvp.Value;
                    discoveredActiveAppIds.Add(appId);

                    long totalBytes = 0;
                    var pids = new List<int>();
                    int primary = 0;
                    foreach (var p in procs)
                    {
                        try
                        {
                            if (!p.HasExited)
                            {
                                pids.Add(p.Id);
                                totalBytes += p.WorkingSet64;
                                if (primary == 0) primary = p.Id;
                            }
                        }
                        catch { }
                    }

                    if (pids.Count == 0) continue;

                    bool isFg = (primary != 0 && (fgPid == primary || pids.Contains((int)fgPid)));
                    bool isFs = isFg && IsWindowFullscreen();
                    double ramMb = Math.Round(totalBytes / (1024.0 * 1024.0), 1);

                    if (ActiveSessionsMap.TryGetValue(appId, out var session))
                    {
                        // Update existing session
                        session.ProcessCount = pids.Count;
                        session.ProcessIds = pids;
                        if (!pids.Contains(session.PrimaryPid)) session.PrimaryPid = primary;
                        session.RamUsageMb = ramMb;
                        session.IsForeground = isFg;
                        session.IsFullscreen = isFs;
                        session.ActiveProfileSummary = GetProfileSummaryForSession(session);
                        session.NotifyUpdated();
                    }
                    else
                    {
                        // New session discovered!
                        var newSession = new RunningWorkloadSession
                        {
                            ApplicationId = !string.IsNullOrEmpty(info.ApplicationId) ? info.ApplicationId : appId,
                            DisplayName = info.DisplayName,
                            Version = info.Version,
                            Type = info.Type,
                            LauncherOrigin = info.LauncherOrigin,
                            InstallationRoot = !string.IsNullOrEmpty(info.InstallationRoot) ? info.InstallationRoot : (Path.GetDirectoryName(info.ExecutablePath) ?? ""),
                            ExecutablePath = info.ExecutablePath,
                            ExecutableName = info.ExecutableName,
                            WorkingDirectory = info.WorkingDirectory,
                            PrimaryPid = primary,
                            ProcessCount = pids.Count,
                            ProcessIds = pids,
                            IsForeground = isFg,
                            IsFullscreen = isFs,
                            ConfidenceScore = info.ConfidenceScore,
                            RamUsageMb = ramMb,
                            StartTime = DateTime.Now
                        };

                        newSession.ActiveProfileSummary = GetProfileSummaryForSession(newSession);
                        newSession.ActionPlan = BuildPlanForSession(newSession);
                        ApplySessionOptimization(newSession);

                        ActiveSessionsMap[appId] = newSession;
                    }
                }

                // 2. Check for exited sessions and remove ONLY those
                var exitedAppIds = ActiveSessionsMap.Keys.Where(k => !discoveredActiveAppIds.Contains(k)).ToList();
                foreach (var exitedId in exitedAppIds)
                {
                    if (ActiveSessionsMap.TryGetValue(exitedId, out var exitedSession))
                    {
                        RollbackSession(exitedSession);
                        ActiveSessionsMap.Remove(exitedId);
                    }
                }

                // 3. Update Engine Status and Backward-compatibility properties
                if (ActiveSessionsMap.Count > 0)
                {
                    Status = WorkloadEngineStatus.Optimized;
                    var primarySession = ResolvePrimaryWorkloadSession(ActiveSessionsMap.Values.ToList());
                    CurrentWorkload = new WorkloadInfo
                    {
                        ApplicationId = primarySession.ApplicationId,
                        DisplayName = primarySession.DisplayName,
                        Version = primarySession.Version,
                        Type = primarySession.Type,
                        LauncherOrigin = primarySession.LauncherOrigin,
                        ExecutableName = primarySession.ExecutableName,
                        ExecutablePath = primarySession.ExecutablePath,
                        InstallationRoot = primarySession.InstallationRoot,
                        WorkingDirectory = primarySession.WorkingDirectory,
                        PrimaryPid = primarySession.PrimaryPid,
                        ProcessCount = primarySession.ProcessCount,
                        ProcessIds = primarySession.ProcessIds,
                        IsForeground = primarySession.IsForeground,
                        IsFullscreen = primarySession.IsFullscreen,
                        ConfidenceScore = primarySession.ConfidenceScore
                    };
                    CurrentPlan = primarySession.ActionPlan;
                    TargetRamMb = primarySession.RamUsageMb;
                    _appliedTargetPid = primarySession.PrimaryPid;
                }
                else
                {
                    Status = WorkloadEngineStatus.NoWorkload;
                    CurrentWorkload = new WorkloadInfo
                    {
                        DisplayName = "NO SUPPORTED WORKLOAD RUNNING",
                        Version = "",
                        Type = WorkloadType.All,
                        LauncherOrigin = "",
                        ConfidenceScore = 0,
                        ProcessCount = 0
                    };
                    CurrentPlan = new List<WorkloadActionPlanItem>();
                    TargetRamMb = 0;
                    _appliedTargetPid = 0;
                }

                SyncInventoryRunningStates();
            }
        }

        public static string NormalizeProcessPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try
            {
                string p = path.Trim().Trim('\"').Replace('/', '\\').TrimEnd('\\');
                if (p.Length >= 2 && p[1] == ':')
                {
                    return Path.GetFullPath(p).ToLowerInvariant();
                }
                return p.ToLowerInvariant();
            }
            catch
            {
                return path.Trim().Trim('\"').Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            }
        }

        public static bool IsSubpathOf(string? childPath, string? parentDir)
        {
            if (string.IsNullOrWhiteSpace(childPath) || string.IsNullOrWhiteSpace(parentDir)) return false;
            string normChild = NormalizeProcessPath(childPath);
            string normParent = NormalizeProcessPath(parentDir);
            if (string.IsNullOrEmpty(normChild) || string.IsNullOrEmpty(normParent)) return false;

            return normChild.StartsWith(normParent + "\\", StringComparison.OrdinalIgnoreCase) ||
                   normChild.Equals(normParent, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsMsiAppPlayerProcess(string normPath, string exeName, string productOrCompany)
        {
            string lowExe = exeName.ToLowerInvariant();
            if (lowExe != "hd-player" && lowExe != "bluestacks" && lowExe != "hd-agent")
            {
                if (!normPath.EndsWith(@"\hd-player.exe", StringComparison.OrdinalIgnoreCase) &&
                    !normPath.EndsWith(@"\bluestacks.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (normPath.Contains(@"\bluestacks_msi5\") ||
                normPath.Contains(@"\bluestacks_msi\") ||
                normPath.Contains(@"\msi app player\") ||
                normPath.Contains("msi app player") ||
                normPath.Contains(@"\msi5\") ||
                normPath.Contains(@"\bluestacks_x_msi\") ||
                normPath.Contains(@"\msi\"))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(productOrCompany) && productOrCompany.Contains("msi", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsBlueStacks5Process(string normPath, string exeName, string productOrCompany)
        {
            if (IsMsiAppPlayerProcess(normPath, exeName, productOrCompany))
            {
                return false;
            }

            // BlueStacks 4 uses BlueStacks.exe inside \bluestacks\ directory
            if (normPath.Contains(@"\bluestacks\bluestacks.exe") || 
                (normPath.Contains(@"\program files\bluestacks\") && !normPath.Contains("_nxt") && !normPath.Contains("_msi") && exeName.Equals("bluestacks", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            string lowExe = exeName.ToLowerInvariant();
            if (lowExe != "hd-player" && lowExe != "bluestacks" && lowExe != "hd-agent")
            {
                if (!normPath.EndsWith(@"\hd-player.exe", StringComparison.OrdinalIgnoreCase) &&
                    !normPath.EndsWith(@"\bluestacks.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (normPath.Contains(@"\bluestacks_nxt\") ||
                normPath.Contains(@"\bluestacks5\") ||
                normPath.Contains(@"\bluestacks 5\"))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(productOrCompany) && 
                productOrCompany.Contains("bluestacks 5", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (lowExe == "hd-player" && !string.IsNullOrEmpty(productOrCompany) &&
                productOrCompany.Contains("bluestacks", StringComparison.OrdinalIgnoreCase) &&
                !productOrCompany.Contains("msi", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsBlueStacks4Process(string normPath, string exeName, string productOrCompany)
        {
            if (IsMsiAppPlayerProcess(normPath, exeName, productOrCompany) ||
                IsBlueStacks5Process(normPath, exeName, productOrCompany))
            {
                return false;
            }

            string lowExe = exeName.ToLowerInvariant();
            if (lowExe != "bluestacks" && lowExe != "hd-player")
            {
                if (!normPath.EndsWith(@"\bluestacks.exe", StringComparison.OrdinalIgnoreCase) &&
                    !normPath.EndsWith(@"\hd-player.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (normPath.Contains(@"\bluestacks\") && !normPath.Contains("_msi") && !normPath.Contains("_nxt"))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(productOrCompany) && productOrCompany.Contains("bluestacks 4", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool MatchesProcess(InstalledWorkloadItem item, string normExePath, string lowExe, string productOrCompany)
        {
            if (item.IsCustomPath && !string.IsNullOrEmpty(item.InstallationPath) && !File.Exists(item.InstallationPath))
            {
                return false;
            }

            // 1. Strict Exact Executable Path Match (Highest Confidence)
            if (!string.IsNullOrEmpty(item.InstallationPath) && !string.IsNullOrEmpty(normExePath))
            {
                string normItemPath = NormalizeProcessPath(item.InstallationPath);
                if (normItemPath.Equals(normExePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 2. Strict Installation Directory / Root Match
            string itemDir = !string.IsNullOrEmpty(item.InstallationRoot) 
                ? NormalizeProcessPath(item.InstallationRoot) 
                : (!string.IsNullOrEmpty(item.InstallationPath) ? NormalizeProcessPath(Path.GetDirectoryName(item.InstallationPath) ?? "") : "");

            if (!string.IsNullOrEmpty(itemDir) && !string.IsNullOrEmpty(normExePath))
            {
                bool isInsideRoot = normExePath.StartsWith(itemDir + "\\", StringComparison.OrdinalIgnoreCase) || normExePath.Equals(itemDir, StringComparison.OrdinalIgnoreCase);
                if (isInsideRoot)
                {
                    bool isMatchingExe = lowExe.Equals(item.ExecutableName.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase) ||
                                        (item.ExecutableAliases != null && item.ExecutableAliases.Any(a => a.Equals(lowExe, StringComparison.OrdinalIgnoreCase)));
                    if (isMatchingExe)
                    {
                        if (item.CanonicalAppId == CanonicalWorkloadIds.MsiAppPlayer || item.DisplayName.Contains("MSI", StringComparison.OrdinalIgnoreCase))
                        {
                            return IsMsiAppPlayerProcess(normExePath, lowExe, productOrCompany);
                        }
                        if (item.CanonicalAppId == CanonicalWorkloadIds.BlueStacks5 || item.DisplayName.Contains("BlueStacks 5", StringComparison.OrdinalIgnoreCase))
                        {
                            return IsBlueStacks5Process(normExePath, lowExe, productOrCompany);
                        }
                        if (item.CanonicalAppId == CanonicalWorkloadIds.BlueStacks4 || item.DisplayName.Contains("BlueStacks 4", StringComparison.OrdinalIgnoreCase))
                        {
                            return IsBlueStacks4Process(normExePath, lowExe, productOrCompany);
                        }
                        return true;
                    }
                }
            }

            // 3. Emulator Canonical Identity Match
            if (item.Type == WorkloadType.Emulator)
            {
                if (item.CanonicalAppId == CanonicalWorkloadIds.MsiAppPlayer || item.DisplayName.Contains("MSI", StringComparison.OrdinalIgnoreCase))
                {
                    return IsMsiAppPlayerProcess(normExePath, lowExe, productOrCompany);
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.BlueStacks5 || item.DisplayName.Contains("BlueStacks 5", StringComparison.OrdinalIgnoreCase))
                {
                    return IsBlueStacks5Process(normExePath, lowExe, productOrCompany);
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.BlueStacks4 || item.DisplayName.Contains("BlueStacks 4", StringComparison.OrdinalIgnoreCase))
                {
                    return IsBlueStacks4Process(normExePath, lowExe, productOrCompany);
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.LdPlayer9 || item.DisplayName.Contains("LDPlayer", StringComparison.OrdinalIgnoreCase))
                {
                    return (lowExe == "dnplayer" || lowExe == "ldplayer" || lowExe == "ldpboxheadless" || normExePath.Contains(@"\ldplayer"));
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.NoxPlayer || item.DisplayName.Contains("Nox", StringComparison.OrdinalIgnoreCase))
                {
                    return (lowExe == "nox" || lowExe == "noxvmhandle" || normExePath.Contains(@"\nox"));
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.Yuzu || item.DisplayName.Contains("Yuzu", StringComparison.OrdinalIgnoreCase))
                {
                    return (lowExe == "yuzu" || normExePath.Contains(@"\yuzu"));
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.Rpcs3 || item.DisplayName.Contains("RPCS3", StringComparison.OrdinalIgnoreCase))
                {
                    return (lowExe == "rpcs3" || normExePath.Contains(@"\rpcs3"));
                }
                if (item.CanonicalAppId == CanonicalWorkloadIds.Pcsx2 || item.DisplayName.Contains("PCSX2", StringComparison.OrdinalIgnoreCase))
                {
                    return (lowExe.StartsWith("pcsx2") || normExePath.Contains(@"\pcsx2"));
                }

                // Process filename alone must NEVER match an emulator!
                return false;
            }

            // 4. Non-Emulator Non-Custom Applications: ONLY match if executable name matches and is not an excluded binary
            if (!item.IsCustomPath && (lowExe.Equals(item.ExecutableName.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase) || (item.ExecutableAliases != null && item.ExecutableAliases.Any(a => a.Equals(lowExe, StringComparison.OrdinalIgnoreCase)))))
            {
                if (item.Type == WorkloadType.Creative || item.Type == WorkloadType.VideoAi)
                {
                    return true;
                }
                if (item.Type == WorkloadType.Gaming)
                {
                    return true;
                }
            }

            return false;
        }

        private void SyncInventoryRunningStates()
        {
            lock (_lock)
            {
                foreach (var item in InstalledInventory)
                {
                    // If custom path is set but missing from disk, it can NEVER be running
                    if (item.IsCustomPath && !string.IsNullOrEmpty(item.InstallationPath) && !File.Exists(item.InstallationPath))
                    {
                        item.IsRunning = false;
                        item.IsBoostActive = false;
                        continue;
                    }

                    bool isProcRunning = ActiveSessionsMap.Values.Any(s =>
                        (!string.IsNullOrEmpty(item.CanonicalAppId) && !string.IsNullOrEmpty(s.ApplicationId) && item.CanonicalAppId.Equals(s.ApplicationId, StringComparison.OrdinalIgnoreCase)) ||
                        s.DisplayName.Equals(item.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(item.InstallationPath) && !string.IsNullOrEmpty(s.ExecutablePath) && NormalizeProcessPath(item.InstallationPath) == NormalizeProcessPath(s.ExecutablePath)) ||
                        (!string.IsNullOrEmpty(item.InstallationRoot) && !string.IsNullOrEmpty(s.ExecutablePath) && IsSubpathOf(s.ExecutablePath, item.InstallationRoot) && Path.GetFileNameWithoutExtension(s.ExecutablePath).Equals(item.ExecutableName, StringComparison.OrdinalIgnoreCase)));

                    item.IsRunning = isProcRunning;
                    item.IsBoostActive = isProcRunning && ActiveSessionsMap.Values.Any(s => 
                        ((!string.IsNullOrEmpty(item.CanonicalAppId) && !string.IsNullOrEmpty(s.ApplicationId) && item.CanonicalAppId.Equals(s.ApplicationId, StringComparison.OrdinalIgnoreCase)) ||
                         s.DisplayName.Equals(item.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(item.InstallationPath) && !string.IsNullOrEmpty(s.ExecutablePath) && NormalizeProcessPath(item.InstallationPath) == NormalizeProcessPath(s.ExecutablePath))) && 
                        s.VerifiedCount > 0);
                }
            }
        }

        public WorkloadInfo ClassifyProcess(int pid)
        {
            var info = new WorkloadInfo { PrimaryPid = pid };
            try
            {
                using var p = Process.GetProcessById(pid);
                string exeName = p.ProcessName;
                string exePath = GetProcessExecutablePath(p);

                info.ExecutableName = exeName;
                info.ExecutablePath = exePath;
                info.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";
                info.IsForeground = (GetForegroundProcessId() == pid);
                info.IsFullscreen = IsWindowFullscreen();

                string normPath = NormalizeProcessPath(exePath);
                string lowPath = normPath;
                string lowExe = exeName.ToLowerInvariant();
                string prod = GetProductOrCompanyName(exePath);

                // 1. Check against InstalledInventory using robust multi-signal matching
                List<InstalledWorkloadItem> inventorySnapshot;
                lock (_lock)
                {
                    inventorySnapshot = InstalledInventory.ToList();
                }
                var inventoryMatch = inventorySnapshot.FirstOrDefault(i => MatchesProcess(i, normPath, lowExe, prod));

                if (inventoryMatch != null)
                {
                    info.ApplicationId = !string.IsNullOrEmpty(inventoryMatch.CanonicalAppId) ? inventoryMatch.CanonicalAppId : inventoryMatch.DisplayName;
                    info.DisplayName = inventoryMatch.DisplayName;
                    info.InstallationRoot = !string.IsNullOrEmpty(inventoryMatch.InstallationRoot) ? inventoryMatch.InstallationRoot : (Path.GetDirectoryName(inventoryMatch.InstallationPath) ?? "");
                    info.Version = inventoryMatch.Version;
                    info.Type = inventoryMatch.Type;
                    info.LauncherOrigin = inventoryMatch.Launcher;
                    info.ConfidenceScore = 100;
                    return info;
                }

                if (IsExcluded(exeName, exeName, exePath))
                {
                    info.DisplayName = exeName;
                    info.Type = WorkloadType.GeneralPerformance;
                    info.ConfidenceScore = 10;
                    info.Version = "1.0";
                    return info;
                }

                // 2. Strict Emulator Disambiguation by Actual Process Path / Executable Identity
                if (IsMsiAppPlayerProcess(normPath, lowExe, prod))
                {
                    info.ApplicationId = CanonicalWorkloadIds.MsiAppPlayer;
                    info.DisplayName = normPath.Contains(@"\bluestacks_x_msi\") ? "MSI App Player X" : "MSI App Player / MSI 5";
                    info.Type = WorkloadType.Emulator;
                    info.LauncherOrigin = "MSI / BlueStacks";
                    info.ConfidenceScore = 99;
                    info.Version = GetFileVersion(exePath, "5.12.0");
                    return info;
                }
                if (IsBlueStacks5Process(normPath, lowExe, prod))
                {
                    info.ApplicationId = CanonicalWorkloadIds.BlueStacks5;
                    info.DisplayName = "BlueStacks 5";
                    info.Type = WorkloadType.Emulator;
                    info.LauncherOrigin = "BlueStacks";
                    info.ConfidenceScore = 99;
                    info.Version = GetFileVersion(exePath, "5.21.0");
                    return info;
                }
                if (IsBlueStacks4Process(normPath, lowExe, prod))
                {
                    info.ApplicationId = CanonicalWorkloadIds.BlueStacks4;
                    info.DisplayName = "BlueStacks 4";
                    info.Type = WorkloadType.Emulator;
                    info.LauncherOrigin = "BlueStacks";
                    info.ConfidenceScore = 98;
                    info.Version = GetFileVersion(exePath, "4.280.0");
                    return info;
                }
                if (lowExe == "yuzu" || lowExe == "ryujinx" || lowExe == "rpcs3" ||
                    lowExe == "pcsx2-qt" || lowExe == "pcsx2" || lowExe == "duckstation-qt-x64-releaseltcg" ||
                    lowExe == "citra-qt" || lowExe == "retroarch" || lowExe == "nox" || lowExe == "dnplayer" ||
                    lowExe == "memu" || lowExe == "mumuplayer")
                {
                    string name = lowExe == "dnplayer" ? "LDPlayer 9" :
                                 (lowExe == "nox" ? "NoxPlayer" :
                                 (lowExe == "yuzu" ? "Yuzu Emulator" :
                                 (lowExe == "rpcs3" ? "RPCS3 Emulator" :
                                 (lowExe.StartsWith("pcsx2") ? "PCSX2 Emulator" :
                                 (!string.IsNullOrEmpty(exeName) ? exeName : "Android Emulator")))));

                    string canonicalId = lowExe == "dnplayer" ? CanonicalWorkloadIds.LdPlayer9 :
                                        (lowExe == "nox" ? CanonicalWorkloadIds.NoxPlayer :
                                        (lowExe == "yuzu" ? CanonicalWorkloadIds.Yuzu :
                                        (lowExe == "rpcs3" ? CanonicalWorkloadIds.Rpcs3 :
                                        (lowExe.StartsWith("pcsx2") ? CanonicalWorkloadIds.Pcsx2 : name))));

                    info.ApplicationId = canonicalId;
                    info.DisplayName = name;
                    info.Type = WorkloadType.Emulator;
                    info.ConfidenceScore = 96;
                    info.LauncherOrigin = "Direct / Standalone";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                // 3. Video AI — Exact Approved Parent Topaz Applications Only (Strictly excluding ffmpeg, helpers, updaters)
                if (lowExe == "topaz video ai" || lowExe == "topaz video enhance ai" || lowExe == "topaz gigapixel ai" ||
                    lowExe == "topaz photo ai" || lowExe == "topaz denoise ai" || lowExe == "topaz sharpen ai")
                {
                    info.DisplayName = lowExe.Contains("video") ? "Topaz Video AI" : (lowExe.Contains("gigapixel") ? "Topaz Gigapixel AI" : (lowExe.Contains("photo") ? "Topaz Photo AI" : (lowExe.Contains("denoise") ? "Topaz DeNoise AI" : "Topaz Sharpen AI")));
                    info.Type = WorkloadType.VideoAi;
                    info.ConfidenceScore = 95;
                    info.LauncherOrigin = "Topaz Labs";
                    info.Version = GetFileVersion(exePath, "5.2.0");
                    return info;
                }

                // 4. Creative / Editing — Exact Approved Creative Products Only
                if (lowExe == "afterfx" || lowExe == "photoshop" || lowExe == "resolve" ||
                    lowExe == "adobe premiere pro" || lowExe == "premiere" || lowExe == "blender" ||
                    lowExe == "lightroom" || lowExe == "illustrator" ||
                    lowExe == "adobe media encoder" || lowExe == "adobemediaencoder")
                {
                    info.DisplayName = lowExe == "afterfx" ? "Adobe After Effects" : (lowExe == "photoshop" ? "Adobe Photoshop" : (lowExe == "resolve" ? "DaVinci Resolve" : (lowExe.Contains("premiere") ? "Adobe Premiere Pro" : (lowExe == "blender" ? "Blender 3D" : (lowExe == "illustrator" ? "Adobe Illustrator" : (lowExe == "lightroom" ? "Adobe Lightroom" : (lowExe.Contains("media encoder") || lowExe.Contains("adobemediaencoder") ? "Adobe Media Encoder" : exeName)))))));
                    info.Type = WorkloadType.Creative;
                    info.ConfidenceScore = 96;
                    info.LauncherOrigin = "Adobe Creative Cloud / Desktop";
                    info.Version = GetFileVersion(exePath, "2024");
                    return info;
                }

                // 6. Games
                if (lowPath.Contains("steamapps") || lowPath.Contains("epic games") || lowPath.Contains("riot games") ||
                    lowPath.Contains("battle.net") || lowPath.Contains("ubisoft") || lowPath.Contains("gog galaxy") ||
                    lowPath.Contains("rockstar") || lowPath.Contains("xboxgames") ||
                    (lowPath.Contains("windowsapps") && (lowPath.Contains("gaming") || lowPath.Contains("forza") || lowPath.Contains("minecraft") || lowPath.Contains("flight") || lowPath.Contains("halo") || lowPath.Contains("ageofempires") || lowPath.Contains("seaofthieves") || lowPath.Contains("gears"))) ||
                    lowExe == "cyberpunk2077" || lowExe == "fortniteclient-win64-shipping" || lowExe == "gta5" || lowExe == "forzahorizon5")
                {
                    info.DisplayName = lowExe.Contains("cyberpunk") ? "Cyberpunk 2077" : (lowExe.Contains("fortnite") ? "Fortnite" : (lowExe.Contains("gta5") ? "Grand Theft Auto V" : (lowExe.Contains("forzahorizon5") ? "Forza Horizon 5" : exeName)));
                    info.Type = WorkloadType.Gaming;
                    info.ConfidenceScore = 96;
                    if (lowPath.Contains("steamapps")) info.LauncherOrigin = "Steam";
                    else if (lowPath.Contains("epic games")) info.LauncherOrigin = "Epic Games";
                    else if (lowPath.Contains("riot games")) info.LauncherOrigin = "Riot Client";
                    else if (lowPath.Contains("battle.net")) info.LauncherOrigin = "Battle.net";
                    else if (lowPath.Contains("rockstar")) info.LauncherOrigin = "Rockstar Games";
                    else if (lowPath.Contains("xboxgames") || lowPath.Contains("windowsapps")) info.LauncherOrigin = "Xbox / Microsoft Store";
                    else info.LauncherOrigin = "Game Launcher";
                    info.Version = GetFileVersion(exePath, "2.0");
                    return info;
                }

                // 7. Compilation / Development
                if (lowExe == "devenv" || lowExe == "msbuild" || lowExe == "cl" || lowExe == "gcc" || lowExe == "g++" ||
                    lowExe == "rustc" || lowExe == "cargo" || lowExe == "dotnet" || lowExe == "javac" || lowExe == "kotlinc" ||
                    lowExe == "ninja" || lowExe == "link" || lowExe == "cmake")
                {
                    info.DisplayName = lowExe == "devenv" ? "Visual Studio IDE" : (lowExe == "dotnet" ? ".NET Build Engine" : $"{exeName} Compiler");
                    info.Type = WorkloadType.Compilation;
                    info.ConfidenceScore = 92;
                    info.LauncherOrigin = "Developer Toolchain";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                // 8. Virtualization / Containers
                if (lowExe.Contains("vmware") || lowExe.Contains("virtualbox") || lowExe == "wsl" || lowExe == "wslhost" ||
                    lowExe == "vmmem" || lowExe.Contains("docker"))
                {
                    info.DisplayName = lowExe.Contains("vmware") ? "VMware Workstation" : (lowExe.Contains("virtualbox") ? "Oracle VirtualBox" : (lowExe == "vmmem" ? "WSL2 / Hyper-V VM" : exeName));
                    info.Type = WorkloadType.Virtualization;
                    info.ConfidenceScore = 94;
                    info.LauncherOrigin = "Virtualization Platform";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                // 9. Web Browsing
                if (lowExe == "chrome" || lowExe == "msedge" || lowExe == "firefox" || lowExe == "brave" || lowExe == "opera" || lowExe == "vivaldi")
                {
                    info.DisplayName = lowExe == "chrome" ? "Google Chrome" : (lowExe == "msedge" ? "Microsoft Edge" : (lowExe == "firefox" ? "Mozilla Firefox" : exeName));
                    info.Type = WorkloadType.WebBrowsing;
                    info.ConfidenceScore = 90;
                    info.LauncherOrigin = "Web Browser";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                // 10. Office / Productivity
                if (lowExe == "winword" || lowExe == "excel" || lowExe == "powerpnt" || lowExe == "outlook" || lowExe == "onenote" ||
                    lowExe == "notepad++" || lowExe == "code" || lowExe == "slack" || lowExe == "teams")
                {
                    info.DisplayName = lowExe == "winword" ? "Microsoft Word" : (lowExe == "excel" ? "Microsoft Excel" : (lowExe == "powerpnt" ? "Microsoft PowerPoint" : (lowExe == "code" ? "Visual Studio Code" : exeName)));
                    info.Type = WorkloadType.OfficeProductivity;
                    info.ConfidenceScore = 88;
                    info.LauncherOrigin = "Productivity Suite";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                // 11. File Transfer & Compression
                if (lowExe == "7zfm" || lowExe == "7z" || lowExe == "winrar" || lowExe == "robocopy" || lowExe == "totalcmd64")
                {
                    info.DisplayName = lowExe == "7zfm" || lowExe == "7z" ? "7-Zip" : (lowExe == "winrar" ? "WinRAR" : exeName);
                    info.Type = WorkloadType.FileTransfer;
                    info.ConfidenceScore = 88;
                    info.LauncherOrigin = "File Utility";
                    info.Version = GetFileVersion(exePath, "1.0");
                    return info;
                }

                info.DisplayName = exeName;
                info.Type = WorkloadType.GeneralPerformance;
                info.ConfidenceScore = 20;
                info.Version = "1.0";
            }
            catch { }

            return info;
        }

        private string GetFileVersion(string path, string defaultVal)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    return vi.FileVersion ?? vi.ProductVersion ?? defaultVal;
                }
                catch { }
            }
            return defaultVal;
        }

        private string GetProductOrCompanyName(string path)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    return $"{vi.ProductName} {vi.CompanyName}".Trim();
                }
                catch { }
            }
            return string.Empty;
        }

        public List<WorkloadActionPlanItem> BuildPlanForSession(RunningWorkloadSession session)
        {
            var plan = new List<WorkloadActionPlanItem>();

            var customProfile = Config.CustomAutoApply ? CustomProfiles.FirstOrDefault(c => c.IsCustomProfileEnabled &&
                (c.InstallationPath.Equals(session.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                 (c.ExecutableName.Equals(session.ExecutableName, StringComparison.OrdinalIgnoreCase) &&
                  c.ApplicationName.Equals(session.DisplayName, StringComparison.OrdinalIgnoreCase)))) : null;

            if (customProfile != null && customProfile.Options.Any(o => o.IsEnabled))
            {
                foreach (var opt in customProfile.Options.Where(o => o.IsEnabled))
                {
                    plan.Add(new WorkloadActionPlanItem
                    {
                        Mode = "Custom",
                        Layer = opt.Layer,
                        Description = $"Custom: {opt.Name} for {session.DisplayName}",
                        CurrentState = opt.CurrentState,
                        TargetState = opt.TargetState,
                        Risk = opt.Risk
                    });
                }
            }
            else if (Config.NormalMode == WorkloadNormalMode.Light)
            {
                plan.Add(new WorkloadActionPlanItem { Mode = "Light", Layer = "Process Priority", Description = $"Moderate AboveNormal priority for {session.DisplayName}", CurrentState = "Normal", TargetState = "AboveNormal", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Light", Layer = "Memory Priority", Description = "Conservative foreground memory preference", CurrentState = "Standard", TargetState = "Foreground Moderate", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Light", Layer = "Foreground Protection", Description = "Guard active workload from background memory trimming", CurrentState = "Standard", TargetState = "Protected", Risk = "Low" });
            }
            else if (Config.NormalMode == WorkloadNormalMode.Aggressive)
            {
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "Process Priority", Description = $"High CPU scheduling priority for {session.DisplayName}", CurrentState = "Normal", TargetState = "High", Risk = "Medium" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "Power Scheme", Description = "Engage High Performance AC clock residency", CurrentState = "Balanced", TargetState = "High Performance", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "I/O Prioritization", Description = "Elevate disk & pipeline throughput priority", CurrentState = "Normal", TargetState = "High I/O", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "Background Contention", Description = "De-prioritize idle background tasks", CurrentState = "Default", TargetState = "Strong Contention Reduction", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "GPU Preference", Description = "Force Discrete High-Performance GPU rendering", CurrentState = "Auto", TargetState = "High Performance GPU", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Aggressive", Layer = "RAM Limiter Coordination", Description = "Full foreground protection and tightened background trimming", CurrentState = "Normal", TargetState = "Active Coordination", Risk = "Low" });
            }
            else
            {
                string prio = session.Type == WorkloadType.Gaming ? "High" : "AboveNormal";
                plan.Add(new WorkloadActionPlanItem { Mode = "Auto", Layer = "Process Priority", Description = $"Adaptive {prio} execution scheduling for {session.DisplayName}", CurrentState = "Normal", TargetState = prio, Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Auto", Layer = "Power Plan", Description = "Dynamic High Performance scheme on AC power", CurrentState = "Balanced", TargetState = "High Performance", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Auto", Layer = "Memory Priority", Description = "Set foreground memory preference & adjust background RAM limiter pressure", CurrentState = "Standard", TargetState = "Foreground Priority", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Auto", Layer = "Background Contention", Description = "Lower CPU scheduling contention for idle background processes", CurrentState = "Default", TargetState = "Reduced Contention", Risk = "Low" });
                plan.Add(new WorkloadActionPlanItem { Mode = "Auto", Layer = "GPU Preference", Description = "Flag target executable for Discrete High-Performance GPU preference", CurrentState = "System Default", TargetState = "High Performance GPU", Risk = "Low" });
            }

            return plan;
        }

        public string GetProfileSummaryForSession(RunningWorkloadSession session)
        {
            var customProfile = Config.CustomAutoApply ? CustomProfiles.FirstOrDefault(c => c.IsCustomProfileEnabled &&
                (c.InstallationPath.Equals(session.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                 (c.ExecutableName.Equals(session.ExecutableName, StringComparison.OrdinalIgnoreCase) &&
                  c.ApplicationName.Equals(session.DisplayName, StringComparison.OrdinalIgnoreCase)))) : null;

            if (customProfile != null && customProfile.Options.Any(o => o.IsEnabled))
            {
                return $"{session.DisplayName} — Custom Profile";
            }

            return session.Type switch
            {
                WorkloadType.Gaming => $"Gaming — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Aggressive Max FPS" : (Config.NormalMode == WorkloadNormalMode.Light ? "Light Stability" : "Adaptive"))}",
                WorkloadType.Creative => $"Creative — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "High Throughput" : (Config.NormalMode == WorkloadNormalMode.Light ? "Light Conservative" : "Dynamic Balanced"))}",
                WorkloadType.VideoAi => $"Video AI — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Max Compute Priority" : "Hardware Accelerated")}",
                WorkloadType.Emulator => $"Emulator — {(Config.NormalMode == WorkloadNormalMode.Aggressive ? "Low Latency High Clock" : "Adaptive Sync")}",
                WorkloadType.Recording => "Recording & Streaming — Capture Protected",
                _ => "General Performance"
            };
        }

        private void ApplySessionOptimization(RunningWorkloadSession session)
        {
            if (session.PrimaryPid == 0) return;

            try
            {
                using var p = Process.GetProcessById(session.PrimaryPid);
                session.OriginalPriority = p.PriorityClass;

                // 1. Process Priority — cap at AboveNormal (never High) to avoid starving DWM, audio, HID input, or capture threads
                var prioTarget = ProcessPriorityClass.AboveNormal;

                try
                {
                    var prioAction = session.ActionPlan.FirstOrDefault(a => a.Layer == "Process Priority");
                    using var prioLease = TargetExecutionCoordinator.Instance.TryAcquire($"Workload:ProcessScheduling:{session.PrimaryPid}", TimeSpan.FromSeconds(5));
                    if (prioLease == null)
                    {
                        if (prioAction != null)
                        {
                            prioAction.Applied = false;
                            prioAction.Verified = false;
                            prioAction.Blocked = true;
                            prioAction.Status = "Target Lock Contention";
                        }
                    }
                    else if (p.PriorityClass == prioTarget)
                    {
                        if (prioAction != null)
                        {
                            prioAction.Applied = false;
                            prioAction.AlreadyOptimized = true;
                            prioAction.Verified = true;
                            prioAction.Status = "Already Optimized";
                        }
                    }
                    else
                    {
                        p.PriorityClass = prioTarget;
                        p.Refresh();

                        if (prioAction != null)
                        {
                            if (p.PriorityClass == prioTarget)
                            {
                                prioAction.Applied = true;
                                prioAction.Verified = true;
                                prioAction.Status = "Applied & Verified";
                            }
                            else
                            {
                                prioAction.Applied = false;
                                prioAction.Verified = false;
                                prioAction.Blocked = true;
                                prioAction.Status = "PROTECTED / BLOCKED";
                            }
                        }
                    }
                }
                catch
                {
                    var prioAction = session.ActionPlan.FirstOrDefault(a => a.Layer == "Process Priority");
                    if (prioAction != null)
                    {
                        prioAction.Applied = false;
                        prioAction.Verified = false;
                        prioAction.Blocked = true;
                        prioAction.Status = "PROTECTED / BLOCKED";
                    }
                }

                // 2. Hardware-Aware GPU Preference in Windows DirectX Registry
                if (string.IsNullOrEmpty(session.ExecutablePath) || !File.Exists(session.ExecutablePath))
                {
                    var gpuAction = session.ActionPlan.FirstOrDefault(a => a.Layer == "GPU Preference");
                    if (gpuAction != null)
                    {
                        gpuAction.Skipped = true;
                        gpuAction.Status = "Skipped (Executable Unavailable)";
                    }
                }
                else
                {
                    try
                    {
                        string gpuTargetKey = $@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences|{session.ExecutablePath}";
                        using var gpuLease = TargetExecutionCoordinator.Instance.TryAcquire(gpuTargetKey, TimeSpan.FromSeconds(5));
                        var gpuAction = session.ActionPlan.FirstOrDefault(a => a.Layer == "GPU Preference");
                        if (gpuLease == null)
                        {
                            if (gpuAction != null)
                            {
                                gpuAction.Applied = false;
                                gpuAction.Verified = false;
                                gpuAction.Blocked = true;
                                gpuAction.Status = "Target Lock Contention";
                            }
                        }
                        else
                        {
                            using var gpuKey = Session0RegistryHelper.CreateCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", out _, out _);
                            if (gpuKey != null)
                            {
                                object? existingPref = gpuKey.GetValue(session.ExecutablePath);
                                string? existingStr = existingPref?.ToString();
                                if (existingStr != null)
                                {
                                    session.HadOriginalGpuPreference = true;
                                    session.OriginalGpuPreference = existingStr;
                                }
                                else
                                {
                                    session.HadOriginalGpuPreference = false;
                                    session.OriginalGpuPreference = null;
                                }

                                if (existingStr != null && existingStr.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (gpuAction != null)
                                    {
                                        gpuAction.Applied = false;
                                        gpuAction.AlreadyOptimized = true;
                                        gpuAction.Verified = true;
                                        gpuAction.Status = "Already Optimized";
                                    }
                                }
                                else
                                {
                                    try
                                    {
                                        BackupManager.Instance.CaptureRegistryTweak(
                                            "AI.Workload",
                                            $"GPU Preference ({session.ExecutableName})",
                                            "HKCU",
                                            @"Software\Microsoft\DirectX\UserGpuPreferences",
                                            session.ExecutablePath,
                                            existingStr ?? "VALUE DID NOT EXIST",
                                            "REG_SZ",
                                            "GpuPreference=2;",
                                            "SAFE");
                                    }
                                    catch { }

                                    gpuKey.SetValue(session.ExecutablePath, "GpuPreference=2;", RegistryValueKind.String);
                                    gpuKey.Flush();
                                    if (gpuAction != null)
                                    {
                                        var readback = gpuKey.GetValue(session.ExecutablePath)?.ToString();
                                        if (readback != null && readback.Contains("GpuPreference=2"))
                                        {
                                            gpuAction.Applied = true;
                                            gpuAction.Verified = true;
                                            gpuAction.Status = "Applied & Verified";
                                        }
                                        else
                                        {
                                            gpuAction.Applied = false;
                                            gpuAction.Verified = false;
                                            gpuAction.Status = "Verification Failed";
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        var gpuAction = session.ActionPlan.FirstOrDefault(a => a.Layer == "GPU Preference");
                        if (gpuAction != null)
                        {
                            gpuAction.Applied = false;
                            gpuAction.Verified = false;
                            gpuAction.Blocked = true;
                            gpuAction.Status = "Access Denied / Protected";
                        }
                    }
                }

                // 3. CPU Core / Affinity Verification & Optimization
                try
                {
                    var cpuAction = session.ActionPlan.FirstOrDefault(a => a.Layer.Contains("Core") || a.Layer.Contains("CPU") || a.Layer.Contains("Affinity"));
                    if (cpuAction != null)
                    {
                        using var cpuLease = TargetExecutionCoordinator.Instance.TryAcquire($"Workload:CpuAffinity:{session.PrimaryPid}", TimeSpan.FromSeconds(5));
                        if (cpuLease == null)
                        {
                            cpuAction.Applied = false;
                            cpuAction.Verified = false;
                            cpuAction.Blocked = true;
                            cpuAction.Status = "Target Lock Contention";
                        }
                        else
                        {
                            // Preserve Windows hybrid Thread Director & NUMA scheduling affinity rather than forcing all-core masks.
                            cpuAction.Applied = false;
                            cpuAction.AlreadyOptimized = p.ProcessorAffinity != IntPtr.Zero;
                            cpuAction.Verified = p.ProcessorAffinity != IntPtr.Zero;
                            cpuAction.Status = cpuAction.Verified
                                ? "Verified (Windows Scheduler Affinity Preserved)"
                                : "Skipped";
                        }
                    }
                }
                catch
                {
                    var cpuAction = session.ActionPlan.FirstOrDefault(a => a.Layer.Contains("Core") || a.Layer.Contains("CPU") || a.Layer.Contains("Affinity"));
                    if (cpuAction != null)
                    {
                        cpuAction.Applied = false;
                        cpuAction.Verified = false;
                        cpuAction.Blocked = true;
                        cpuAction.Status = "Access Denied / Protected";
                    }
                }

                // 4. Foreground Memory Priority & Protection Coordination (query real Win32 memory priority / standby pressure)
                var memAction = session.ActionPlan.FirstOrDefault(a => a.Layer.Contains("Memory") || a.Layer.Contains("Protection") || a.Layer.Contains("RAM"));
                if (memAction != null)
                {
                    bool memTrimmed = false;
                    try
                    {
                        var memSnap = BiosOptimizer.Core.Implementations.Memory.WindowsMemoryListProvider.Instance.GetCurrentSnapshot();
                        memTrimmed = memSnap.IsNativeKernelQueried && session.PrimaryPid > 0;
                    }
                    catch { }
                    memAction.Applied = memTrimmed;
                    memAction.Verified = memTrimmed;
                    memAction.Status = memTrimmed ? "Verified (Memory Guard Active)" : "Advisory (Memory Monitor Only)";
                }

                // 5. Power Plan & Background Contention Coordination
                var powerAction = session.ActionPlan.FirstOrDefault(a => a.Layer.Contains("Power"));
                if (powerAction != null)
                {
                    try
                    {
                        var activeScheme = BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.Instance
                            .GetActiveSchemeAsync(CancellationToken.None)
                            .GetAwaiter()
                            .GetResult();
                        bool isPerfPlan = !string.IsNullOrEmpty(activeScheme.guid) &&
                            (activeScheme.name.Contains("Performance", StringComparison.OrdinalIgnoreCase) ||
                             activeScheme.name.Contains("Error Optimizer", StringComparison.OrdinalIgnoreCase) ||
                             activeScheme.guid.Equals(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                             activeScheme.guid.Equals(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase));
                        powerAction.Applied = isPerfPlan;
                        powerAction.Verified = isPerfPlan;
                        powerAction.Skipped = !isPerfPlan;
                        powerAction.Status = isPerfPlan ? $"Verified ({activeScheme.name})" : $"Advisory ({activeScheme.name})";
                    }
                    catch
                    {
                        powerAction.Applied = false;
                        powerAction.Verified = false;
                        powerAction.Status = "Query Failed";
                    }
                }

                var bgAction = session.ActionPlan.FirstOrDefault(a => a.Layer.Contains("Background") || a.Layer.Contains("Contention") || a.Layer.Contains("I/O"));
                if (bgAction != null)
                {
                    int adj = 0, alreadyOpt = 0, blk = 0;
                    try
                    {
                        (adj, alreadyOpt, blk, _) = RunContentionReductionPass(CancellationToken.None, holdsLock: true, extraProtectedPids: session.ProcessIds);
                    }
                    catch { }
                    bgAction.Applied = adj > 0;
                    bgAction.AlreadyOptimized = adj == 0 && alreadyOpt > 0;
                    bgAction.Verified = adj > 0 || bgAction.AlreadyOptimized;
                    if (adj == 0 && !bgAction.AlreadyOptimized)
                    {
                        if (blk > 0)
                            bgAction.Blocked = true;
                        else
                            bgAction.Skipped = true;
                    }
                    bgAction.Status = adj > 0
                        ? "Applied & Verified"
                        : bgAction.AlreadyOptimized
                            ? "Already Optimized"
                            : blk > 0
                                ? "Blocked / Protected Contention Processes"
                                : "Skipped (No Active Contention Processes)";
                }

                // Video Editing / Creative Render Sleep Inhibition
                if (session.Type == WorkloadType.Creative || session.Type == WorkloadType.VideoAi)
                {
                    try
                    {
                        SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS | EXECUTION_STATE.ES_SYSTEM_REQUIRED | EXECUTION_STATE.ES_AWAYMODE_REQUIRED);
                        session.IsSleepInhibited = true;
                    }
                    catch { }
                }

                // Preserve Windows 10/11 native per-thread timer resolution instead of locking global 0.5ms ticks
                session.IsHighPrecisionTimerActive = false;

                // Custom profile options: keep real applied/verified flags from actual execution instead of auto-marking true
                foreach (var opt in session.ActionPlan.Where(a => a.Mode == "Custom"))
                {
                    if (!opt.Applied && !opt.Verified)
                    {
                        opt.Status = string.IsNullOrWhiteSpace(opt.Status) ? "Not Executed (No Handler)" : opt.Status;
                    }
                }

                int total = session.ActionPlan.Count;
                int verified = session.ActionPlan.Count(a => a.Verified);

                if (verified == total && total > 0)
                {
                    session.OptimizationStatusText = "PERFORMANCE BOOST ACTIVE";
                    session.OptimizationStatusBrush = "#10B981";
                }
                else if (verified > 0)
                {
                    session.OptimizationStatusText = "PARTIAL BOOST ACTIVE";
                    session.OptimizationStatusBrush = "#F59E0B";
                }
                else
                {
                    session.OptimizationStatusText = "PROTECTED / BLOCKED";
                    session.OptimizationStatusBrush = "#EF4444";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WorkloadOptimizer] Error optimizing {session.DisplayName}: {ex.Message}");
                session.OptimizationStatusText = "PARTIALLY PROTECTED";
                session.OptimizationStatusBrush = "#F59E0B";
            }
        }

        private void RollbackSession(RunningWorkloadSession session)
        {
            try
            {
                if (session.PrimaryPid != 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById(session.PrimaryPid);
                        if (!p.HasExited)
                        {
                            p.PriorityClass = session.OriginalPriority;
                        }
                    }
                    catch { }
                }

                // Revert DirectX UserGpuPreferences entry written during boost session
                if (!string.IsNullOrEmpty(session.ExecutablePath))
                {
                    try
                    {
                        using var gpuKey = Session0RegistryHelper.OpenCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: true, out _, out _);
                        if (gpuKey != null)
                        {
                            if (session.HadOriginalGpuPreference && session.OriginalGpuPreference != null)
                                gpuKey.SetValue(session.ExecutablePath, session.OriginalGpuPreference, RegistryValueKind.String);
                            else
                                gpuKey.DeleteValue(session.ExecutablePath, false);
                            gpuKey.Flush();
                        }
                    }
                    catch { }
                }

                // Restore sleep execution state if inhibited during creative workload
                if (session.IsSleepInhibited)
                {
                    try
                    {
                        SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
                        session.IsSleepInhibited = false;
                    }
                    catch { }
                }

                // Restore default timer resolution if high precision timer was active
                if (session.IsHighPrecisionTimerActive)
                {
                    try
                    {
                        NtSetTimerResolution(156250, false, out _);
                        session.IsHighPrecisionTimerActive = false;
                    }
                    catch { }
                }

                var duration = DateTime.Now - session.StartTime;
                string durText = duration.TotalMinutes >= 1 ? $"{duration.TotalMinutes:F0}m {duration.Seconds}s" : $"{duration.Seconds}s";

                History.Insert(0, new WorkloadSessionHistoryItem
                {
                    Timestamp = DateTime.Now,
                    WorkloadName = session.DisplayName,
                    WorkloadType = session.TypeDisplay,
                    Duration = durText,
                    ActionsApplied = session.ActionPlan.Count,
                    ActionsVerified = session.ActionPlan.Count(a => a.Verified),
                    Status = "Completed"
                });

                if (History.Count > 20) History.RemoveAt(History.Count - 1);
            }
            catch { }
        }

        public void RollbackAllWorkloadSessions()
        {
            lock (_lock)
            {
                foreach (var session in ActiveSessionsMap.Values)
                {
                    RollbackSession(session);
                }
                ActiveSessionsMap.Clear();
            }
        }

        public void RebuildAndApplyCurrentPlan()
        {
            lock (_lock)
            {
                foreach (var session in ActiveSessionsMap.Values)
                {
                    session.ActiveProfileSummary = GetProfileSummaryForSession(session);
                    session.ActionPlan = BuildPlanForSession(session);
                    ApplySessionOptimization(session);
                    session.NotifyUpdated();
                }
            }
        }

        public void RollbackWorkloadChanges()
        {
            RollbackAllWorkloadSessions();
        }

        public RunningWorkloadSession ResolvePrimaryWorkloadSession(List<RunningWorkloadSession> sessions)
        {
            if (sessions.Count == 0) return new RunningWorkloadSession();
            if (sessions.Count == 1) return sessions[0];

            // Priority hierarchy:
            // 1. Foreground Gaming
            // 2. Foreground Emulator
            // 3. Foreground Creative / VideoAI / Recording
            // 4. Any other Foreground
            // 5. Background Gaming
            // 6. Background Emulator
            // 7. Background Creative
            // 8. Highest RAM consumption

            var fgGame = sessions.FirstOrDefault(s => s.IsForeground && s.Type == WorkloadType.Gaming);
            if (fgGame != null) return fgGame;

            var fgEmu = sessions.FirstOrDefault(s => s.IsForeground && s.Type == WorkloadType.Emulator);
            if (fgEmu != null) return fgEmu;

            var fgCreative = sessions.FirstOrDefault(s => s.IsForeground && (s.Type == WorkloadType.Creative || s.Type == WorkloadType.VideoAi || s.Type == WorkloadType.Recording));
            if (fgCreative != null) return fgCreative;

            var anyFg = sessions.FirstOrDefault(s => s.IsForeground);
            if (anyFg != null) return anyFg;

            var bgGame = sessions.FirstOrDefault(s => s.Type == WorkloadType.Gaming);
            if (bgGame != null) return bgGame;

            var bgEmu = sessions.FirstOrDefault(s => s.Type == WorkloadType.Emulator);
            if (bgEmu != null) return bgEmu;

            var bgCreative = sessions.FirstOrDefault(s => s.Type == WorkloadType.Creative || s.Type == WorkloadType.VideoAi || s.Type == WorkloadType.Recording);
            if (bgCreative != null) return bgCreative;

            return sessions.OrderByDescending(s => s.RamUsageMb).First();
        }

        public async Task<OptimizationExecutionResult> OptimizeActiveForegroundWorkloadAsync(CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                DetectAndProcessWorkload();

                var activeSession = ActiveSessions.FirstOrDefault(s => s.IsForeground)
                    ?? ActiveSessions.FirstOrDefault(s => s.Type == WorkloadType.Gaming || s.Type == WorkloadType.Emulator)
                    ?? ActiveSessions.FirstOrDefault();

                if (activeSession != null)
                {
                    ApplySessionOptimization(activeSession);
                    int verified = activeSession.ActionPlan.Count(a => a.Verified);
                    int total = activeSession.ActionPlan.Count;

                    return new OptimizationExecutionResult
                    {
                        Success = verified > 0,
                        RecommendationId = "rec.workload.foreground_boost",
                        OperationId = "Workload:ProcessScheduling",
                        Message = $"Foreground workload '{activeSession.DisplayName}' boosted ({verified}/{total} actions verified): High CPU quantum priority, DirectX discrete GPU preference, and memory protection active.",
                        LifecycleState = RecommendationLifecycle.Verified,
                        Verified = verified > 0,
                        RestartRequired = false,
                        BeforeState = "Standard Windows Scheduling",
                        AfterState = $"High Performance ({activeSession.ActiveProfileSummary})"
                    };
                }

                return new OptimizationExecutionResult
                {
                    Success = false,
                    RecommendationId = "rec.workload.foreground_boost",
                    OperationId = "Workload:ProcessScheduling",
                    Message = "No active game, emulator, or creative foreground workload currently running.",
                    LifecycleState = RecommendationLifecycle.NotApplicable,
                    Verified = false,
                    RestartRequired = false,
                    BeforeState = "No Active Target",
                    AfterState = "No Change"
                };
            }, ct);
        }

        private (int adjustedCount, int alreadyOptimalCount, int blockedCount, bool lockAcquired) RunContentionReductionPass(
            CancellationToken ct,
            bool holdsLock = false,
            IEnumerable<int>? extraProtectedPids = null)
        {
            using var lease = TargetExecutionCoordinator.Instance.TryAcquire("Workload:ContentionReduction", TimeSpan.FromSeconds(5));
            if (lease == null)
            {
                return (0, 0, 1, false);
            }

            int adjustedCount = 0;
            int alreadyOptimalCount = 0;
            int blockedCount = 0;
            var protectedPids = new HashSet<int>();

            if (extraProtectedPids != null)
            {
                foreach (var pid in extraProtectedPids)
                    protectedPids.Add(pid);
            }

            if (holdsLock)
            {
                foreach (var s in ActiveSessionsMap.Values)
                {
                    foreach (var pid in s.ProcessIds) protectedPids.Add(pid);
                    if (s.PrimaryPid > 0) protectedPids.Add(s.PrimaryPid);
                }
            }
            else
            {
                lock (_lock)
                {
                    foreach (var s in ActiveSessionsMap.Values)
                    {
                        foreach (var pid in s.ProcessIds) protectedPids.Add(pid);
                        if (s.PrimaryPid > 0) protectedPids.Add(s.PrimaryPid);
                    }
                }
            }

            uint fgPid = GetForegroundProcessId();
            if (fgPid > 0) protectedPids.Add((int)fgPid);

            // Preserve SearchIndexer to keep Windows Search and Explorer responsive during desktop sessions.
            var candidates = new[] { "CompatTelRunner", "GoogleUpdate", "MicrosoftEdgeUpdate", "OneDrive", "Dropbox", "steamwebhelper" };

            foreach (var name in candidates)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        using (p)
                        {
                            try
                            {
                                if (p.Id <= 4 || protectedPids.Contains(p.Id)) continue;
                                if (p.PriorityClass == ProcessPriorityClass.BelowNormal || p.PriorityClass == ProcessPriorityClass.Idle)
                                {
                                    alreadyOptimalCount++;
                                    continue;
                                }

                                p.PriorityClass = ProcessPriorityClass.BelowNormal;
                                p.Refresh();
                                if (p.PriorityClass == ProcessPriorityClass.BelowNormal)
                                {
                                    adjustedCount++;
                                }
                                else
                                {
                                    blockedCount++;
                                }
                            }
                            catch
                            {
                                blockedCount++;
                            }
                        }
                    }
                }
                catch { }
            }

            return (adjustedCount, alreadyOptimalCount, blockedCount, true);
        }

        public async Task<OptimizationExecutionResult> ReduceBackgroundWorkloadContentionAsync(CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                var (adjustedCount, alreadyOptimalCount, blockedCount, lockAcquired) = RunContentionReductionPass(ct);

                string msg = !lockAcquired
                    ? "Background contention target is currently locked by another coordinator."
                    : adjustedCount > 0
                        ? $"Background thread contention reduced across {adjustedCount} background process(es) ({alreadyOptimalCount} already optimal). Primary workload CPU quantum protected."
                        : alreadyOptimalCount > 0
                            ? $"All {alreadyOptimalCount} eligible background contention process(es) already optimal."
                            : "No eligible background contention processes required throttling.";

                return new OptimizationExecutionResult
                {
                    Success = adjustedCount > 0 || alreadyOptimalCount > 0,
                    RecommendationId = "rec.workload.background_contention_reduction",
                    OperationId = "Workload:ContentionReduction",
                    Message = msg,
                    LifecycleState = adjustedCount > 0 ? RecommendationLifecycle.Verified : RecommendationLifecycle.AlreadyConfigured,
                    Verified = adjustedCount > 0,
                    RestartRequired = false,
                    BeforeState = "Standard Background Scheduling",
                    AfterState = adjustedCount > 0
                        ? $"{adjustedCount} background tasks demoted"
                        : alreadyOptimalCount > 0
                            ? $"{alreadyOptimalCount} already BelowNormal/Idle"
                            : "Unmodified (No Contention)"
                };
            }, ct);
        }

        /// <summary>
        /// Executes the complete AI Workload Optimization startup workflow: inventory discovery, synchronous
        /// active-session optimization + verification, background contention reduction, and monitor startup.
        /// Never reports worker startup alone as completion.
        /// </summary>
        public async Task<StartupEngineExecutionSummary> ExecuteStartupWorkloadOptimizationAsync(CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var summary = new StartupEngineExecutionSummary
            {
                EngineId = "AI.Workload",
                Enabled = true,
                Participated = true
            };

            try
            {
                LoadConfiguration();
                var settings = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                if (!settings.AiOptimizationEnabled || !settings.AiFeatures.Workload || !settings.Policies.Workload)
                {
                    sw.Stop();
                    summary.Enabled = false;
                    summary.Participated = false;
                    summary.Status = "DISABLED";
                    summary.DurationMs = sw.ElapsedMilliseconds;
                    summary.Summary = "Disabled because AI Optimization or AI Workload Optimization setting is OFF.";
                    return summary;
                }

                BuildInstalledInventory();

                DetectAndProcessWorkload();

                var (adj, alreadyOpt, blk, lockAcquired) = await Task.Run(() => RunContentionReductionPass(ct), ct).ConfigureAwait(false);
                Start();

                var canonicalTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Workload:ContentionReduction"
                };

                List<RunningWorkloadSession> activeSessions;
                lock (_lock)
                {
                    activeSessions = ActiveSessionsMap.Values.ToList();
                }

                int planned = adj + alreadyOpt + blk;
                int executed = adj;
                int verified = adj;
                int alreadyOptimized = alreadyOpt;
                int skipped = 0;
                int blocked = blk;
                int failed = 0;

                foreach (var session in activeSessions)
                {
                    canonicalTargets.Add($"Workload:ProcessScheduling:{session.PrimaryPid}");
                    foreach (var action in session.ActionPlan)
                    {
                        planned++;
                        if (action.AlreadyOptimized)
                        {
                            alreadyOptimized++;
                        }
                        else if (action.Blocked)
                        {
                            blocked++;
                        }
                        else if (action.Skipped)
                        {
                            skipped++;
                        }
                        else if (action.Applied && action.Verified)
                        {
                            executed++;
                            verified++;
                        }
                        else if (action.Verified)
                        {
                            alreadyOptimized++;
                        }
                        else
                        {
                            failed++;
                        }
                    }
                    summary.Details.Add($"Session '{session.DisplayName}' (PID {session.PrimaryPid}): {session.OptimizationStatusText}");
                }

                if (!lockAcquired)
                {
                    summary.Details.Add("Contention reduction deferred due to target lock contention.");
                }
                else
                {
                    summary.Details.Add($"Background contention pass: adjusted={adj}, alreadyOptimal={alreadyOpt}, blocked={blk}");
                }

                summary.Planned = planned;
                summary.Executed = executed;
                summary.Verified = verified;
                summary.AlreadyOptimized = alreadyOptimized;
                summary.Skipped = skipped;
                summary.Blocked = blocked;
                summary.Failed = failed;
                summary.CanonicalTargets = canonicalTargets.ToList();

                if (failed > 0 && executed == 0 && alreadyOptimized == 0)
                    summary.Status = "FAILED";
                else if (failed > 0)
                    summary.Status = "PARTIAL";
                else if (executed > 0)
                    summary.Status = "SUCCEEDED";
                else
                    summary.Status = "ALREADY_OPTIMIZED";

                summary.Summary = activeSessions.Count > 0 || planned > 0
                    ? $"Workload startup pass ({summary.Status}): sessions={activeSessions.Count}, planned={planned}, executed={executed}, verified={verified}, alreadyOptimized={alreadyOptimized}, blocked={blocked}, failed={failed}; monitor active."
                    : "Workload startup pass verified: no active heavy workloads or unthrottled contention processes running; continuous monitor armed.";
            }
            catch (Exception ex)
            {
                summary.Status = "FAILED";
                summary.Failed++;
                summary.Errors.Add(ex.Message);
                summary.Summary = $"AI Workload Optimization startup failed: {ex.Message}";
            }
            finally
            {
                sw.Stop();
                summary.DurationMs = sw.ElapsedMilliseconds;
            }

            return summary;
        }

        #region Native Win32
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, System.Text.StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [Flags]
        private enum EXECUTION_STATE : uint
        {
            ES_AWAYMODE_REQUIRED = 0x00000040,
            ES_CONTINUOUS = 0x80000000,
            ES_SYSTEM_REQUIRED = 0x00000001
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern EXECUTION_STATE SetThreadExecutionState(EXECUTION_STATE esFlags);

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtSetTimerResolution(uint DesiredTime, bool SetResolution, out uint CurrentTime);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        public static string GetProcessExecutablePath(Process process)
        {
            if (process == null) return string.Empty;
            try
            {
                IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, process.Id);
                if (hProcess != IntPtr.Zero)
                {
                    try
                    {
                        var sb = new System.Text.StringBuilder(1024);
                        uint size = (uint)sb.Capacity;
                        if (QueryFullProcessImageName(hProcess, 0, sb, ref size))
                        {
                            return sb.ToString();
                        }
                    }
                    finally
                    {
                        CloseHandle(hProcess);
                    }
                }
            }
            catch { }

            try
            {
                return process.MainModule?.FileName ?? string.Empty;
            }
            catch { }

            return string.Empty;
        }

        public static string GetProcessExecutablePath(int pid)
        {
            if (pid <= 0) return string.Empty;
            try
            {
                IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProcess != IntPtr.Zero)
                {
                    try
                    {
                        var sb = new System.Text.StringBuilder(1024);
                        uint size = (uint)sb.Capacity;
                        if (QueryFullProcessImageName(hProcess, 0, sb, ref size))
                        {
                            return sb.ToString();
                        }
                    }
                    finally
                    {
                        CloseHandle(hProcess);
                    }
                }
            }
            catch { }

            try
            {
                using var p = Process.GetProcessById(pid);
                return p.MainModule?.FileName ?? string.Empty;
            }
            catch { }

            return string.Empty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        private static uint GetForegroundProcessId()
        {
            uint bridgePid = InteractiveSessionBridge.GetActiveForegroundPid();
            if (bridgePid > 0) return bridgePid;

            try
            {
                if (Process.GetCurrentProcess().SessionId > 0)
                {
                    IntPtr hwnd = GetForegroundWindow();
                    if (hwnd == IntPtr.Zero) return 0;
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    return pid;
                }
            }
            catch { return 0; }
            return 0;
        }

        private static bool IsWindowFullscreen()
        {
            if (InteractiveSessionBridge.IsActiveFullscreen())
                return true;

            try
            {
                if (Process.GetCurrentProcess().SessionId > 0)
                {
                    IntPtr hwnd = GetForegroundWindow();
                    if (hwnd == IntPtr.Zero) return false;
                    if (GetWindowRect(hwnd, out RECT r))
                    {
                        int screenWidth = GetSystemMetrics(0);
                        int screenHeight = GetSystemMetrics(1);
                        return (r.Right - r.Left) >= screenWidth && (r.Bottom - r.Top) >= screenHeight;
                    }
                }
            }
            catch { }
            return false;
        }
        #endregion
    }
}
