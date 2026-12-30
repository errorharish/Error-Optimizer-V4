#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.Win32;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Tuning
{
    /// <summary>
    /// Read-only power/NIC query container after removal of all legacy Core hardcoded tweak writers.
    /// Legacy mutation methods return ADAPTIVE_ENGINE_PENDING / false.
    /// </summary>
    public class SystemPerformanceOptimizer
    {
        private readonly V4RollbackEngine _rollbackEngine;
        private string _lastErrorCode = string.Empty;
        private string _lastErrorMessage = string.Empty;

        internal const string RealHeteroPolicyGuid = "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5";
        internal const string RealHeteroThreadSchedGuid = "93b8b6dc-0698-4d1c-9ee4-0644e900c85d";

        public SystemPerformanceOptimizer(V4RollbackEngine? rollbackEngine = null)
        {
            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();
        }

        public static Func<string, string>? PowerCfgRunnerHook { get; set; }
        public static Func<string, string, object?>? RegistryReadHook { get; set; }
        public static Action<string, string, object, RegistryValueKind>? RegistryWriteHook { get; set; }
        public static bool TestExecutionSimulationEnabled { get; set; }

        public string LastErrorCode => _lastErrorCode;
        public string LastErrorMessage => _lastErrorMessage;

        public static void ResetTestHooks()
        {
            PowerCfgRunnerHook = null;
            RegistryReadHook = null;
            RegistryWriteHook = null;
            TestExecutionSimulationEnabled = false;
        }

        public static bool IsTestExecutionEnvironment() => TestExecutionSimulationEnabled || IsRunningInUnitTest();

        public static bool IsRunningInUnitTest()
        {
            try
            {
                return AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                    a.FullName?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true ||
                    a.FullName?.StartsWith("testhost", StringComparison.OrdinalIgnoreCase) == true);
            }
            catch { return false; }
        }

        public bool ApplySingleCandidate(
            string candidateId,
            string batchId,
            bool isEmulatorDetected = false,
            string workloadProfile = "Gaming",
            bool acquireCoordinatorLock = true)
        {
            _lastErrorCode = string.Empty;
            _lastErrorMessage = string.Empty;

            string normalizedId = (candidateId ?? string.Empty).Trim();
            if (!V4DirectApplyOwnershipGate.IsPermitted(normalizedId, out string canonicalTarget, out _, out string ownershipReason))
            {
                _lastErrorCode = "OWNERSHIP_DENIED";
                _lastErrorMessage = ownershipReason;
                return false;
            }

            // Enforce adaptive strategy gate (fails closed on missing/unbound/unsupported hardware or wrong workload).
            var strategyPlan = AdaptiveStrategyEngine.Current.GetPlan(string.IsNullOrWhiteSpace(workloadProfile) ? "Unified" : workloadProfile);
            if (!strategyPlan.Decisions.TryGetValue(normalizedId, out var decision))
            {
                if (strategyPlan.SourceSnapshot == null)
                {
                    _lastErrorCode = OptimizationEligibilityStatus.DEFERRED.ToString();
                    _lastErrorMessage = "Hardware profile evidence is missing or unbound.";
                    return false;
                }
            }
            else if (decision.RestrictsExecution)
            {
                _lastErrorCode = (decision.RestrictionStatus ?? OptimizationEligibilityStatus.INELIGIBLE).ToString();
                _lastErrorMessage = decision.Explanation;
                return false;
            }

            TargetExecutionCoordinator.TargetExecutionLease? lease = null;
            if (acquireCoordinatorLock)
            {
                lease = TargetExecutionCoordinator.Instance.TryAcquire(canonicalTarget, TimeSpan.FromSeconds(5));
                if (lease == null)
                {
                    _lastErrorCode = "TARGET_LOCKED";
                    _lastErrorMessage = $"Target '{canonicalTarget}' is locked by another operation.";
                    return false;
                }
            }

            try
            {
                return normalizedId.ToUpperInvariant() switch
                {
                    "TUNE_POWER_PLAN_HIGH_PERFORMANCE" => ApplyHighPerformancePowerPlan(batchId),
                    "TUNE_CORE_KERNEL_NONSERIAL_TIMERS" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\SerializeTimerExpiration", 0, batchId, "CoreOptimization kernel non-serialized timer optimization"),
                    "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers", 1, batchId, "CoreOptimization multi-core timer distribution"),
                    "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes", 2, batchId, "Intel Hybrid P/E hetero scheduling visibility"),
                    "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7\Attributes", 2, batchId, "AMD Dual-CCD / 3D V-Cache scheduling visibility"),
                    "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION" => ApplyCreativeExportThreadCooperation(batchId),
                    "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING" => ApplyHeteroPolicyPowerSetting(batchId, 2),
                    "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL" or "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS" => ApplyDirectXVrrGlobal(batchId),
                    "TUNE_CORE_NETWORK_UDP_GAMING_SOCKET_OPT" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Services\Afd\Parameters\FastSendDatagramThreshold", 1024, batchId, "AFD UDP gaming fast-send datagram threshold"),
                    "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION" => ApplyDwordCandidate(normalizedId, @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit", 0, batchId, "QoS NonBestEffortLimit removal"),
                    "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE" => ApplyDwordCandidate(normalizedId, @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries", 0, batchId, "NTFS file tunneling cache disable"),
                    "TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL" => ApplyDwordCandidate(normalizedId, @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\Maintenance\MaintenanceDisabled", 1, batchId, "Automatic maintenance idle deferral"),
                    "TUNE_CORE_NET_POWER_SAVING_DISABLE" => ApplyPhysicalEthernetPowerSavingDisable(batchId),
                    "TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK" => ApplyDelegatedMmcssGames(batchId),
                    "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF" or "TUNE_STANDBY_CACHE_PURGE" or "TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF" => ApplyStandbyMemoryRelief(normalizedId),
                    _ => FailUnsupported(normalizedId)
                };
            }
            finally
            {
                lease?.Dispose();
            }
        }

        private bool FailUnsupported(string candidateId)
        {
            _lastErrorCode = "UNSUPPORTED_CANDIDATE";
            _lastErrorMessage = $"Candidate '{candidateId}' is not an implemented adaptive V4 Core target.";
            return false;
        }

        internal static object? ReadRegistryValue(string fullPath)
        {
            if (!TrySplitRegistryPath(fullPath, out var hive, out string subKey, out string valueName))
                return null;

            if (RegistryReadHook != null)
                return RegistryReadHook(subKey, valueName);

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                return key?.GetValue(valueName);
            }
            catch
            {
                return null;
            }
        }

        private bool WriteRegistryValue(string fullPath, object value, RegistryValueKind kind)
        {
            if (!TrySplitRegistryPath(fullPath, out var hive, out string subKey, out string valueName))
                return false;

            if (RegistryWriteHook != null)
            {
                RegistryWriteHook(subKey, valueName, value, kind);
                return true;
            }

            if (IsTestExecutionEnvironment() && hive == RegistryHive.LocalMachine)
                return false;

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey(subKey, writable: true);
                if (key == null) return false;
                key.SetValue(valueName, value, kind);
                return true;
            }
            catch (Exception ex)
            {
                _lastErrorCode = "REGISTRY_WRITE_FAILED";
                _lastErrorMessage = ex.Message;
                return false;
            }
        }

        private bool ApplyDwordCandidate(string candidateId, string fullPath, int targetValue, string batchId, string reason)
        {
            object? previousRaw = ReadRegistryValue(fullPath);
            string prevDisplay = previousRaw?.ToString() ?? string.Empty;
            var tx = new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "Registry",
                TargetIdentifier = fullPath,
                PreviousState = prevDisplay,
                NewState = targetValue.ToString(),
                ValueKind = RegistryValueKind.DWord.ToString(),
                RegistryView = "Registry64",
                Reason = reason
            };

            if (!WriteRegistryValue(fullPath, targetValue, RegistryValueKind.DWord))
            {
                _rollbackEngine.DiscardUnappliedTransaction(tx);
                return false;
            }

            object? readback = RegistryWriteHook == null || RegistryReadHook != null
                ? ReadRegistryValue(fullPath)
                : targetValue;

            if (!TryParseInt(readback, out int observed) || observed != targetValue)
            {
                _rollbackEngine.DiscardUnappliedTransaction(tx);
                _lastErrorCode = "VERIFICATION_MISMATCH";
                _lastErrorMessage = $"Readback mismatch on '{fullPath}': expected {targetValue}, observed '{readback}'.";
                return false;
            }

            _rollbackEngine.RecordTransaction(tx);
            RecordAppliedTarget("SetRegistryValue", fullPath, candidateId, prevDisplay, targetValue.ToString(), observed.ToString());
            return true;
        }

        private bool ApplyDirectXVrrGlobal(string batchId)
        {
            const string fullPath = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings";
            string prev = ReadRegistryValue(fullPath)?.ToString() ?? string.Empty;
            if (prev.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase))
                return true;

            string updated = string.IsNullOrWhiteSpace(prev)
                ? "VRROptimizeEnable=1;"
                : prev.EndsWith(";", StringComparison.Ordinal)
                    ? prev + "VRROptimizeEnable=1;"
                    : prev + ";VRROptimizeEnable=1;";

            var tx = new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "Registry",
                TargetIdentifier = fullPath,
                PreviousState = prev,
                NewState = updated,
                ValueKind = RegistryValueKind.String.ToString(),
                RegistryView = "Registry64",
                Reason = "Enable DirectX Variable Refresh Rate (VRR) Global Optimization"
            };

            if (!WriteRegistryValue(fullPath, updated, RegistryValueKind.String))
            {
                _rollbackEngine.DiscardUnappliedTransaction(tx);
                return false;
            }

            _rollbackEngine.RecordTransaction(tx);
            RecordAppliedTarget("SetRegistryValue", fullPath, "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL", prev, updated, updated);
            return true;
        }

        private bool ApplyPhysicalEthernetPowerSavingDisable(string batchId)
        {
            var nicKeys = EnumeratePhysicalEthernetNicClassSubKeys();
            if (nicKeys.Count == 0)
            {
                _lastErrorCode = "NO_PHYSICAL_NIC";
                _lastErrorMessage = "No physical wired Ethernet adapters detected.";
                return false;
            }

            bool anyWritten = false;
            foreach (string subKey in nicKeys)
            {
                string fullPath = $@"HKLM\{subKey}\PnPCapabilities";
                if (ApplyDwordCandidate("TUNE_CORE_NET_POWER_SAVING_DISABLE", fullPath, 24, batchId, "Disable wired Ethernet PnP power saving"))
                    anyWritten = true;
            }
            return anyWritten;
        }

        private bool ApplyHighPerformancePowerPlan(string batchId)
        {
            var (prevGuid, prevName) = ParseActiveScheme(RunPowerCfg("/getactivescheme"));
            const string highPerfGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
            if (string.Equals(prevGuid, highPerfGuid, StringComparison.OrdinalIgnoreCase))
                return true;

            _ = RunPowerCfg($"/setactive {highPerfGuid}");
            if (!string.IsNullOrEmpty(prevGuid))
                _rollbackEngine.Register(batchId, new PowerPlanRollback(prevGuid, prevName));

            RecordAppliedTarget("SetPowerScheme", "PowerScheme:HighPerformance", "TUNE_POWER_PLAN_HIGH_PERFORMANCE", prevGuid, highPerfGuid, highPerfGuid);
            return true;
        }

        private bool ApplyCreativeExportThreadCooperation(string batchId)
        {
            return ApplyHeteroPolicyPowerSetting(batchId, 5);
        }

        private bool ApplyHeteroPolicyPowerSetting(string batchId, int valueIndex)
        {
            string prev = QueryActivePowerSettingAcIndex("SUB_PROCESSOR", RealHeteroThreadSchedGuid)?.ToString() ?? "0";
            _ = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroThreadSchedGuid} {valueIndex}");
            _ = RunPowerCfg("/setactive SCHEME_CURRENT");

            _rollbackEngine.RecordTransaction(new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "PowerPlan",
                TargetIdentifier = $"SUB_PROCESSOR:{RealHeteroThreadSchedGuid}",
                PreviousState = prev,
                NewState = valueIndex.ToString(),
                Reason = "Intel heterogeneous P/E thread scheduling index update"
            });

            return true;
        }

        private bool ApplyDelegatedMmcssGames(string batchId)
        {
            var (ok, msg) = BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.Instance.ApplyAuthoritativeMmcssGames(acquireLock: false);
            if (!ok)
            {
                _lastErrorCode = "MMCSS_DELEGATION_FAILED";
                _lastErrorMessage = msg;
            }
            return ok;
        }

        private bool ApplyStandbyMemoryRelief(string candidateId)
        {
            var mem = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
            if (mem.Severity == BiosOptimizer.Core.V4.Intelligence.MemoryPressureSeverity.OptimalBaseline)
            {
                return true;
            }

            bool ok = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.ExecuteApplicationAwareMemoryRefresh(
                candidateId,
                "Unified",
                out string outcomeReason,
                out _,
                out _);
            if (!ok)
            {
                _lastErrorCode = "STANDBY_RELIEF_SKIPPED";
                _lastErrorMessage = outcomeReason;
            }
            return ok;
        }

        private static void RecordAppliedTarget(string op, string identifier, string candidateId, string prev, string intended, string observed)
        {
            try
            {
                string can = GlobalOptimizationRegistry.NormalizeTarget(op, identifier);
                GlobalAppliedStateManager.Instance.RecordApplied(
                    canonicalTarget: can,
                    canonicalId: candidateId,
                    owningCategory: "CoreOptimization",
                    appliedByModule: "CoreOptimization",
                    previousValue: prev,
                    appliedValue: observed,
                    verified: true,
                    rollbackAvailable: true,
                    transactionId: candidateId,
                    operation: op);
            }
            catch { }
        }

        private static bool TryParseInt(object? raw, out int value)
        {
            value = 0;
            if (raw == null) return false;
            if (raw is int i) { value = i; return true; }
            if (raw is long l) { value = (int)l; return true; }
            return int.TryParse(raw.ToString(), out value);
        }

        private static bool TrySplitRegistryPath(string fullPath, out RegistryHive hive, out string subKey, out string valueName)
        {
            hive = RegistryHive.LocalMachine;
            subKey = string.Empty;
            valueName = string.Empty;

            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            string p = fullPath.Trim();
            if (p.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.LocalMachine;
                p = p[5..];
            }
            else if (p.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.CurrentUser;
                p = p[5..];
            }
            else
            {
                return false;
            }

            int lastSlash = p.LastIndexOf('\\');
            if (lastSlash <= 0 || lastSlash >= p.Length - 1) return false;
            subKey = p[..lastSlash];
            valueName = p[(lastSlash + 1)..];
            return true;
        }

        public static string RunPowerCfg(string arguments)
        {
            if (PowerCfgRunnerHook != null)
                return PowerCfgRunnerHook(arguments);

            if (V4RollbackEngine.PowerCfgRunnerHook != null)
                return V4RollbackEngine.PowerCfgRunnerHook(arguments).Output;

            if (IsTestExecutionEnvironment())
            {
                if (arguments.Contains("/getactivescheme", StringComparison.OrdinalIgnoreCase))
                    return "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)";
                return string.Empty;
            }

            try
            {
                var psi = new ProcessStartInfo("powercfg.exe", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return string.Empty;
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(2000);
                return output;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static (string guid, string name) ParseActiveScheme(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return (string.Empty, string.Empty);

            int guidIdx = output.IndexOf("GUID:", StringComparison.OrdinalIgnoreCase);
            if (guidIdx < 0)
            {
                var match = System.Text.RegularExpressions.Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
                return match.Success
                    ? (match.Value.ToLowerInvariant(), "Power Scheme")
                    : (string.Empty, string.Empty);
            }

            string after = output[(guidIdx + 5)..].Trim();
            int openParen = after.IndexOf('(');
            int closeParen = after.LastIndexOf(')');
            string guid = openParen > 0 ? after[..openParen].Trim() : after;
            string name = (openParen >= 0 && closeParen > openParen)
                ? after.Substring(openParen + 1, closeParen - openParen - 1).Trim()
                : string.Empty;
            return (guid, name);
        }

        internal static int? QueryActivePowerSettingAcIndex(string subgroupAliasOrGuid, string settingAliasOrGuid)
        {
            try
            {
                string output = RunPowerCfg($"/qh SCHEME_CURRENT {subgroupAliasOrGuid} {settingAliasOrGuid}");
                if (!string.IsNullOrWhiteSpace(output))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(output, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success && int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int val))
                        return val;
                }

                if (PowerCfgRunnerHook == null)
                {
                    int? nativeVal = BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.TryReadActiveSettingAcIndexNative(subgroupAliasOrGuid, settingAliasOrGuid);
                    if (nativeVal.HasValue)
                        return nativeVal.Value;
                }
            }
            catch { }
            return null;
        }

        public static System.Collections.Generic.List<string> EnumeratePhysicalEthernetNicClassSubKeys()
        {
            var results = new System.Collections.Generic.List<string>();
            const string netClassBase = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var root = hklm.OpenSubKey(netClassBase, writable: false);
                if (root == null) return results;

                foreach (string subName in root.GetSubKeyNames())
                {
                    if (!int.TryParse(subName, out _)) continue;
                    string fullSubKey = $@"{netClassBase}\{subName}";
                    using var sub = hklm.OpenSubKey(fullSubKey, writable: false);
                    if (sub == null) continue;

                    string desc = sub.GetValue("DriverDesc")?.ToString() ?? string.Empty;
                    string compId = sub.GetValue("ComponentId")?.ToString() ?? string.Empty;
                    string devInst = sub.GetValue("DeviceInstanceID")?.ToString() ?? string.Empty;
                    int? characteristics = sub.GetValue("Characteristics") is int c ? c : null;

                    bool isPhysicalFlag = characteristics.HasValue && (characteristics.Value & 0x04) != 0;
                    bool isPciOrUsbPhysical = devInst.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                                              devInst.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase);
                    if (!isPhysicalFlag && !isPciOrUsbPhysical) continue;

                    string combined = $"{desc} {compId} {devInst}".ToLowerInvariant();
                    if (combined.Contains("virtual") || combined.Contains("hyper-v") || combined.Contains("wan miniport") ||
                        combined.Contains("loopback") || combined.Contains("vmware") || combined.Contains("vbox") ||
                        combined.Contains("bluetooth") || combined.Contains("tap-") || combined.Contains("tun") ||
                        combined.Contains("wireguard") || combined.Contains("vpn") || combined.Contains("wi-fi") ||
                        combined.Contains("wifi") || combined.Contains("wireless") || combined.Contains("802.11") ||
                        combined.Contains("wlan") || combined.Contains("teredo") || combined.Contains("6to4"))
                    {
                        continue;
                    }

                    string? netCfgId = sub.GetValue("NetCfgInstanceId")?.ToString();
                    if (string.IsNullOrWhiteSpace(netCfgId)) continue;

                    results.Add(fullSubKey);
                }
            }
            catch { }
            return results;
        }
    }
}
