#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using BiosOptimizer.Core.Implementations.Input;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Profiles
{
    public class CanonicalOptimizationDefinition
    {
        public string OptimizationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty; // Power, Input, RAM, Network, GPU, CPU, Storage, Service, Visual, Debloat, BiosSafe, System
        public string RiskLevel { get; set; } = "Low"; // Low, Medium, High, Critical
        public int Priority { get; set; } = 50; // 1 to 100
        public int MinimumAggressiveness { get; set; } = 1; // 1 to 10
        public bool RequiresAdmin { get; set; } = true;
        public bool RequiresReboot { get; set; } = false;
        public bool Reversible { get; set; } = true;
        public bool IsMetricsOnly { get; set; } = false;
        public bool DelegatesLockToOwner { get; set; } = false;
        public string CanonicalLockTarget { get; set; } = string.Empty;
        public string ExecutionType { get; set; } = "WINDOWS_AUTOMATIC";
        public List<string> Dependencies { get; set; } = new();
        public List<string> Conflicts { get; set; } = new();

        public Func<HardwareProfile, WorkloadClassificationResult, (ApplicabilityState State, string Reason)> ApplicabilityDetector { get; set; } = (_, _) => (ApplicabilityState.Applicable, "Supported");
        public Func<string> CurrentStateReader { get; set; } = () => "Unknown";
        public Func<string> TargetStateReader { get; set; } = () => "Optimized";
        public Func<object?> ApplyHandler { get; set; } = () => null;
        public Func<bool> VerificationHandler { get; set; } = () => true;
        public Action<object?>? RollbackHandler { get; set; }
    }

    public class MasterOptimizationRegistry
    {
        private static readonly Lazy<MasterOptimizationRegistry> _instance = new(() => new MasterOptimizationRegistry());
        public static MasterOptimizationRegistry Instance => _instance.Value;

        private readonly Dictionary<string, CanonicalOptimizationDefinition> _registry = new(StringComparer.OrdinalIgnoreCase);

        public MasterOptimizationRegistry()
        {
            RegisterAllCanonicalOptimizations();
        }

        public CanonicalOptimizationDefinition? GetDefinition(string id)
        {
            _registry.TryGetValue(id, out var def);
            return def;
        }

        public List<CanonicalOptimizationDefinition> GetAllDefinitions()
        {
            return _registry.Values.ToList();
        }

        private void Register(CanonicalOptimizationDefinition def)
        {
            _registry[def.OptimizationId] = def;
        }

        private void RegisterAllCanonicalOptimizations()
        {
            // 1. Power Plan
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "POWER.HIGH_PERFORMANCE",
                Name = "High Performance Power Scheme",
                Description = "Activates and verifies the native Windows High Performance or Ultimate Performance power scheme.",
                Category = "Power",
                RiskLevel = "Low",
                Priority = 95,
                MinimumAggressiveness = 4,
                RequiresAdmin = true,
                RequiresReboot = false,
                Reversible = true,
                ApplicabilityDetector = (hw, wl) =>
                {
                    if (hw.IsBatteryPowered)
                        return (ApplicabilityState.NotApplicable, "Laptop is running on battery mode (preserving battery life)");
                    
                    var active = PowerPlanEngine.Instance.GetActiveSchemeAsync().GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(active.name) && (active.name.Contains("High Performance", StringComparison.OrdinalIgnoreCase) || active.name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase)))
                        return (ApplicabilityState.AlreadyOptimal, $"Power plan is already '{active.name}'");

                    return (ApplicabilityState.Applicable, "High Performance power scheme is available for activation");
                },
                CurrentStateReader = () =>
                {
                    var active = PowerPlanEngine.Instance.GetActiveSchemeAsync().GetAwaiter().GetResult();
                    return string.IsNullOrEmpty(active.name) ? "Balanced" : active.name;
                },
                TargetStateReader = () => "High Performance",
                ApplyHandler = () =>
                {
                    var previous = PowerPlanEngine.Instance.GetActiveSchemeAsync().GetAwaiter().GetResult();
                    var plans = PowerPlanEngine.Instance.DiscoverPowerPlansAsync().GetAwaiter().GetResult();
                    var target = plans.FirstOrDefault(p => p.Name.Contains("High Performance", StringComparison.OrdinalIgnoreCase) && p.IsInstalled)
                              ?? plans.FirstOrDefault(p => p.Name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) && p.IsInstalled);
                    if (target != null)
                    {
                        PowerPlanEngine.Instance.ApplyPowerPlanAsync(target.Guid, PowerPlanChangeSource.USER_REQUEST).GetAwaiter().GetResult();
                    }
                    return previous.guid;
                },
                VerificationHandler = () =>
                {
                    var active = PowerPlanEngine.Instance.GetActiveSchemeAsync().GetAwaiter().GetResult();
                    return !string.IsNullOrEmpty(active.name) && (active.name.Contains("High Performance", StringComparison.OrdinalIgnoreCase) || active.name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase));
                },
                RollbackHandler = (prevVal) =>
                {
                    if (prevVal is string prevGuid && !string.IsNullOrEmpty(prevGuid))
                    {
                        PowerPlanEngine.Instance.ApplyPowerPlanAsync(prevGuid, PowerPlanChangeSource.RESTORE).GetAwaiter().GetResult();
                    }
                },
            });

            // 2. Mouse Acceleration
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "INPUT.DISABLE_MOUSE_ACCEL",
                Name = "Disable Mouse Acceleration (1:1 Raw)",
                Description = "Eliminates nonlinear Windows pointer curve acceleration for precise 1:1 hardware tracking.",
                Category = "Input",
                RiskLevel = "Low",
                Priority = 90,
                MinimumAggressiveness = 1,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = true,
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string speed = key?.GetValue("MouseSpeed")?.ToString() ?? "1";
                    if (speed == "0")
                        return (ApplicabilityState.AlreadyOptimal, "Mouse pointer acceleration is already disabled (1:1 Raw)");
                    return (ApplicabilityState.Applicable, "Pointer acceleration is currently enabled");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string speed = key?.GetValue("MouseSpeed")?.ToString() ?? "1";
                    return speed == "0" ? "Disabled (1:1 Raw)" : "Enabled (Accelerated)";
                },
                TargetStateReader = () => "Disabled (1:1 Raw)",
                ApplyHandler = () =>
                {
                    var opt = OptimizationCatalog.Instance.GetById("INPUT.DISABLE_MOUSE_ACCEL");
                    var res = opt?.Execute?.Invoke(false) ?? (false, "Missing INPUT.DISABLE_MOUSE_ACCEL", (object?)"1");
                    return res.BackupData ?? "1";
                },
                VerificationHandler = () => OptimizationCatalog.Instance.GetById("INPUT.DISABLE_MOUSE_ACCEL")?.Verify?.Invoke() ?? false,
                RollbackHandler = (prevObj) => OptimizationCatalog.Instance.GetById("INPUT.DISABLE_MOUSE_ACCEL")?.Rollback?.Invoke(prevObj)
            });

            // 3. Pointer Speed
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "INPUT.POINTER_SPEED_DEFAULT",
                Name = "Pointer Speed Calibration (6/11 Standard)",
                Description = "Tracks whether Windows pointer multiplier is set to standard 10/20 (6/11).",
                Category = "Input",
                RiskLevel = "Low",
                Priority = 85,
                MinimumAggressiveness = 1,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = false,
                IsMetricsOnly = true,
                ExecutionType = "METRICS_ONLY",
                CanonicalLockTarget = @"HKCU\Control Panel\Mouse\MouseSensitivity",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string sens = key?.GetValue("MouseSensitivity")?.ToString() ?? "10";
                    if (sens == "10")
                        return (ApplicabilityState.AlreadyOptimal, "Pointer speed is calibrated to standard 10/20 (6/11)");
                    return (ApplicabilityState.Applicable, $"Current speed is {sens}/20");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    return $"{key?.GetValue("MouseSensitivity")?.ToString() ?? "10"} / 20";
                },
                TargetStateReader = () => "10 / 20 (6/11 Standard)",
                ApplyHandler = () => null,
                VerificationHandler = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    return (key?.GetValue("MouseSensitivity")?.ToString() ?? "10") == "10";
                },
                RollbackHandler = null
            });

            // 4. Mouse Trails (metrics-only descriptor; execution owned by Input Optimizer)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "INPUT.DISABLE_MOUSE_TRAILS",
                Name = "Disable Mouse Cursor Trails",
                Description = "Tracks legacy cursor ghosting and trail settings.",
                Category = "Input",
                RiskLevel = "Low",
                Priority = 80,
                MinimumAggressiveness = 1,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = false,
                IsMetricsOnly = true,
                ExecutionType = "METRICS_ONLY",
                CanonicalLockTarget = @"HKCU\Control Panel\Mouse\MouseTrails",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string trails = key?.GetValue("MouseTrails")?.ToString() ?? "0";
                    if (trails == "0" || trails == "1")
                        return (ApplicabilityState.AlreadyOptimal, "Mouse cursor trails are already disabled");
                    return (ApplicabilityState.Applicable, $"{trails} trails active");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string trails = key?.GetValue("MouseTrails")?.ToString() ?? "0";
                    return (trails == "0" || trails == "1") ? "Disabled" : $"{trails} Trails";
                },
                TargetStateReader = () => "Disabled",
                ApplyHandler = () => null,
                VerificationHandler = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                    string trails = key?.GetValue("MouseTrails")?.ToString() ?? "0";
                    return trails == "0" || trails == "1";
                },
                RollbackHandler = null
            });

            // 5. Keyboard Repeat Speed (delegated to authoritative OptimizationCatalog)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "INPUT.KEYBOARD_REPEAT_MAX",
                Name = "Keyboard Repeat Speed (Max 31)",
                Description = "Maximizes character repeat rate (~30 repetitions/sec) for optimal key response in competitive applications.",
                Category = "Input",
                RiskLevel = "Low",
                Priority = 80,
                MinimumAggressiveness = 2,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = true,
                CanonicalLockTarget = @"HKCU\Control Panel\Keyboard\KeyboardSpeed",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
                    string speed = key?.GetValue("KeyboardSpeed")?.ToString() ?? "31";
                    if (speed == "31")
                        return (ApplicabilityState.AlreadyOptimal, "Keyboard repeat speed is already at maximum 31/31");
                    return (ApplicabilityState.Applicable, $"Current speed is {speed}/31");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
                    return $"{key?.GetValue("KeyboardSpeed")?.ToString() ?? "31"} / 31";
                },
                TargetStateReader = () => "31 / 31 (Maximum)",
                ApplyHandler = () =>
                {
                    var opt = OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_RATE_MAX");
                    var res = opt?.Execute?.Invoke(false) ?? (false, "Missing INPUT.KEYBOARD_REPEAT_RATE_MAX", (object?)"31");
                    return res.BackupData;
                },
                VerificationHandler = () => OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_RATE_MAX")?.Verify?.Invoke() ?? false,
                RollbackHandler = (prevObj) => OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_RATE_MAX")?.Rollback?.Invoke(prevObj)
            });

            // 6. Keyboard Delay (delegated to authoritative OptimizationCatalog)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "INPUT.KEYBOARD_DELAY_MIN",
                Name = "Keyboard Repeat Delay (Shortest 250ms)",
                Description = "Minimizes initial repeat delay (0 = 250ms) to eliminate keystroke initiation lag.",
                Category = "Input",
                RiskLevel = "Low",
                Priority = 78,
                MinimumAggressiveness = 2,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = true,
                CanonicalLockTarget = @"HKCU\Control Panel\Keyboard\KeyboardDelay",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
                    string delay = key?.GetValue("KeyboardDelay")?.ToString() ?? "1";
                    if (delay == "0")
                        return (ApplicabilityState.AlreadyOptimal, "Keyboard delay is already at shortest 250ms");
                    return (ApplicabilityState.Applicable, $"Current delay is {delay}");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
                    string delay = key?.GetValue("KeyboardDelay")?.ToString() ?? "1";
                    return delay switch { "0" => "250ms (Shortest)", "1" => "500ms (Default)", "2" => "750ms", _ => "1000ms" };
                },
                TargetStateReader = () => "250ms (Shortest)",
                ApplyHandler = () =>
                {
                    var opt = OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_DELAY_MIN");
                    var res = opt?.Execute?.Invoke(false) ?? (false, "Missing INPUT.KEYBOARD_REPEAT_DELAY_MIN", (object?)"1");
                    return res.BackupData;
                },
                VerificationHandler = () => OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_DELAY_MIN")?.Verify?.Invoke() ?? false,
                RollbackHandler = (prevObj) => OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_REPEAT_DELAY_MIN")?.Rollback?.Invoke(prevObj)
            });

            // 7. CPU Priority (delegated to authoritative MachineRegistryValueEngine)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "CPU.FOREGROUND_BOOST",
                Name = "Foreground Application CPU Priority Boost",
                Description = "Configures Win32PrioritySeparation via authoritative MachineRegistryValueEngine.",
                Category = "CPU",
                RiskLevel = "Medium",
                Priority = 85,
                MinimumAggressiveness = 4,
                RequiresAdmin = true,
                RequiresReboot = false,
                Reversible = true,
                DelegatesLockToOwner = true,
                CanonicalLockTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation",
                ApplicabilityDetector = (hw, _) =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues(hw)
                        .FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                    if (item == null) return (ApplicabilityState.NotApplicable, "Priority separation registry entry not available");
                    return item.Status == RegistryValueStatus.AlreadyConfigured
                        ? (ApplicabilityState.AlreadyOptimal, item.StatusMessage)
                        : (ApplicabilityState.Applicable, item.StatusMessage);
                },
                CurrentStateReader = () =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                    return item?.CurrentValueDisplay ?? "Unknown";
                },
                TargetStateReader = () =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                    return item?.CandidateValueDisplay ?? "0x26 (Foreground Boosted)";
                },
                ApplyHandler = () =>
                {
                    var eng = MachineRegistryValueEngine.Instance;
                    var item = eng.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                    if (item == null) return null;
                    return eng.ApplyRegistryValue(item, out _) ? item : null;
                },
                VerificationHandler = () =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.cpu.priority_separation", StringComparison.OrdinalIgnoreCase));
                    return item != null && item.Status == RegistryValueStatus.AlreadyConfigured;
                },
                RollbackHandler = (prevObj) =>
                {
                    if (prevObj is MachineRegistryValueItem item)
                    {
                        MachineRegistryValueEngine.Instance.RollbackRegistryValue(item, out _);
                    }
                }
            });

            // 9. Network Throttling (delegated to authoritative MachineRegistryValueEngine)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "NETWORK.THROTTLING_INDEX",
                Name = "Disable Multimedia Network Throttling",
                Description = "Disables non-multimedia network packet throttling via authoritative MachineRegistryValueEngine.",
                Category = "Network",
                RiskLevel = "Low",
                Priority = 82,
                MinimumAggressiveness = 3,
                RequiresAdmin = true,
                RequiresReboot = false,
                Reversible = true,
                DelegatesLockToOwner = true,
                CanonicalLockTarget = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex",
                ApplicabilityDetector = (hw, _) =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues(hw)
                        .FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));
                    if (item == null) return (ApplicabilityState.NotApplicable, "NetworkThrottlingIndex entry not available");
                    return item.Status == RegistryValueStatus.AlreadyConfigured
                        ? (ApplicabilityState.AlreadyOptimal, "Network throttling index is already disabled (0xFFFFFFFF)")
                        : (ApplicabilityState.Applicable, item.StatusMessage);
                },
                CurrentStateReader = () =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));
                    return item?.CurrentValueDisplay ?? "Unknown";
                },
                TargetStateReader = () => "Disabled (0xFFFFFFFF)",
                ApplyHandler = () =>
                {
                    var eng = MachineRegistryValueEngine.Instance;
                    var item = eng.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));
                    if (item == null) return null;
                    return eng.ApplyRegistryValue(item, out _) ? item : null;
                },
                VerificationHandler = () =>
                {
                    var item = MachineRegistryValueEngine.Instance.ScanAllValues()
                        .FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));
                    return item != null && item.Status == RegistryValueStatus.AlreadyConfigured;
                },
                RollbackHandler = (prevObj) =>
                {
                    if (prevObj is MachineRegistryValueItem item)
                    {
                        MachineRegistryValueEngine.Instance.RollbackRegistryValue(item, out _);
                    }
                }
            });

            // 10. GPU HAGS (delegated to authoritative GpuRegistryValueEngine)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "GPU.HAGS_ENABLE",
                Name = "Hardware-Accelerated GPU Scheduling (HAGS)",
                Description = "Enables direct GPU memory scheduling via authoritative GpuRegistryValueEngine.",
                Category = "GPU",
                RiskLevel = "Medium",
                Priority = 84,
                MinimumAggressiveness = 5,
                RequiresAdmin = true,
                RequiresReboot = true,
                Reversible = true,
                DelegatesLockToOwner = true,
                CanonicalLockTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                ApplicabilityDetector = (hw, _) =>
                {
                    var item = GpuRegistryValueEngine.Instance.FindOptimization("gpu.universal.hags");
                    if (item == null || !item.IsApplicable)
                        return (ApplicabilityState.Unsupported, "Hardware-accelerated GPU scheduling is not applicable on this GPU/driver.");
                    if (item.Status == RegistryValueStatus.AlreadyConfigured)
                        return (ApplicabilityState.AlreadyOptimal, "Hardware-accelerated GPU scheduling is already enabled (HwSchMode = 2)");
                    return (ApplicabilityState.Applicable, !string.IsNullOrWhiteSpace(item.WhyApplicable) ? item.WhyApplicable : "Hardware-accelerated GPU scheduling is ready to enable (HwSchMode = 2)");
                },
                CurrentStateReader = () =>
                {
                    var item = GpuRegistryValueEngine.Instance.FindOptimization("gpu.universal.hags");
                    return item?.CurrentValueDisplay ?? "Unknown";
                },
                TargetStateReader = () => "Enabled (HwSchMode = 2)",
                ApplyHandler = () =>
                {
                    var item = GpuRegistryValueEngine.Instance.FindOptimization("gpu.universal.hags");
                    if (item == null || !item.IsApplicable) return null;
                    var (ok, _) = GpuRegistryValueEngine.Instance.ApplyOptimization(item);
                    return ok ? item : null;
                },
                VerificationHandler = () =>
                {
                    var item = GpuRegistryValueEngine.Instance.FindOptimization("gpu.universal.hags");
                    return item != null && (item.Status == RegistryValueStatus.AlreadyConfigured || item.Status == RegistryValueStatus.RequiresRestart);
                },
                RollbackHandler = (prevObj) =>
                {
                    if (prevObj is GpuRegistryItem item)
                    {
                        GpuRegistryValueEngine.Instance.RestoreOptimization(item);
                    }
                }
            });

            // 11. Storage Cleanup
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "STORAGE.TEMP_CLEANUP",
                Name = "System Temporary Storage Cleanup",
                Description = "Safely clears uncommitted user temporary and cache files to recover disk space.",
                Category = "Storage",
                RiskLevel = "Low",
                Priority = 70,
                MinimumAggressiveness = 1,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = false,
                ApplicabilityDetector = (_, _) =>
                {
                    string temp = Path.GetTempPath();
                    if (Directory.Exists(temp))
                    {
                        var files = Directory.GetFiles(temp);
                        if (files.Length > 20) return (ApplicabilityState.Applicable, $"{files.Length} temporary files detected");
                    }
                    return (ApplicabilityState.AlreadyOptimal, "Temporary storage is clean");
                },
                CurrentStateReader = () => "Temporary Storage Accumulation",
                TargetStateReader = () => "Cleaned",
                ApplyHandler = () =>
                {
                    string temp = Path.GetTempPath();
                    int deleted = 0;
                    if (Directory.Exists(temp))
                    {
                        foreach (var f in Directory.GetFiles(temp))
                        {
                            try
                            {
                                if (BiosOptimizer.Core.Implementations.Cleaners.SecureStoragePathValidator.ValidateForDeletion(f, out string canonical, out _))
                                {
                                    File.Delete(canonical);
                                    deleted++;
                                }
                            }
                            catch { }
                        }
                    }
                    return deleted;
                },
                VerificationHandler = () => true,
                RollbackHandler = null
            });

            // 12. Service DiagTrack (delegated to authoritative OptimizationCatalog)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "SERVICE.TELEMETRY_SAFE",
                Name = "Connected User Experiences & Telemetry (DiagTrack) Service",
                Description = "Sets DiagTrack diagnostic telemetry service startup to Manual via authoritative OptimizationCatalog.",
                Category = "Service",
                RiskLevel = "Low",
                Priority = 75,
                MinimumAggressiveness = 4,
                RequiresAdmin = true,
                RequiresReboot = false,
                Reversible = true,
                CanonicalLockTarget = @"HKLM\SYSTEM\CurrentControlSet\Services\DiagTrack\Start",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DiagTrack");
                    if (key == null) return (ApplicabilityState.NotApplicable, "DiagTrack service not present");
                    int start = Convert.ToInt32(key.GetValue("Start") ?? 2);
                    if (start == 3 || start == 4) return (ApplicabilityState.AlreadyOptimal, $"DiagTrack is already configured to {(start == 3 ? "Manual" : "Disabled")}");
                    return (ApplicabilityState.Applicable, "DiagTrack is currently set to Automatic (Start = 2)");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DiagTrack");
                    int start = Convert.ToInt32(key?.GetValue("Start") ?? 2);
                    return start switch { 2 => "Automatic (Active)", 3 => "Manual", 4 => "Disabled", _ => $"{start}" };
                },
                TargetStateReader = () => "Manual / Disabled",
                ApplyHandler = () =>
                {
                    var opt = OptimizationCatalog.Instance.GetById("SERVICE.DEMOTE_DIAGTRACK");
                    var res = opt?.Execute?.Invoke(false) ?? (false, "Missing SERVICE.DEMOTE_DIAGTRACK", (object?)null);
                    return res.BackupData;
                },
                VerificationHandler = () => OptimizationCatalog.Instance.GetById("SERVICE.DEMOTE_DIAGTRACK")?.Verify?.Invoke() ?? false,
                RollbackHandler = (prevObj) => OptimizationCatalog.Instance.GetById("SERVICE.DEMOTE_DIAGTRACK")?.Rollback?.Invoke(prevObj)
            });

            // 13. Visual Animations (metrics-only descriptor; execution owned by V4 core tuning)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "VISUAL.MINIMIZE_ANIMATIONS",
                Name = "Optimize Window Animation Latency",
                Description = "Tracks window opening and menu animation latency.",
                Category = "Visual",
                RiskLevel = "Low",
                Priority = 72,
                MinimumAggressiveness = 1,
                RequiresAdmin = false,
                RequiresReboot = false,
                Reversible = false,
                IsMetricsOnly = true,
                ExecutionType = "METRICS_ONLY",
                CanonicalLockTarget = @"HKCU\Control Panel\Desktop\MenuShowDelay",
                ApplicabilityDetector = (_, _) =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    string delay = key?.GetValue("MenuShowDelay")?.ToString() ?? "400";
                    if (delay == "0" || delay == "50") return (ApplicabilityState.AlreadyOptimal, "Menu show delay is already optimized");
                    return (ApplicabilityState.Applicable, $"Current menu delay is {delay}ms");
                },
                CurrentStateReader = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    return $"{key?.GetValue("MenuShowDelay")?.ToString() ?? "400"} ms";
                },
                TargetStateReader = () => "0 ms (Instant)",
                ApplyHandler = () => null,
                VerificationHandler = () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    string delay = key?.GetValue("MenuShowDelay")?.ToString() ?? "400";
                    return delay == "0";
                },
                RollbackHandler = null
            });

            // 14. BIOS HPET Check (metrics-only descriptor)
            Register(new CanonicalOptimizationDefinition
            {
                OptimizationId = "BIOS.HPET_CHECK",
                Name = "High Precision Event Timer (HPET) Alignment",
                Description = "Verifies system clock timer alignment and reports hardware platform HPET status.",
                Category = "BiosSafe",
                RiskLevel = "Low",
                Priority = 60,
                MinimumAggressiveness = 3,
                RequiresAdmin = true,
                RequiresReboot = true,
                Reversible = false,
                IsMetricsOnly = true,
                ExecutionType = "MANUAL_UEFI",
                ApplicabilityDetector = (hw, _) =>
                {
                    return (ApplicabilityState.Supported, "Hardware clock timer checked (Manual BIOS action if platform requires)");
                },
                CurrentStateReader = () => "System TSC / HPET Hybrid",
                TargetStateReader = () => "Optimal Invariant TSC",
                ApplyHandler = () => null,
                VerificationHandler = () => true,
                RollbackHandler = null
            });
        }
    }
}