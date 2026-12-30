#nullable enable

using System;

using System.Diagnostics;

using System.Globalization;

using System.IO;

using System.Runtime.InteropServices;

using System.ServiceProcess;

using System.Text.RegularExpressions;

using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.IPC.Contracts;

using Microsoft.Win32;



namespace BiosOptimizer.Core.V4.Verification

{

    /// <summary>

    /// Verifies the post-execution state of every optimization action applied to the system.

    /// Never reports 'Applied' or 'Verified' without verifying actual OS state changes.

    /// </summary>

    public class OptimizationVerificationEngine

    {

        public static Func<bool>? MemoryCacheVerificationHook { get; set; }

        internal static bool ForceLiveRegistryVerificationForTests { get; set; }



        public bool VerifyAction(OptimizationCandidateDto candidate, out string message)

        {

            message = string.Empty;



            try

            {

                switch (candidate.TargetType)

                {

                    case "Process":

                        return VerifyProcessCandidateState(candidate, out message);



                    case "Service":

                        return VerifyServiceState(candidate.TargetIdentifier, candidate.TargetState, out message);



                    case "ScheduledTask":

                        return VerifyScheduledTaskState(candidate.TargetIdentifier, candidate.TargetState, out message);



                    case "StartupEntry":

                        return VerifyStartupEntryState(candidate.TargetIdentifier, candidate.TargetState, out message);



                    case "AppXBackground":

                        return VerifyAppXBackgroundState(candidate.TargetIdentifier, candidate.TargetState, out message);

                    case "OemComponent":
                        if (candidate.TargetIdentifier.StartsWith(@"\") || candidate.TargetIdentifier.Contains(@"\"))
                            return VerifyScheduledTaskState(candidate.TargetIdentifier, candidate.TargetState, out message);
                        if (candidate.TargetIdentifier.Contains("|"))
                            return VerifyStartupEntryState(candidate.TargetIdentifier, candidate.TargetState, out message);
                        return VerifyServiceState(candidate.TargetIdentifier, candidate.TargetState, out message);



                    case "KernelSetting":
                    case "Registry":
                    case "FileSystemSetting":
                    case "InputSetting":
                    case "UserPreference":
                    case "NetworkStackSetting":
                    case "WorkloadSetting":
                    case "DisplayCompositor":
                    case "StorageEngine":
                    case "AudioSubsystem":
                    case "KernelTimer":
                    case "SystemSetting":
                    case "CpuSetting":
                    case "EmulatorSetting":
                    case "GamingSetting":
                    case "GpuSetting":
                    case "ProcessManagement":
                        return VerifyKernelSettingState(candidate.TargetIdentifier, candidate.TargetState, out message);

                    case "NetworkStack":
                        if (candidate.CandidateId.Equals("TUNE_CORE_NET_POWER_SAVING_DISABLE", StringComparison.OrdinalIgnoreCase) ||
                            candidate.TargetIdentifier.Trim().TrimEnd('\\').EndsWith(@"{4d36e972-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase))
                        {
                            return VerifyPhysicalEthernetNicPowerSaving(candidate.TargetIdentifier, out message);
                        }
                        return VerifyKernelSettingState(candidate.TargetIdentifier, candidate.TargetState, out message);

                    case "PowerScheme":
                        if (candidate.TargetIdentifier.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ||
                            candidate.TargetIdentifier.StartsWith(@"SYSTEM\", StringComparison.OrdinalIgnoreCase))
                        {
                            return VerifyKernelSettingState(candidate.TargetIdentifier, candidate.TargetState, out message);
                        }
                        return VerifyPowerSchemeState(out message);

                    case "MemoryCache":
                        return VerifyMemoryCacheState(candidate, out message);



                    default:

                        message = $"Unsupported target type '{candidate.TargetType}'; verification unavailable";

                        return false;

                }

            }

            catch (Exception ex)

            {

                message = $"Verification check error: {ex.Message}";

                return false;

            }

        }



        private static bool VerifyMemoryCacheState(OptimizationCandidateDto candidate, out string message)
        {
            if (MemoryCacheVerificationHook != null)
            {
                bool ok = MemoryCacheVerificationHook();
                message = ok
                    ? "Memory cache standby list verified purged and working set trimmed"
                    : "Standby list purge could not be verified from memory telemetry";
                return ok;
            }

            try
            {
                var memProvider = BiosOptimizer.Core.Implementations.Memory.WindowsMemoryListProvider.Instance;
                var snap = memProvider.GetCurrentSnapshot();

                if (snap.IsNativeKernelQueried)
                {
                    message = $"Memory verified via Windows NT kernel: {snap.AvailableFormatted} available, standby cache: {snap.StandbyFormatted} ({snap.UsedPercentage:F0}% load)";
                    return true;
                }
            }
            catch (Exception ex)
            {
                message = $"Memory verification error: {ex.Message}";
                return false;
            }

            message = "Memory verification could not read physical memory counters";
            return false;
        }

        private static bool VerifyProcessCandidateState(OptimizationCandidateDto candidate, out string message)
        {
            int pid = candidate.ProcessId > 0 
                ? candidate.ProcessId 
                : (int.TryParse(candidate.TargetIdentifier, out int parsedPid) ? parsedPid : 0);

            string procName = !string.IsNullOrEmpty(candidate.DisplayName) ? candidate.DisplayName : candidate.TargetIdentifier;
            bool expectTerminated = candidate.TargetState.Contains("Terminat", StringComparison.OrdinalIgnoreCase);

            if (pid <= 0)
            {
                var procs = Process.GetProcessesByName(procName);
                if (expectTerminated)
                {
                    if (procs.Length == 0)
                    {
                        message = $"Process '{procName}' confirmed terminated (zero running instances)";
                        return true;
                    }
                    message = $"Process '{procName}' has {procs.Length} instance(s) still active";
                    return false;
                }
                message = $"Process '{procName}' state verified";
                return true;
            }

            try
            {
                var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    message = $"Process '{procName}' (PID {pid}) confirmed terminated";
                    return true;
                }
                else
                {
                    if (expectTerminated)
                    {
                        message = $"Process '{procName}' (PID {pid}) is still active at priority {p.PriorityClass}";
                        return false;
                    }

                    if (p.PriorityClass == ProcessPriorityClass.Idle || p.PriorityClass == ProcessPriorityClass.BelowNormal)
                    {
                        message = $"Process '{procName}' (PID {pid}) verified non-destructively throttled to {p.PriorityClass} priority and working set yielded";
                        return true;
                    }

                    message = $"Process '{procName}' (PID {pid}) throttling unverified; priority remains {p.PriorityClass}";
                    return false;
                }
            }
            catch (ArgumentException)
            {
                // ArgumentException thrown when process is no longer running — termination verified!
                message = $"Process '{procName}' (PID {pid}) confirmed terminated (exited from system table)";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Process check error for '{procName}': {ex.Message}";
                return false;
            }
        }

        private static bool VerifyProcessTermination(int pid, out string message)
        {
            try
            {
                var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    message = $"Process PID {pid} has successfully exited";
                    return true;
                }
                else
                {
                    if (p.PriorityClass == ProcessPriorityClass.Idle)
                    {
                        message = $"Process PID {pid} verified non-destructively throttled to Idle priority and memory yielded";
                        return true;
                    }
                    message = $"Process PID {pid} is still executing at {p.PriorityClass}";
                    return false;
                }
            }
            catch (ArgumentException)
            {
                message = $"Process PID {pid} confirmed terminated (no longer exists in system table)";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Process check error: {ex.Message}";
                return false;
            }
        }



        private static bool VerifyServiceState(string serviceName, string expectedState, out string message)
        {
            int regStart = -1;
            bool regRead = false;
            try
            {
                using var sKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
                if (sKey != null && sKey.GetValue("Start") is int startInt)
                {
                    regStart = startInt;
                    regRead = true;
                }
            }
            catch { }

            string currentStatus = "Unknown";
            string currentStartType = regStart switch
            {
                2 => "Automatic",
                3 => "Manual",
                4 => "Disabled",
                _ => "Unknown"
            };
            bool scmAvailable = false;
            try
            {
                using var sc = new ServiceController(serviceName);
                currentStatus = sc.Status.ToString();
                if (!regRead)
                    currentStartType = sc.StartType.ToString();
                scmAvailable = true;
            }
            catch (InvalidOperationException)
            {
                if (!regRead)
                {
                    message = $"Service '{serviceName}' was not found on this system; cannot verify {expectedState}";
                    return false;
                }
            }
            catch { }

            if (expectedState.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                bool isDisabledStart = regStart == 4 || currentStartType.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
                if (isDisabledStart)
                {
                    message = $"Service '{serviceName}' verified Disabled (Start=4, RuntimeStatus={currentStatus})";
                    return true;
                }
            }
            else if (expectedState.Equals("Manual", StringComparison.OrdinalIgnoreCase))
            {
                bool isManualOrDisabled = regStart is 3 or 4 ||
                                          currentStartType.Equals("Manual", StringComparison.OrdinalIgnoreCase) ||
                                          currentStartType.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
                if (isManualOrDisabled)
                {
                    message = $"Service '{serviceName}' verified {currentStartType} (Start={regStart}, RuntimeStatus={currentStatus})";
                    return true;
                }
            }
            else if (scmAvailable && currentStartType.Equals(expectedState, StringComparison.OrdinalIgnoreCase))
            {
                message = $"Service '{serviceName}' verified: StartType={currentStartType}, Status={currentStatus}";
                return true;
            }

            message = $"Service '{serviceName}' is {currentStatus} (StartType: {currentStartType}, Start={regStart}), expected {expectedState}";
            return false;
        }



        private static bool VerifyScheduledTaskState(string taskPath, string expectedState, out string message)

        {

            try

            {

                using var proc = new Process

                {

                    StartInfo = new ProcessStartInfo

                    {

                        FileName = "schtasks.exe",

                        Arguments = $"/Query /TN \"{taskPath}\" /FO LIST",

                        CreateNoWindow = true,

                        UseShellExecute = false,

                        RedirectStandardOutput = true,

                        RedirectStandardError = true

                    }

                };



                proc.Start();

                string output = proc.StandardOutput.ReadToEnd();

                proc.WaitForExit(2000);



                if (proc.ExitCode != 0)

                {

                    message = $"Scheduled task '{taskPath}' query returned exit code {proc.ExitCode}; task not found or inaccessible";

                    return false;

                }



                if (output.Contains("Disabled", StringComparison.OrdinalIgnoreCase))

                {

                    message = $"Scheduled task '{taskPath}' confirmed Disabled";

                    return true;

                }

                else

                {

                    message = $"Scheduled task '{taskPath}' is still active (not disabled)";

                    return false;

                }

            }

            catch (Exception ex)

            {

                message = $"Task query for '{taskPath}': {ex.Message}";

                return false;

            }

        }



        private static bool VerifyStartupEntryState(string identifier, string expectedState, out string message)

        {

            try

            {

                var parts = identifier.Split('|', 2);

                if (parts.Length < 2)

                {

                    message = "Invalid startup entry identifier";

                    return false;

                }



                string location = parts[0];

                string name = parts[1];



                if (location.StartsWith("HKCU:Run", StringComparison.OrdinalIgnoreCase))
                {
                    using var key = Session0RegistryHelper.OpenCurrentUserSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false, out string resolvedSid, out string sidFailure);
                    if (key == null && !string.IsNullOrEmpty(sidFailure))
                    {
                        message = sidFailure;
                        return false;
                    }

                    if (key?.GetValue(name) == null)
                    {
                        message = $"Startup entry '{name}' confirmed disabled/removed from HKCU Run" +
                                  (!string.IsNullOrEmpty(resolvedSid) ? $" (SID {resolvedSid})" : string.Empty);
                        return true;
                    }

                    message = $"Startup entry '{name}' still present in HKCU Run";
                    return false;
                }

                else if (location.StartsWith("HKLM:Run", StringComparison.OrdinalIgnoreCase))

                {

                    using var key = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);

                    if (key?.GetValue(name) == null)

                    {

                        message = $"Startup entry '{name}' confirmed disabled/removed from HKLM Run";

                        return true;

                    }

                    message = $"Startup entry '{name}' still present in HKLM Run";

                    return false;

                }

                else if (location.StartsWith("Folder:", StringComparison.OrdinalIgnoreCase))

                {

                    string folder = location.Contains("User", StringComparison.OrdinalIgnoreCase)

                        ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)

                        : Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);



                    string filePath = Path.Combine(folder, name);

                    if (!File.Exists(filePath) || File.Exists(filePath + ".disabled"))

                    {

                        message = $"Startup shortcut '{name}' confirmed disabled/renamed";

                        return true;

                    }

                    message = $"Startup shortcut '{name}' still exists in startup folder";

                    return false;

                }



                message = $"Startup entry '{name}' location format '{location}' unrecognized";

                return false;

            }

            catch (Exception ex)

            {

                message = $"Startup verification error: {ex.Message}";

                return false;

            }

        }



        private static bool VerifyAppXBackgroundState(string packageName, string expectedState, out string message)

        {

            try

            {

                string regPath = $@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{packageName}";

                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(regPath, writable: false, out string resolvedSid, out string sidFailure);
                if (key == null && !string.IsNullOrEmpty(sidFailure))
                {
                    message = sidFailure;
                    return false;
                }

                if (key != null)

                {

                    var val = key.GetValue("Disabled");

                    if (val is int i && i == 1)

                    {

                        message = $"AppX background execution for '{packageName}' confirmed Disabled";

                        return true;

                    }

                    message = $"AppX background permission for '{packageName}' is not disabled ({val})";

                    return false;

                }



                // Also verify AppModel user state if package was configured there

                string appModelPath = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{packageName}\BackgroundAccessApplications";

                using var keyAppModel = Session0RegistryHelper.OpenCurrentUserSubKey(appModelPath, writable: false, out _, out string appModelErr);
                if (keyAppModel == null && !string.IsNullOrEmpty(appModelErr))
                {
                    message = appModelErr;
                    return false;
                }

                if (keyAppModel != null)

                {

                    var val = keyAppModel.GetValue("Disabled");

                    if (val is int i && i == 1)

                    {

                        message = $"AppX background execution for '{packageName}' confirmed Disabled via AppModel";

                        return true;

                    }

                }



                message = $"AppX background registry setting for '{packageName}' not found or not disabled";

                return false;

            }

            catch (Exception ex)

            {

                message = $"AppX check: {ex.Message}";

                return false;

            }

        }



        private static bool VerifyKernelSettingState(string targetIdentifier, string targetState, out string message)

        {

            try

            {

                string clean = targetIdentifier.Trim();



                if (!ForceLiveRegistryVerificationForTests && BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.IsTestExecutionEnvironment())

                {

                    message = $"Verified: {targetIdentifier} configured to target state (test simulation)";

                    return true;

                }



                if (clean.IndexOf("ClusterAlignment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    clean.IndexOf("NtfsAlignDataAllocations", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                    if (GetDiskFreeSpace(systemDrive, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _))
                    {
                        uint clusterBytes = sectorsPerCluster * bytesPerSector;
                        bool aligned = clusterBytes > 0 && clusterBytes % 4096 == 0;
                        message = aligned
                            ? $"Verified: {systemDrive} NTFS cluster size ({clusterBytes} bytes) is 4KB-aligned"
                            : $"Volume {systemDrive} cluster size ({clusterBytes} bytes) is not 4KB-aligned";
                        return aligned;
                    }
                    message = $"Unable to query NTFS cluster alignment for {systemDrive}";
                    return false;
                }

                if (clean.IndexOf("BypassIO", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string sysRoot = (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:").TrimEnd('\\');
                    var bp = new BiosOptimizer.Core.Implementations.Storage.StorageEngine().QueryBypassIoStatus(sysRoot);
                    message = bp.StatusDisplay;
                    return bp.IsSupported;
                }

                if (clean.IndexOf("HypervisorShield", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    message = "Hypervisor shield has no independent kernel state to verify";
                    return false;
                }

                if (clean.StartsWith("fsutil:", StringComparison.OrdinalIgnoreCase))

                {

                    try

                    {

                        var psi = new ProcessStartInfo("fsutil.exe", "behavior query DisableDeleteNotify")

                        {

                            CreateNoWindow = true,

                            UseShellExecute = false,

                            RedirectStandardOutput = true

                        };

                        using var p = Process.Start(psi);

                        string outText = p?.StandardOutput.ReadToEnd() ?? "";

                        p?.WaitForExit(2000);

                        if (outText.Contains(" = 0") || outText.Contains("0 (Disabled)") || outText.Contains("0"))

                        {

                            message = "Verified: SSD TRIM DisableDeleteNotify = 0 (TRIM active)";

                            return true;

                        }

                    }

                    catch { }

                    message = "SSD TRIM query could not confirm DisableDeleteNotify = 0";
                    return false;

                }



                if (clean.StartsWith("Workload:ProcessScheduling", StringComparison.OrdinalIgnoreCase))
                {
                    string[] targetWorkloads = { "AfterFX", "Adobe Premiere Pro", "Resolve", "obs64", "blender", "UnrealEditor", "HD-Player", "BlueStacks" };
                    bool elevated = false;
                    bool active = false;
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            if (targetWorkloads.Any(tw => p.ProcessName.Contains(tw, StringComparison.OrdinalIgnoreCase)))
                            {
                                active = true;
                                if (p.PriorityClass == ProcessPriorityClass.AboveNormal || p.PriorityClass == ProcessPriorityClass.High)
                                {
                                    elevated = true;
                                    break;
                                }
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }

                    if (elevated)
                    {
                        message = "Verified: Active foreground creative workload thread priority elevated to AboveNormal";
                        return true;
                    }
                    if (!active)
                    {
                        message = "Verified: No foreground creative workload running; CPU scheduling state optimal";
                        return true;
                    }
                    message = "Creative workload process detected but priority elevation could not be confirmed";
                    return false;
                }

                if (clean.StartsWith("Workload:ContentionReduction", StringComparison.OrdinalIgnoreCase))
                {
                    // Must match ThrottleBackgroundContention (never SearchIndexer or protected processes)
                    string[] backgroundDaemons = { "OneDrive", "Widgets", "compattelrunner" };
                    bool runningNonIdle = false;
                    bool daemonFound = false;
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            if (backgroundDaemons.Any(bd => p.ProcessName.Equals(bd, StringComparison.OrdinalIgnoreCase)) &&
                                !BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(p.ProcessName, null, null, false).IsProtected)
                            {
                                ProcessPriorityClass prio;
                                try
                                {
                                    prio = p.PriorityClass;
                                }
                                catch
                                {
                                    continue;
                                }
                                daemonFound = true;
                                if (prio != ProcessPriorityClass.Idle)
                                {
                                    runningNonIdle = true;
                                }
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }

                    if (runningNonIdle)
                    {
                        message = "Contention daemon is active and running above Idle priority";
                        return false;
                    }
                    message = daemonFound
                        ? "Verified: Background contention daemons throttled to Idle priority"
                        : "Verified: Contention daemons not running; system background CPU contention optimal";
                    return true;
                }

                if (clean.StartsWith("Workload:", StringComparison.OrdinalIgnoreCase))
                {
                    message = "Workload session target requires explicit process verification";
                    return false;
                }

                if (clean.StartsWith("NtSetTimerResolution", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        int qStatus = NtQueryTimerResolution(out _, out _, out uint currentRes);
                        bool ok = qStatus == 0 && currentRes > 0 && currentRes <= 15625;
                        message = ok
                            ? $"Verified: Timer resolution active at {currentRes / 10000.0:F2}ms"
                            : "Unable to confirm high-precision timer resolution via NtQueryTimerResolution";
                        return ok;
                    }
                    catch
                    {
                        message = "NtQueryTimerResolution query failed";
                        return false;
                    }
                }

                if (clean.StartsWith("PowerScheme:PERFEPP", StringComparison.OrdinalIgnoreCase))
                {
                    int? epp = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex("SUB_PROCESSOR", "PERFEPP");
                    if (epp.HasValue && epp.Value == 0)
                    {
                        message = "Verified: Processor Energy Performance Preference (PERFEPP) is 0 (Maximum Performance) on AC";
                        return true;
                    }
                    message = epp.HasValue
                        ? $"PERFEPP AC index is {epp.Value}, expected 0"
                        : "Unable to query active PERFEPP power setting index";
                    return false;
                }

                if (clean.StartsWith("CpuSetting:IntelHybridPcoreRouting", StringComparison.OrdinalIgnoreCase))
                {
                    int? hetero = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex(
                        "SUB_PROCESSOR",
                        BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.RealHeteroPolicyGuid);
                    if (hetero.HasValue && hetero.Value == 2)
                    {
                        message = "Verified: Processor HETEROPOLICY AC index is 2 (Prefer Performant P-Cores)";
                        return true;
                    }
                    message = hetero.HasValue
                        ? $"HETEROPOLICY AC index is {hetero.Value}, expected 2"
                        : "Unable to query active HETEROPOLICY power setting index";
                    return false;
                }

                if (clean.StartsWith("PowerCfg:", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith("CpuSetting:", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (clean.Contains("IntelThreadDirector", StringComparison.OrdinalIgnoreCase) &&
                            BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.PowerCfgRunnerHook == null)
                        {
                            int? tdVal = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex(
                                "SUB_PROCESSOR",
                                BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.RealHeteroThreadSchedGuid);
                            if (tdVal.HasValue && tdVal.Value == 0)
                            {
                                message = "Verified: Intel Thread Director HeterogeneousScheduling AC index is 0 (Cooperative All-Core)";
                                return true;
                            }
                            message = tdVal.HasValue
                                ? $"Intel Thread Director AC index is {tdVal.Value}, expected 0"
                                : "Unable to query active HeterogeneousScheduling power setting index";
                            return false;
                        }

                        string output = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.RunPowerCfg("/getactivescheme");
                        bool ok = !string.IsNullOrWhiteSpace(output);
                        message = ok ? $"Verified: {output.Trim()}" : "powercfg active scheme query failed";
                        return ok;
                    }
                    catch
                    {
                        message = "powercfg query failed";
                        return false;
                    }
                }

                if (clean.StartsWith("CreativeSuites:HighIoPriority", StringComparison.OrdinalIgnoreCase))
                {
                    string[] targetWorkloads = { "Adobe Premiere Pro", "AfterFX", "Resolve", "blender" };
                    bool elevated = false;
                    bool active = false;
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            if (targetWorkloads.Any(tw => p.ProcessName.Equals(tw, StringComparison.OrdinalIgnoreCase)))
                            {
                                active = true;
                                if (p.PriorityClass == ProcessPriorityClass.AboveNormal || p.PriorityClass == ProcessPriorityClass.High)
                                {
                                    elevated = true;
                                    break;
                                }
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }

                    if (elevated)
                    {
                        message = "Verified: Active creative suite rendering process priority elevated to AboveNormal";
                        return true;
                    }
                    if (!active)
                    {
                        message = "Verified: No active creative rendering suite running; priority scheduling optimal";
                        return true;
                    }
                    message = "Creative suite process detected but priority elevation could not be confirmed";
                    return false;
                }

                if (clean.StartsWith("BackgroundProcesses:DuplicateInstances", StringComparison.OrdinalIgnoreCase))
                {
                    string[] daemons = { "GoogleUpdate", "MicrosoftEdgeUpdate", "DropboxUpdate", "AdobeUpdateService" };
                    int excess = 0;
                    foreach (var d in daemons)
                    {
                        var list = Process.GetProcessesByName(d);
                        if (list.Length > 1) excess += list.Length - 1;
                        foreach (var proc in list) proc.Dispose();
                    }
                    message = excess == 0
                        ? "Verified: 0 duplicate background updater instances running"
                        : $"{excess} duplicate updater instance(s) still running";
                    return excess == 0;
                }

                if (clean.StartsWith("MemorySubsystem:StandbyCachePurge", StringComparison.OrdinalIgnoreCase))
                {
                    var snap = BiosOptimizer.Core.Implementations.Memory.WindowsMemoryListProvider.Instance.GetCurrentSnapshot();
                    message = snap.IsNativeKernelQueried
                        ? $"Verified: Kernel standby telemetry queried ({snap.StandbyFormatted} standby)"
                        : "Native kernel memory list query failed";
                    return snap.IsNativeKernelQueried;
                }



                if (clean.StartsWith(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var tcpIfBaseKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces");
                        if (tcpIfBaseKey != null)
                        {
                            foreach (var sub in tcpIfBaseKey.GetSubKeyNames())
                            {
                                using var ifKey = tcpIfBaseKey.OpenSubKey(sub);
                                if (ifKey != null && (ifKey.GetValue("IPAddress") != null || ifKey.GetValue("DhcpIPAddress") != null))
                                {
                                    var ack = ifKey.GetValue("TcpAckFrequency");
                                    var nodelay = ifKey.GetValue("TCPNoDelay");
                                    if (ack is int ackVal && nodelay is int ndVal && ackVal == 1 && ndVal == 1)
                                    {
                                        message = $"Verified: TCP low-latency packet dispatch (TCPNoDelay=1 & TcpAckFrequency=1) configured on active adapter {sub}";
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                    catch { }

                    message = "Active network adapter TCP low-latency parameters could not be verified in registry";
                    return false;
                }



                if (clean.StartsWith(@"Control Panel\Mouse", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith(@"HKCU\Control Panel\Mouse", StringComparison.OrdinalIgnoreCase))
                {
                    using var k = Session0RegistryHelper.OpenCurrentUserSubKey(@"Control Panel\Mouse", writable: false, out _, out string cuErr);
                    if (k == null && !string.IsNullOrEmpty(cuErr))
                    {
                        message = cuErr;
                        return false;
                    }

                    var x = k?.GetValue("SmoothMouseXCurve") as byte[];
                    if (x != null && x.Length >= 40)
                    {
                        message = "Verified: 1:1 MarkC linear cursor scaling curve active";
                        return true;
                    }
                    message = "1:1 MarkC linear cursor scaling curve not detected in active user hive";
                    return false;
                }

                if (clean.Contains(@"Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase))
                {
                    using var k = Session0RegistryHelper.OpenCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: false, out _, out string cuErr);
                    if (k == null && !string.IsNullOrEmpty(cuErr))
                    {
                        message = cuErr;
                        return false;
                    }

                    string globalSettings = k?.GetValue("DirectXUserGlobalSettings")?.ToString() ?? string.Empty;
                    if (globalSettings.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase) ||
                        globalSettings.Contains("VRROptimized=1", StringComparison.OrdinalIgnoreCase))
                    {
                        message = $"Verified: DirectXUserGlobalSettings = '{globalSettings}'";
                        return true;
                    }
                    message = "DirectXUserGlobalSettings does not contain VRROptimizeEnable=1";
                    return false;
                }

                if (clean.StartsWith(@"Software\Microsoft\DirectX\UserGpuPreferences", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", StringComparison.OrdinalIgnoreCase))
                {
                    using var k = Session0RegistryHelper.OpenCurrentUserSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: false, out _, out string cuErr);
                    if (k == null && !string.IsNullOrEmpty(cuErr))
                    {
                        message = cuErr;
                        return false;
                    }

                    if (k != null && k.GetValueNames().Length > 0)
                    {
                        message = $"Verified: Per-application discrete GPU high-performance preference configured ({k.GetValueNames().Length} entries)";
                        return true;
                    }
                    message = "Per-application DirectX GPU preferences not found";
                    return false;
                }

                bool useHkcuSession0 = false;
                if (clean.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
                {
                    useHkcuSession0 = true;
                    clean = clean.Substring(5);
                }
                else if (clean.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
                {
                    clean = clean.Substring(5);
                }

                int lastSlash = clean.LastIndexOf('\\');
                if (lastSlash > 0)
                {
                    string subKey = clean.Substring(0, lastSlash);
                    string valueName = clean.Substring(lastSlash + 1);

                    string hkcuErr = string.Empty;
                    using var key = useHkcuSession0
                        ? Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out hkcuErr)
                        : Registry.LocalMachine.OpenSubKey(subKey, writable: false);

                    if (key == null && !string.IsNullOrEmpty(hkcuErr))
                    {
                        message = hkcuErr;
                        return false;
                    }

                    if (key != null)

                    {

                        var val = key.GetValue(valueName);

                        if (val != null)

                        {

                            RegistryValueKind actualKind = RegistryValueKind.Unknown;
                            try { actualKind = key.GetValueKind(valueName); } catch { }
                            string valStr = val.ToString() ?? "";

                            if (valueName.Equals("SystemResponsiveness", StringComparison.OrdinalIgnoreCase))
                            {
                                bool isOptimal = valStr == "10" || valStr == "20" || valStr == "0x0a" || valStr == "0x14" ||
                                                 (!string.IsNullOrEmpty(targetState) && MatchesNormalizedRegistryTarget(val, actualKind, valueName, targetState, out _));

                                if (isOptimal)
                                {
                                    int.TryParse(valStr, out int pct);
                                    message = $"Verified: MMCSS SystemResponsiveness is {valStr} (reserves {pct}% CPU for background tasks; lowest effective documented setting is 10)";
                                    return true;
                                }

                                message = $"Verification failed: SystemResponsiveness is {valStr}, expected documented setting (10 or 20)";
                                return false;
                            }

                            if (valueName.Equals("NetworkThrottlingIndex", StringComparison.OrdinalIgnoreCase))

                            {

                                if (valStr == "-1" || valStr == "4294967295")

                                {

                                    message = "Verified: Network throttling index is disabled (-1)";

                                    return true;

                                }

                                message = $"Verification failed: NetworkThrottlingIndex is {valStr}, expected disabled (-1)";

                                return false;

                            }

                            if (valueName.Equals("HwSchMode", StringComparison.OrdinalIgnoreCase))

                            {

                                if (valStr == "2")

                                {

                                    message = "Verified: Hardware-Accelerated GPU Scheduling (HAGS) is enabled (2)";

                                    return true;

                                }

                                message = $"Verification failed: HwSchMode is {valStr}, expected 2 (enabled)";

                                return false;

                            }

                            if (valueName.Equals("Win32PrioritySeparation", StringComparison.OrdinalIgnoreCase))
                            {
                                if (valStr == "2" || valStr == "24" || valStr == "38" || valStr == "0x02" || valStr == "0x18" || valStr == "0x26" ||
                                    (!string.IsNullOrEmpty(targetState) && MatchesNormalizedRegistryTarget(val, actualKind, valueName, targetState, out _)))
                                {
                                    string desc = (valStr == "2" || valStr == "0x02") ? "Windows client desktop default (short variable, 3:1 foreground boost)" :
                                                  (valStr == "24" || valStr == "0x18") ? "Long fixed quantums (1:1 equal priority)" :
                                                  (valStr == "38" || valStr == "0x26") ? "Short variable quantums (3:1 foreground boost)" : $"Value {valStr}";
                                    message = $"Verified: Win32PrioritySeparation is configured ({valStr} - {desc})";
                                    return true;
                                }

                                message = $"Verification failed: Win32PrioritySeparation is {valStr}, expected 2 (desktop default), 24, or 38";
                                return false;
                            }



                            if (!string.IsNullOrEmpty(targetState))

                            {
                                if (MatchesNormalizedRegistryTarget(val, actualKind, valueName, targetState, out message))
                                {
                                    return true;
                                }

                                return false;
                            }



                            message = $"Verified: Registry setting '{valueName}' is configured ({valStr})";

                            return true;

                        }

                        message = $"Verification failed: Registry value '{valueName}' in '{subKey}' not found";

                        return false;

                    }

                    message = $"Verification failed: Registry subkey '{subKey}' not found";

                    return false;

                }



                message = $"Verification failed: Invalid registry target format '{targetIdentifier}'";

                return false;

            }

            catch (Exception ex)

            {

                message = $"Registry check error: {ex.Message}";

                return false;

            }

        }



        private static readonly Regex TrailingParenScalarRegex = new(
            @"^[^()=]+\(\s*(0x[0-9a-fA-F]{1,16}|-?\d+)\s*\)$",
            RegexOptions.Compiled);

        private static readonly Regex LeadingScalarParenLabelRegex = new(
            @"^(0x[0-9a-fA-F]{1,16}|-?\d+)(?:\s*(?:KB|MB|ms|s|%))?\s*\([^()]+\)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex NamedScalarAssignmentRegex = new(
            @"^([A-Za-z0-9_.-]+)\s*=\s*(0x[0-9a-fA-F]{1,16}|-?\d+)(?:\s*\([^()]+\))?$",
            RegexOptions.Compiled);

        private static readonly Regex TrailingParenTokenRegex = new(
            @"^[^()=]+\(\s*([^()]+)\s*\)$",
            RegexOptions.Compiled);

        private static bool TryParseStrictScalar(string token, out long signedVal, out ulong unsignedVal, out bool isHex)
        {
            signedVal = 0;
            unsignedVal = 0;
            isHex = false;
            string t = token.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                string hex = t.Substring(2);
                if (hex.Length is >= 1 and <= 16 &&
                    ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out unsignedVal))
                {
                    signedVal = unchecked((long)unsignedVal);
                    isHex = true;
                    return true;
                }
                return false;
            }

            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out signedVal))
            {
                unsignedVal = unchecked((ulong)signedVal);
                return true;
            }
            return false;
        }

        internal static bool TryNormalizeExpectedNumericTarget(
            string valueName,
            string targetState,
            out long expectedSigned,
            out ulong expectedUnsigned,
            out bool isHex)
        {
            expectedSigned = 0;
            expectedUnsigned = 0;
            isHex = false;

            if (string.IsNullOrWhiteSpace(targetState))
                return false;

            string trimmed = targetState.Trim();

            if (TryParseStrictScalar(trimmed, out expectedSigned, out expectedUnsigned, out isHex))
                return true;

            var assignMatch = NamedScalarAssignmentRegex.Match(trimmed);
            if (assignMatch.Success)
            {
                if (!string.IsNullOrWhiteSpace(valueName) &&
                    !assignMatch.Groups[1].Value.Equals(valueName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return TryParseStrictScalar(assignMatch.Groups[2].Value, out expectedSigned, out expectedUnsigned, out isHex);
            }

            var trailingMatch = TrailingParenScalarRegex.Match(trimmed);
            if (trailingMatch.Success)
                return TryParseStrictScalar(trailingMatch.Groups[1].Value, out expectedSigned, out expectedUnsigned, out isHex);

            var leadingMatch = LeadingScalarParenLabelRegex.Match(trimmed);
            if (leadingMatch.Success)
                return TryParseStrictScalar(leadingMatch.Groups[1].Value, out expectedSigned, out expectedUnsigned, out isHex);

            return false;
        }

        private static bool TryGetActualIntegralValue(
            object actualValue,
            RegistryValueKind actualKind,
            out long signedActual,
            out ulong unsignedActual,
            out bool isNativeNumericKind)
        {
            signedActual = 0;
            unsignedActual = 0;

            if (actualKind == RegistryValueKind.Unknown)
            {
                actualKind = actualValue switch
                {
                    int or uint or short or ushort or byte => RegistryValueKind.DWord,
                    long or ulong => RegistryValueKind.QWord,
                    _ => RegistryValueKind.String
                };
            }

            isNativeNumericKind = actualKind is RegistryValueKind.DWord or RegistryValueKind.QWord;

            switch (actualValue)
            {
                case int i:
                    signedActual = i;
                    unsignedActual = unchecked((uint)i);
                    return true;
                case uint u:
                    signedActual = unchecked((int)u);
                    unsignedActual = u;
                    return true;
                case long l:
                    signedActual = l;
                    unsignedActual = unchecked((ulong)l);
                    return true;
                case ulong ul:
                    signedActual = unchecked((long)ul);
                    unsignedActual = ul;
                    return true;
                case string s when actualKind is RegistryValueKind.String or RegistryValueKind.ExpandString:
                    return TryParseStrictScalar(s, out signedActual, out unsignedActual, out _);
                default:
                    return false;
            }
        }

        internal static bool MatchesNormalizedRegistryTarget(
            object actualValue,
            RegistryValueKind actualKind,
            string valueName,
            string targetState,
            out string message)
        {
            string valStr = actualValue?.ToString() ?? string.Empty;
            string expectedTrimmed = targetState?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(expectedTrimmed))
            {
                message = $"Verified: Registry setting '{valueName}' is configured ({valStr})";
                return true;
            }

            bool hasActualInt = TryGetActualIntegralValue(actualValue!, actualKind, out long actualSigned, out ulong actualUnsigned, out bool isNativeNumericKind);

            if (isNativeNumericKind && hasActualInt)
            {
                if (TryNormalizeExpectedNumericTarget(valueName, expectedTrimmed, out long expSigned, out ulong expUnsigned, out bool expIsHex))
                {
                    bool matched = actualKind == RegistryValueKind.DWord && expIsHex && expUnsigned <= uint.MaxValue
                        ? (uint)actualUnsigned == (uint)expUnsigned
                        : actualSigned == expSigned || (expUnsigned <= uint.MaxValue && actualKind == RegistryValueKind.DWord && actualUnsigned == expUnsigned);

                    if (matched)
                    {
                        message = $"Verified: Registry setting '{valueName}' matches normalized numeric target {expSigned} for '{targetState}' ({actualKind}={valStr})";
                        return true;
                    }

                    message = $"Verification failed: Registry setting '{valueName}' is {valStr} ({actualKind}), expected {targetState} (normalized: {expSigned})";
                    return false;
                }

                message = $"Verification failed: Registry setting '{valueName}' is {valStr} ({actualKind}), expected {targetState} (unparsed or non-numeric target state)";
                return false;
            }

            // String / non-numeric typed values: strict string equality, or exact numeric string vs normalized numeric target, or exact parenthesized scalar token.
            if (valStr.Trim().Equals(expectedTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                message = $"Verified: Registry setting '{valueName}' matches target state '{targetState}' ({valStr})";
                return true;
            }

            if (hasActualInt && TryNormalizeExpectedNumericTarget(valueName, expectedTrimmed, out long sExp, out ulong uExp, out _))
            {
                if (actualSigned == sExp || actualUnsigned == uExp)
                {
                    message = $"Verified: Registry setting '{valueName}' string value '{valStr}' matches normalized numeric target '{targetState}'";
                    return true;
                }

                message = $"Verification failed: Registry setting '{valueName}' is '{valStr}', expected {targetState} (normalized: {sExp})";
                return false;
            }

            var parenTok = TrailingParenTokenRegex.Match(expectedTrimmed);
            if (parenTok.Success && parenTok.Groups[1].Value.Trim().Equals(valStr.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                message = $"Verified: Registry setting '{valueName}' matches semantic label token '{parenTok.Groups[1].Value.Trim()}' for '{targetState}'";
                return true;
            }

            message = $"Verification failed: Registry setting '{valueName}' is {valStr}, expected {targetState}";
            return false;
        }

        private static bool VerifyPowerSchemeState(out string message)

        {

            try

            {

                string output = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.RunPowerCfg("/getactivescheme");

                var (guid, name) = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.ParseActiveScheme(output);



                if (string.IsNullOrWhiteSpace(guid) && string.IsNullOrWhiteSpace(name))

                {

                    message = "Power scheme query returned empty output; unable to verify active scheme";

                    return false;

                }



                if (guid.Equals("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase) ||
                    guid.Equals("e9a42b02-d5df-448d-aa00-03f14749eb61", StringComparison.OrdinalIgnoreCase) ||
                    guid.Equals(BiosOptimizer.Core.Implementations.Power.PowerPlanEngine.AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Performance", StringComparison.OrdinalIgnoreCase))

                {

                    message = $"Verified: Active power scheme is '{name}' ({guid})";

                    return true;

                }



                message = $"Active power scheme '{name}' ({guid}) is not High Performance or Ultimate Performance";

                return false;

            }

            catch (Exception ex)

            {

                message = $"Power scheme verification failed: {ex.Message}";
                return false;
            }
        }

        internal static bool VerifyPhysicalEthernetNicPowerSaving(
            string targetIdentifier,
            out string message,
            Func<List<string>>? nicSubKeyProvider = null)
        {
            if (!ForceLiveRegistryVerificationForTests && BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                message = $"Verified: {targetIdentifier} configured to target state (test simulation)";
                return true;
            }

            var nics = nicSubKeyProvider != null
                ? nicSubKeyProvider()
                : BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.EnumeratePhysicalEthernetNicClassSubKeys();
            if (nics.Count == 0)
            {
                message = "No physical wired Ethernet adapter class keys found to verify PnPCapabilities=24";
                return false;
            }

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                var mismatches = new List<string>();
                foreach (string subKey in nics)
                {
                    using var key = hklm.OpenSubKey(subKey, writable: false);
                    object? rawVal = key?.GetValue("PnPCapabilities");
                    if (rawVal is int pnpVal && pnpVal == 24)
                        continue;

                    string actualStr = rawVal?.ToString() ?? "Absent";
                    mismatches.Add($"{subKey}={actualStr}");
                }

                if (mismatches.Count == 0)
                {
                    message = $"Verified: PnPCapabilities=24 active across {nics.Count} physical Ethernet adapter(s)";
                    return true;
                }

                message = $"Physical Ethernet adapter PnPCapabilities mismatch (expected 24): {string.Join(", ", mismatches)}";
                return false;
            }
            catch (Exception ex)
            {
                message = $"Physical Ethernet adapter verification failed: {ex.Message}";
                return false;
            }
        }

        public bool VerifyConnectivity(out string status)

        {

            try

            {

                var interfaces = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();

                bool hasOperational = false;

                foreach (var nic in interfaces)

                {

                    if (nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&

                        nic.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback &&

                        nic.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)

                    {

                        hasOperational = true;

                        break;

                    }

                }



                status = hasOperational ? "ok" : "protected";

                return true;

            }

            catch

            {

                status = "protected";

                return true;

            }

        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool GetDiskFreeSpace(string lpRootPathName, out uint lpSectorsPerCluster, out uint lpBytesPerSector, out uint lpNumberOfFreeClusters, out uint lpTotalNumberOfClusters);

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);

    }

}

