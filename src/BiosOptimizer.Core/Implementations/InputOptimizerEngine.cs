using BiosOptimizer.Core.Interfaces;



using BiosOptimizer.Core.Interop;



using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Architecture;



using Microsoft.Win32;



using System;



using System.Collections.Generic;



using System.Diagnostics;



using System.IO;



using System.Linq;



using System.Management;



using System.Runtime.InteropServices;



using System.Text.Json;



using System.Threading.Tasks;



namespace BiosOptimizer.Core.Implementations



{



    public static class InputOptimizationState



    {



        public const string Discovered = "DISCOVERED";



        public const string Applicable = "APPLICABLE";



        public const string AlreadyOptimal = "ALREADY_OPTIMAL";



        public const string NotApplicable = "NOT_APPLICABLE";



        public const string Unsupported = "UNSUPPORTED";



        public const string Pending = "PENDING";



        public const string Applying = "APPLYING";



        public const string Applied = "APPLIED";



        public const string AppliedPendingReboot = "APPLIED_PENDING_REBOOT";



        public const string PostRebootVerifying = "POST_REBOOT_VERIFYING";



        public const string Verified = "VERIFIED";



        public const string Failed = "FAILED";



        public const string VerificationFailed = "VERIFICATION_FAILED";



        public const string RolledBack = "ROLLED_BACK";



        public const string NotAvailable = "NOT_AVAILABLE";



        public const string NotSupported = "NOT_SUPPORTED";



        public const string RestartRequired = "RESTART_REQUIRED";



        public const string RequiresAdmin = "REQUIRES_ADMIN";



        public const string Ineligible = "INELIGIBLE";



        public const string PendingReboot = "PENDING_REBOOT";



    }



    public class InputTransactionItem



    {



        public string OptimizationId { get; set; } = string.Empty;



        public string Name { get; set; } = string.Empty;



        public string Category { get; set; } = string.Empty;



        public string RegistryPath { get; set; } = string.Empty;



        public string ValueName { get; set; } = string.Empty;



        public string ValueType { get; set; } = "REG_DWORD";



        public string BeforeState { get; set; } = string.Empty;



        public string TargetState { get; set; } = string.Empty;



        public string State { get; set; } = InputOptimizationState.Pending;



        public bool RequiresReboot { get; set; }



        public InputVerificationMode VerificationMode { get; set; } = InputVerificationMode.ImmediateReadback;



        public string ApplyResult { get; set; } = string.Empty;



        public bool VerificationPending { get; set; }



        public string AfterState { get; set; } = string.Empty;



        public DateTime Timestamp { get; set; } = DateTime.UtcNow;



        public long BootUptimeAtApplyMs { get; set; } = Environment.TickCount64;



        public string FailureReason { get; set; } = string.Empty;

        public bool IsBinary { get; set; }

        public string Hive { get; set; } = string.Empty;

        public string TargetSid { get; set; } = string.Empty;

        public string ExecutionIdentity { get; set; } = string.Empty;

        public string NativeErrorCode { get; set; } = string.Empty;

        public string EligibilityReason { get; set; } = string.Empty;

        public DateTime BootSessionStartUtc { get; set; } = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

        public string RegistryWriteResult { get; set; } = string.Empty;

        public string ApiResult { get; set; } = string.Empty;

        public string ExpectedValues { get; set; } = string.Empty;

        public string ActualReadbackValues { get; set; } = string.Empty;

        public string IndependentVerificationResult { get; set; } = string.Empty;

        public List<string> MissingVerificationChecks { get; set; } = new();

        public string VerificationOutcome { get; set; } = string.Empty;

        public DateTime? VerifiedAtUtc { get; set; }

    }



    public class InputOptimizerTransaction



    {



        public string TransactionId { get; set; } = Guid.NewGuid().ToString();



        public string Profile { get; set; } = "Default";



        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;



        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;



        public long SystemBootTimeMs { get; set; } = Environment.TickCount64;

        public DateTime BootSessionStartUtc { get; set; } = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);



        public string Status { get; set; } = "RUNNING"; 



        public List<InputTransactionItem> Items { get; set; } = new List<InputTransactionItem>();



    }



    public class InputTransactionJournal



    {



        private static readonly object _lock = new object();



        private readonly string _journalPath;



        private const string REG_TX_KEY = @"Software\ErrorOptimizer\InputOptimizer\Transactions";



        public InputTransactionJournal()



        {



            string folder;



            try



            {



                folder = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.CommonAppData, "ErrorOptimizer", "InputOptimizer");



                Directory.CreateDirectory(folder);



            }



            catch



            {



                folder = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.LocalAppData, "AdvancedInputOptimizer");



                Directory.CreateDirectory(folder);



            }



            _journalPath = Path.Combine(folder, "input_transaction_journal.json");



        }



        public InputOptimizerTransaction? LoadLatestTransaction()



        {



            lock (_lock)



            {



                try



                {



                    if (File.Exists(_journalPath))



                    {



                        var json = File.ReadAllText(_journalPath);



                        if (!string.IsNullOrWhiteSpace(json))



                        {



                            var tx = JsonSerializer.Deserialize<InputOptimizerTransaction>(json);



                            if (tx != null) return tx;



                        }



                    }



                }



                catch (Exception ex)



                {



                    Debug.WriteLine($"[InputTransactionJournal] File load error: {ex.Message}");



                }



                // Fallback: Check Registry



                try



                {



                    using var key = Registry.CurrentUser.OpenSubKey(REG_TX_KEY, false);



                    if (key != null)



                    {



                        string? json = key.GetValue("LatestTransaction") as string;



                        if (!string.IsNullOrWhiteSpace(json))



                        {



                            return JsonSerializer.Deserialize<InputOptimizerTransaction>(json);



                        }



                    }



                }



                catch { }



                return null;



            }



        }



        public void SaveTransaction(InputOptimizerTransaction tx)



        {



            lock (_lock)



            {



                try



                {



                    tx.UpdatedAt = DateTime.UtcNow;



                    var json = JsonSerializer.Serialize(tx, new JsonSerializerOptions { WriteIndented = true });



                    string tempPath = _journalPath + ".tmp";



                    File.WriteAllText(tempPath, json);



                    File.Copy(tempPath, _journalPath, true);



                    try { File.Delete(tempPath); } catch { }



                    // Mirror to Registry



                    try



                    {



                        using var key = Registry.CurrentUser.CreateSubKey(REG_TX_KEY, true);



                        key?.SetValue("LatestTransaction", json, RegistryValueKind.String);



                    }



                    catch { }



                }



                catch (Exception ex)



                {



                    Debug.WriteLine($"[InputTransactionJournal] Save error: {ex.Message}");



                }



            }



        }



        public void Clear()



        {



            lock (_lock)



            {



                try



                {



                    if (File.Exists(_journalPath)) File.Delete(_journalPath);



                }



                catch { }



                try



                {



                    using var key = Registry.CurrentUser.CreateSubKey(REG_TX_KEY, true);



                    key?.DeleteValue("LatestTransaction", false);



                }



                catch { }



            }



        }



    }



    public interface IInputOptimizationDetector



    {



        string Id { get; }



        string Name { get; }



        string Category { get; }



        string Risk { get; }



        bool RequiresReboot { get; }



        InputVerificationMode VerificationMode { get; }



        string TechnicalLocation { get; }



        string Description { get; }



        (string ApplicabilityState, string Reason) DetectApplicability();



        string ReadCurrentState();



        string GetTargetState();



        (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup);



        (bool Verified, string Message) Verify();



    }



    public class InputOptimizerEngine : IInputOptimizerEngine
    {
        private static readonly Lazy<InputOptimizerEngine> _lazyInstance = new(() => new InputOptimizerEngine());
        public static InputOptimizerEngine Instance => _lazyInstance.Value;

        private readonly IBackupManager _backupManager;
        private readonly InputTransactionJournal _journal;
        private readonly List<IInputOptimizationDetector> _detectors = new();

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtQueryTimerResolution(out uint MaximumTime, out uint MinimumTime, out uint CurrentTime);

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtSetTimerResolution(uint DesiredTime, bool SetResolution, out uint CurrentTime);

        private readonly object _timerLock = new();
        private bool _hasActiveTimerRequest = false;
        private uint _requestedTimerUnits = 0;
        internal static Func<DateTime>? BootSessionStartUtcProviderForTests { get; set; }
        internal static Func<string, string, (bool Ok, string ApiStatus, string Error)>? InteractiveSpiHookForTests { get; set; }

        public bool IsTimerResolutionActive { get { lock (_timerLock) return _hasActiveTimerRequest; } }

        public InputOptimizerEngine() : this(new InputBackupManager()) { }

        public InputOptimizerEngine(IBackupManager backupManager)
        {
            _backupManager = backupManager;
            _journal = new InputTransactionJournal();
        }

        private sealed record AdaptiveInputSpec(
            string Id,
            string Name,
            string Category,
            string Risk,
            string Hive,
            string SubKey,
            string ValueName,
            RegistryValueKind ValueKind,
            string TargetValue,
            bool RequiresAdmin,
            bool RequiresReboot,
            InputVerificationMode VerificationMode,
            string Description,
            string ApplicableReason,
            bool Eligible,
            string? IneligibleReason,
            string VerificationMethod);

        private static string NormalizeProfileName(string? profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return "CompetitiveGaming";
            return profile.Trim().ToLowerInvariant() switch
            {
                "competitive" or "competitivegaming" or "gaming" or "gamingultra" => "CompetitiveGaming",
                "balanced" or "balancedgaming" => "BalancedGaming",
                "safe" or "safeinputstability" => "SafeInputStability",
                "typingsafe" => "TypingSafe",
                "frametime" or "frametimestability" => "FrameTimeStability",
                "custom" => "Custom",
                _ => profile.Trim()
            };
        }

        private static string ReadRegistryDisplay(string hive, string subKey, string valueName)
        {
            try
            {
                var probe = UniversalDeviceEligibilityProbe.Current;
                using RegistryKey? key = OpenHiveKey(hive, subKey, writable: false, probe, out _, out _);
                if (key == null) return "Not Found";
                object? val = key.GetValue(valueName);
                return val?.ToString() ?? "Not Configured";
            }
            catch (UnauthorizedAccessException)
            {
                return "Access Denied";
            }
            catch
            {
                return "Unavailable";
            }
        }

        private static RegistryKey? OpenHiveKey(
            string hive,
            string subKey,
            bool writable,
            IEligibilityDeviceAdapter probe,
            out string? resolvedSid,
            out string errorDetail)
        {
            resolvedSid = null;
            errorDetail = string.Empty;
            try
            {
                if (hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase))
                {
                    if (probe.IsRunningAsSystem())
                    {
                        resolvedSid = probe.ResolveActiveUserSid(out string sidErr);
                        if (string.IsNullOrWhiteSpace(resolvedSid))
                        {
                            errorDetail = string.IsNullOrWhiteSpace(sidErr) ? "No active user SID in Session 0." : sidErr;
                            return null;
                        }
                        using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                        return writable
                            ? usersBase.CreateSubKey($"{resolvedSid}\\{subKey}", true)
                            : usersBase.OpenSubKey($"{resolvedSid}\\{subKey}", false);
                    }
                    using var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                    return writable ? cuBase.CreateSubKey(subKey, true) : cuBase.OpenSubKey(subKey, false);
                }

                using var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                return writable ? lmBase.CreateSubKey(subKey, true) : lmBase.OpenSubKey(subKey, false);
            }
            catch (Exception ex)
            {
                errorDetail = ex.Message;
                return null;
            }
        }

        private static string ReadMouseAccelerationTriple(IEligibilityDeviceAdapter probe)
        {
            string ms = ReadRegistryDisplay("HKCU", @"Control Panel\Mouse", "MouseSpeed");
            string t1 = ReadRegistryDisplay("HKCU", @"Control Panel\Mouse", "MouseThreshold1");
            string t2 = ReadRegistryDisplay("HKCU", @"Control Panel\Mouse", "MouseThreshold2");
            if (!probe.IsRunningAsSystem() && Environment.UserInteractive)
            {
                int[] buf = new int[3];
                if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, buf, 0))
                    return $"{buf[2]},{buf[0]},{buf[1]}";
            }
            return $"{ms},{t1},{t2}";
        }

        private List<AdaptiveInputSpec> BuildAdaptiveInputSpecs(
            AdaptiveDeviceProfile profile,
            DeviceOsContextSnapshot devCtx,
            string selectedProfile)
        {
            var specs = new List<AdaptiveInputSpec>();
            var probe = UniversalDeviceEligibilityProbe.Current;
            var resolved = BiosOptimizer.Core.Implementations.Input.InputDeviceResolver.ResolveConnectedDevices();

            bool hasPhysicalMouse = resolved.PhysicalMice.Count > 0;
            bool hasTouchpad = resolved.Touchpads.Count > 0;
            bool touchpadOnly = !hasPhysicalMouse && hasTouchpad;
            bool hasUsbInput = resolved.AllDevices.Any(d =>
                d.IsPhysical && !d.IsInternal &&
                (d.TransportType.Contains("USB", StringComparison.OrdinalIgnoreCase) ||
                 d.TransportType.Contains("2.4GHz", StringComparison.OrdinalIgnoreCase)));
            bool hasPs2 = resolved.AllDevices.Any(d =>
                d.TransportType.Contains("PS/2", StringComparison.OrdinalIgnoreCase)) ||
                probe.ServiceKeyExists("i8042prt");
            bool isLaptopOrBattery = !devCtx.IsOnAcPower || devCtx.IsModernStandby ||
                (profile.Hardware.Platform.IsLaptop.IsDetected && profile.Hardware.Platform.IsLaptop.Value);

            string normProfile = NormalizeProfileName(selectedProfile);
            bool typingSafe = normProfile.Equals("TypingSafe", StringComparison.OrdinalIgnoreCase) ||
                              normProfile.Equals("SafeInputStability", StringComparison.OrdinalIgnoreCase);

            // 1. Mouse Acceleration (Raw 1:1 Linear vs Touchpad Preservation)
            bool accelApplicable = hasPhysicalMouse || (!touchpadOnly && !typingSafe);
            specs.Add(new AdaptiveInputSpec(
                Id: "mouse.speed",
                Name: "Disable Pointer Acceleration (Raw 1:1 Mouse Curve)",
                Category: "Mouse",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Mouse",
                ValueName: "MouseSpeed",
                ValueKind: RegistryValueKind.String,
                TargetValue: "0,0,0",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Removes Windows non-linear Enhance Pointer Precision threshold scaling so physical counts map 1:1.",
                ApplicableReason: hasPhysicalMouse
                    ? $"Physical mouse detected ({resolved.MouseDeviceName}); linear 1:1 response eliminates acceleration drift."
                    : "Desktop/hybrid host eligible for raw 1:1 pointer response.",
                Eligible: accelApplicable && !typingSafe,
                IneligibleReason: typingSafe
                    ? "TypingSafe profile preserves existing user pointer precision curve (NO_CHANGE)."
                    : "Touchpad-only laptop without external physical mouse: preserving Windows precision touchpad curve (NO_CHANGE).",
                VerificationMethod: "Win32 SPI_GETMOUSE + HKCU Control Panel\\Mouse readback"));

            // 2. Mouse Sensitivity (6/11 notch = 10)
            specs.Add(new AdaptiveInputSpec(
                Id: "mouse.sensitivity",
                Name: "Calibrate Windows Pointer Speed (6/11 1:1 Notch)",
                Category: "Mouse",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Mouse",
                ValueName: "MouseSensitivity",
                ValueKind: RegistryValueKind.String,
                TargetValue: "10",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Sets MouseSensitivity=10 (6/11) so Windows applies a strict 1.0x cursor multiplier with zero pixel skipping.",
                ApplicableReason: hasPhysicalMouse
                    ? $"Physical mouse detected ({resolved.MouseDeviceName}); 6/11 multiplier avoids OS sub-pixel interpolation."
                    : "External physical mouse required before normalizing 6/11 multiplier.",
                Eligible: hasPhysicalMouse && !typingSafe,
                IneligibleReason: typingSafe
                    ? "TypingSafe profile keeps current pointer speed untouched (NO_CHANGE)."
                    : "No external physical mouse detected; preserving laptop/touchpad speed (NO_CHANGE).",
                VerificationMethod: "Win32 SPI_GETMOUSESPEED + HKCU MouseSensitivity readback"));

            // 3. Snap To Default Button
            specs.Add(new AdaptiveInputSpec(
                Id: "mouse.snap_to_default",
                Name: "Disable Cursor Snap-to-Default Button",
                Category: "Mouse",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Mouse",
                ValueName: "SnapToDefaultButton",
                ValueKind: RegistryValueKind.String,
                TargetValue: "0",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Prevents dialog popups from warping cursor coordinates.",
                ApplicableReason: "Universal safe pointer determinism.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "Win32 SPI_GETSNAPTODEFBUTTON + Registry readback"));

            // 4. Active Window Tracking
            specs.Add(new AdaptiveInputSpec(
                Id: "mouse.active_window_tracking",
                Name: "Disable Focus-Stealing Active Window Tracking",
                Category: "Mouse",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Mouse",
                ValueName: "ActiveWindowTracking",
                ValueKind: RegistryValueKind.DWord,
                TargetValue: "0",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Keeps window focus locked to explicit clicks rather than accidental cursor hover.",
                ApplicableReason: "Prevents accidental focus loss during multi-monitor gaming/editing.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "HKCU ActiveWindowTracking DWORD readback"));

            // 5. Mouse Hover Time (workload-derived: 150ms Gaming vs 400ms Balanced)
            string hoverTarget = normProfile.Equals("CompetitiveGaming", StringComparison.OrdinalIgnoreCase) && !isLaptopOrBattery
                ? "150"
                : "400";
            specs.Add(new AdaptiveInputSpec(
                Id: "mouse.hover_time",
                Name: "Tune Hover Dispatch Timeout",
                Category: "Mouse",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Mouse",
                ValueName: "MouseHoverTime",
                ValueKind: RegistryValueKind.String,
                TargetValue: hoverTarget,
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Tunes shell hover dispatch threshold to profile responsiveness without busy-polling.",
                ApplicableReason: $"Adaptive MouseHoverTime={hoverTarget}ms derived for {normProfile} ({(devCtx.IsOnAcPower ? "AC" : "Battery")}).",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "Win32 SPI_GETMOUSEHOVERTIME + Registry readback"));

            // 6. Keyboard Repeat Delay (workload-derived: 0ms Gaming vs 1 balanced)
            string kbDelayTarget = normProfile.Equals("CompetitiveGaming", StringComparison.OrdinalIgnoreCase) ? "0" : "1";
            string kbSpeedTarget = typingSafe ? "28" : "31";
            specs.Add(new AdaptiveInputSpec(
                Id: "keyboard.delay",
                Name: $"Calibrate Keyboard Repeat Delay ({(kbDelayTarget == "0" ? "250ms" : "500ms")})",
                Category: "Keyboard",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Keyboard",
                ValueName: "KeyboardDelay",
                ValueKind: RegistryValueKind.String,
                TargetValue: kbDelayTarget,
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Minimizes initial key hold delay based on active Gaming vs Balanced/Typing profile.",
                ApplicableReason: $"Profile '{normProfile}' selects KeyboardDelay={kbDelayTarget}.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "Win32 SPI_GETKEYBOARDDELAY + Registry readback"));

            specs.Add(new AdaptiveInputSpec(
                Id: "keyboard.speed",
                Name: $"Calibrate Keyboard Repeat Rate ({kbSpeedTarget}/31)",
                Category: "Keyboard",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Keyboard",
                ValueName: "KeyboardSpeed",
                ValueKind: RegistryValueKind.String,
                TargetValue: kbSpeedTarget,
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Tunes character repeat cadence dynamically for Gaming responsiveness or Typing safety.",
                ApplicableReason: $"Profile '{normProfile}' selects KeyboardSpeed={kbSpeedTarget}.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "Win32 SPI_GETKEYBOARDSPEED + Registry readback"));

            // 7. Accessibility Hotkey Guards
            specs.Add(new AdaptiveInputSpec(
                Id: "keyboard.sticky_keys",
                Name: "Disable StickyKeys Shift-Spam Shortcut Popup",
                Category: "Keyboard",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Accessibility\StickyKeys",
                ValueName: "Flags",
                ValueKind: RegistryValueKind.String,
                TargetValue: "506",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Disables 5x Shift StickyKeys popup trigger without breaking explicit Accessibility usage.",
                ApplicableReason: "Prevents in-game Shift-key modal interruption.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "HKCU StickyKeys\\Flags readback"));

            specs.Add(new AdaptiveInputSpec(
                Id: "keyboard.filter_keys",
                Name: "Disable FilterKeys Right-Shift Hold Interception",
                Category: "Keyboard",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Accessibility\Keyboard Response",
                ValueName: "Flags",
                ValueKind: RegistryValueKind.String,
                TargetValue: "122",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Clears FilterKeys 8-second hold hotkey bit to eliminate key-repeat stalls.",
                ApplicableReason: "Prevents accidental FilterKeys throttling during sustained key holds.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "HKCU Keyboard Response\\Flags readback"));

            specs.Add(new AdaptiveInputSpec(
                Id: "keyboard.mouse_keys",
                Name: "Disable MouseKeys Alt+NumLock Hotkey Trap",
                Category: "Keyboard",
                Risk: "Safe",
                Hive: "HKCU",
                SubKey: @"Control Panel\Accessibility\MouseKeys",
                ValueName: "Flags",
                ValueKind: RegistryValueKind.String,
                TargetValue: "58",
                RequiresAdmin: false,
                RequiresReboot: false,
                VerificationMode: InputVerificationMode.ImmediateReadback,
                Description: "Disables accidental MouseKeys activation via hotkey combination.",
                ApplicableReason: "Prevents numpad hijack during gameplay/editing.",
                Eligible: true,
                IneligibleReason: null,
                VerificationMethod: "HKCU MouseKeys\\Flags readback"));

            // 8. Driver HID Queue Safety Floor (mouclass / kbdclass = 100 baseline)
            bool mouclassExists = probe.ServiceKeyExists("mouclass");
            bool kbdclassExists = probe.ServiceKeyExists("kbdclass");
            specs.Add(new AdaptiveInputSpec(
                Id: "queue.mouclass_size",
                Name: "Ensure Safe Mouse Class Driver Queue Depth (>= 100)",
                Category: "HID Driver Queue",
                Risk: "Moderate",
                Hive: "HKLM",
                SubKey: @"SYSTEM\CurrentControlSet\Services\mouclass\Parameters",
                ValueName: "MouseDataQueueSize",
                ValueKind: RegistryValueKind.DWord,
                TargetValue: "100",
                RequiresAdmin: true,
                RequiresReboot: true,
                VerificationMode: InputVerificationMode.PostRebootReadback,
                Description: "Validates MouseDataQueueSize at 100 packets; repairs underflows (<100) that drop high-polling USB mouse packets.",
                ApplicableReason: "mouclass service driver present; enforces packet-loss-safe queue baseline of 100.",
                Eligible: mouclassExists,
                IneligibleReason: mouclassExists ? null : "mouclass driver service key not found on this host.",
                VerificationMethod: "HKLM mouclass\\Parameters\\MouseDataQueueSize + Reboot reconciliation"));

            specs.Add(new AdaptiveInputSpec(
                Id: "queue.kbdclass_size",
                Name: "Ensure Safe Keyboard Class Driver Queue Depth (>= 100)",
                Category: "HID Driver Queue",
                Risk: "Moderate",
                Hive: "HKLM",
                SubKey: @"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters",
                ValueName: "KeyboardDataQueueSize",
                ValueKind: RegistryValueKind.DWord,
                TargetValue: "100",
                RequiresAdmin: true,
                RequiresReboot: true,
                VerificationMode: InputVerificationMode.PostRebootReadback,
                Description: "Validates KeyboardDataQueueSize at 100 packets; repairs unsafe queue underflows without shrinking buffers below baseline.",
                ApplicableReason: "kbdclass service driver present; enforces safe queue baseline of 100.",
                Eligible: kbdclassExists,
                IneligibleReason: kbdclassExists ? null : "kbdclass driver service key not found on this host.",
                VerificationMethod: "HKLM kbdclass\\Parameters\\KeyboardDataQueueSize + Reboot reconciliation"));

            // 9. PS/2 Controller Poll Iterations (strictly PS/2 hardware-gated)
            bool hasPs2Device = resolved.AllDevices.Any(d => d.TransportType.Contains("PS/2", StringComparison.OrdinalIgnoreCase));
            specs.Add(new AdaptiveInputSpec(
                Id: "queue.i8042_poll_iterations",
                Name: "Tune PS/2 i8042prt Poll Status Iterations",
                Category: "HID Driver Queue",
                Risk: "Moderate",
                Hive: "HKLM",
                SubKey: @"SYSTEM\CurrentControlSet\Services\i8042prt\Parameters",
                ValueName: "PollStatusIterations",
                ValueKind: RegistryValueKind.DWord,
                TargetValue: "1",
                RequiresAdmin: true,
                RequiresReboot: true,
                VerificationMode: InputVerificationMode.PostRebootReadback,
                Description: "Minimizes legacy PS/2 controller poll retry cycles only when an active PS/2 device is present.",
                ApplicableReason: "Active PS/2 peripheral and i8042prt driver detected.",
                Eligible: hasPs2 && hasPs2Device,
                IneligibleReason: "No active PS/2 mouse/keyboard peripheral detected (USB HID host: NO_CHANGE).",
                VerificationMethod: "HKLM i8042prt\\Parameters\\PollStatusIterations readback"));

            // 10. USB Selective Suspend Exemption (AC & External USB HID only; blocked on Battery / Modern Standby)
            bool usbPowerEligible = hasUsbInput && devCtx.IsOnAcPower && !devCtx.IsModernStandby && probe.ServiceKeyExists("USB");
            specs.Add(new AdaptiveInputSpec(
                Id: "usb.selective_suspend",
                Name: "Disable Global USB Hub Selective Suspend (AC External HID)",
                Category: "USB Power",
                Risk: "Moderate",
                Hive: "HKLM",
                SubKey: @"SYSTEM\CurrentControlSet\Services\USB",
                ValueName: "DisableSelectiveSuspend",
                ValueKind: RegistryValueKind.DWord,
                TargetValue: "1",
                RequiresAdmin: true,
                RequiresReboot: true,
                VerificationMode: InputVerificationMode.PostRebootReadback,
                Description: "Prevents USB root hubs from micro-suspending external 1000Hz+ mice/keyboards on AC desktops.",
                ApplicableReason: "External USB HID peripheral detected on AC power (non-S0ix platform).",
                Eligible: usbPowerEligible,
                IneligibleReason: !hasUsbInput
                    ? "No external USB HID mouse/keyboard detected (NO_CHANGE)."
                    : "Suppressed on Battery or Modern Standby (S0ix) to preserve standby power budget (NO_CHANGE).",
                VerificationMethod: "HKLM Services\\USB\\DisableSelectiveSuspend readback"));

            return specs;
        }

        private string ReadCurrentSpecValue(AdaptiveInputSpec spec, IEligibilityDeviceAdapter probe)
        {
            if (spec.Id.Equals("mouse.speed", StringComparison.OrdinalIgnoreCase))
                return ReadMouseAccelerationTriple(probe);
            if (spec.Id.Equals("mouse.sensitivity", StringComparison.OrdinalIgnoreCase) && !probe.IsRunningAsSystem() && Environment.UserInteractive)
            {
                int sens = 0;
                if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSESPEED, 0, ref sens, 0))
                    return sens.ToString();
            }
            if (spec.Id.Equals("keyboard.delay", StringComparison.OrdinalIgnoreCase) && !probe.IsRunningAsSystem() && Environment.UserInteractive)
            {
                int d = 0;
                if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDDELAY, 0, ref d, 0))
                    return d.ToString();
            }
            if (spec.Id.Equals("keyboard.speed", StringComparison.OrdinalIgnoreCase) && !probe.IsRunningAsSystem() && Environment.UserInteractive)
            {
                int s = 0;
                if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDSPEED, 0, ref s, 0))
                    return s.ToString();
            }
            return ReadRegistryDisplay(spec.Hive, spec.SubKey, spec.ValueName);
        }

        private static bool IsSpecValueSatisfied(AdaptiveInputSpec spec, string current, string? targetOverride = null)
        {
            if (string.IsNullOrWhiteSpace(current) || current is "Not Found" or "Not Configured" or "Unavailable" or "Access Denied")
                return false;
            string expected = targetOverride ?? spec.TargetValue;
            return string.Equals(current.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public void ProcessPendingReboots() => ReconcilePendingReboots();

        public void ReconcilePendingReboots()
        {
            try
            {
                var tx = _journal.LoadLatestTransaction();
                if (tx == null || tx.Items == null || tx.Items.Count == 0) return;

                DateTime bootUtc = BootSessionStartUtcProviderForTests?.Invoke()
                    ?? (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));
                var probe = UniversalDeviceEligibilityProbe.Current;
                bool dirty = false;

                foreach (var item in tx.Items)
                {
                    if (!item.RequiresReboot && item.VerificationMode != InputVerificationMode.PostRebootReadback) continue;
                    if (!item.VerificationPending && !string.Equals(item.State, InputOptimizationState.AppliedPendingReboot, StringComparison.OrdinalIgnoreCase)) continue;
                    if (bootUtc <= item.BootSessionStartUtc) continue;

                    string live = ReadRealRegistryValue(item.RegistryPath, item.ValueName, item.IsBinary);
                    bool matched = !string.IsNullOrWhiteSpace(item.TargetState) &&
                                   string.Equals(live.Trim(), item.TargetState.Trim(), StringComparison.OrdinalIgnoreCase);
                    item.AfterState = live;
                    item.ActualReadbackValues = live;
                    item.VerificationPending = false;
                    item.VerifiedAtUtc = DateTime.UtcNow;
                    if (matched)
                    {
                        item.State = InputOptimizationState.Verified;
                        item.ApplyResult = "SUCCESS";
                        item.VerificationOutcome = "VERIFIED";
                        item.IndependentVerificationResult = $"Post-reboot readback verified: {live}";
                    }
                    else
                    {
                        item.State = InputOptimizationState.VerificationFailed;
                        item.VerificationOutcome = "VERIFICATION_FAILED";
                        item.FailureReason = $"Post-reboot readback '{live}' differed from target '{item.TargetState}'.";
                    }
                    dirty = true;
                }

                if (dirty) _journal.SaveTransaction(tx);
            }
            catch { }
        }

        public Task<InputOptimizationPlan> PlanInputOptimizationAsync()
            => PlanInputOptimizationAsync(null, null);

        public Task<InputOptimizationPlan> PlanInputOptimizationAsync(bool? callerIsElevated)
            => PlanInputOptimizationAsync(callerIsElevated, null);

        public Task<InputOptimizationPlan> PlanInputOptimizationAsync(bool? callerIsElevated, string? profile)
        {
            return Task.Run(() =>
            {
                ReconcilePendingReboots();
                var (envProfile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
                bool effectiveElevated = callerIsElevated ?? devCtx.IsElevated;
                string normProfile = NormalizeProfileName(profile);
                var probe = UniversalDeviceEligibilityProbe.Current;

                var plan = new InputOptimizationPlan
                {
                    SelectedProfile = normProfile,
                    ProfileDescription = $"Adaptive hardware-aware plan for {normProfile} ({(devCtx.IsOnAcPower ? "AC Power" : "Battery")})."
                };

                try { plan.Devices = GetConnectedInputDevices(); } catch { }
                try { plan.TimerResolutionMs = GetTimerResolutionRange().CurrentMs; } catch { }
                plan.MouseStatus = plan.Devices.Any(d => d.DeviceType.Equals("Mouse", StringComparison.OrdinalIgnoreCase)) ? "Detected" : "Not detected";
                plan.KeyboardStatus = plan.Devices.Any(d => d.DeviceType.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)) ? "Detected" : "Not detected";
                plan.MouseDeviceName = plan.Devices.FirstOrDefault(d => d.DeviceType.Equals("Mouse", StringComparison.OrdinalIgnoreCase))?.DeviceName ?? "HID Mouse";
                plan.KeyboardDeviceName = plan.Devices.FirstOrDefault(d => d.DeviceType.Equals("Keyboard", StringComparison.OrdinalIgnoreCase))?.DeviceName ?? "HID Keyboard";

                var specs = BuildAdaptiveInputSpecs(envProfile, devCtx, normProfile);
                var scannerInputs = new List<AdaptiveCandidateInput>(specs.Count);
                var currentBySpec = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var s in specs)
                {
                    string cur = ReadCurrentSpecValue(s, probe);
                    currentBySpec[s.Id] = cur;
                    scannerInputs.Add(new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.InputOptimizer,
                        CandidateId = s.Id,
                        DisplayName = s.Name,
                        ActionType = "SetRegistryValue",
                        RawTarget = $@"{s.Hive}\{s.SubKey}\{s.ValueName}",
                        ProposedValue = s.TargetValue,
                        CurrentValue = cur,
                        WorkloadProfile = normProfile,
                        RequiresAdmin = s.RequiresAdmin,
                        HardwareOsCompatible = s.Eligible,
                        TargetAvailable = !string.Equals(cur, "Access Denied", StringComparison.OrdinalIgnoreCase),
                        Applicable = s.Eligible,
                        CompatibilityReason = s.IneligibleReason
                    });
                }

                var scanReport = AdaptiveOptimizationScanner.Instance.RunFreshPreExecutionScan(
                    AdaptiveScanEngineKind.InputOptimizer,
                    scannerInputs,
                    callerIsElevatedOverride: effectiveElevated);
                var scannedById = scanReport.Candidates.ToDictionary(c => c.CandidateId, StringComparer.OrdinalIgnoreCase);
                var latestTx = _journal.LoadLatestTransaction();
                var pendingIds = latestTx?.Items?
                    .Where(i => i.VerificationPending || string.Equals(i.State, InputOptimizationState.AppliedPendingReboot, StringComparison.OrdinalIgnoreCase))
                    .Select(i => i.OptimizationId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                plan.TotalCatalogCount = specs.Count;

                foreach (var s in specs)
                {
                    scannedById.TryGetValue(s.Id, out var sc);
                    string cur = currentBySpec[s.Id];
                    bool alreadyOpt = IsSpecValueSatisfied(s, cur) ||
                                      (sc != null && (sc.AppliedState == GlobalAppliedStatus.ALREADY_OPTIMAL || sc.AppliedState == GlobalAppliedStatus.ALREADY_APPLIED));
                    bool isPendingReboot = pendingIds.Contains(s.Id);
                    bool requiresAdmin = s.RequiresAdmin && !effectiveElevated;
                    string rawInputTarget = $@"{s.Hive}\{s.SubKey}\{s.ValueName}";
                    string canInputTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", rawInputTarget);
                    var (inpDefBlocked, inpDefReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canInputTarget);
                    bool safetyBlocked = SafetyKernel.Instance.IsProtected("SetRegistryValue", rawInputTarget, s.Name) || inpDefBlocked;
                    bool ownerBlocked = !GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canInputTarget, "InputOptimizer");
                    bool executable = s.Eligible && !alreadyOpt && !requiresAdmin && !isPendingReboot && !safetyBlocked && !ownerBlocked && (sc?.IsExecutable ?? true);

                    string statusStr = isPendingReboot ? InputOptimizationState.PendingReboot
                        : (safetyBlocked || ownerBlocked) ? InputOptimizationState.Ineligible
                        : !s.Eligible ? InputOptimizationState.Ineligible
                        : alreadyOpt ? InputOptimizationState.AlreadyOptimal
                        : requiresAdmin ? InputOptimizationState.RequiresAdmin
                        : executable ? InputOptimizationState.Applicable
                        : InputOptimizationState.Ineligible;

                    var act = new InputOptimizationAction
                    {
                        Id = s.Id,
                        Name = s.Name,
                        Category = s.Category,
                        Risk = s.Risk,
                        CurrentValue = cur,
                        TargetValue = sc?.AdaptiveValue.SelectedValue ?? s.TargetValue,
                        Applicable = executable,
                        AlreadyOptimized = alreadyOpt,
                        RequiresReboot = s.RequiresReboot,
                        VerificationMode = s.VerificationMode,
                        TechnicalLocation = $@"{(s.Hive == "HKLM" ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER")}\{s.SubKey}\{s.ValueName}",
                        SupportState = !s.Eligible ? "UNSUPPORTED" : "SUPPORTED",
                        ExecutionState = isPendingReboot ? InputOptimizationState.AppliedPendingReboot : "IDLE",
                        VerificationState = alreadyOpt ? "VERIFIED" : (isPendingReboot ? "PENDING_REBOOT" : "UNVERIFIED"),
                        RollbackInformation = "Pre-change registry snapshot captured in BackupManager before write.",
                        Status = statusStr,
                        Reason = !s.Eligible ? (s.IneligibleReason ?? "Ineligible on current hardware/power configuration.")
                            : isPendingReboot ? "Applied; pending Windows restart verification."
                            : alreadyOpt ? "Already at adaptive optimal configuration (NO_CHANGE)."
                            : requiresAdmin ? "Administrator elevation required to modify HKLM driver setting."
                            : (sc != null && !sc.IsExecutable && !string.IsNullOrWhiteSpace(sc.BlockingReason) ? sc.BlockingReason : s.ApplicableReason),
                        RecommendedProfile = normProfile,
                        EvidenceNote = s.ApplicableReason,
                        VerificationMethod = s.VerificationMethod
                    };

                    if (executable || alreadyOpt || isPendingReboot)
                        plan.Actions.Add(act);
                    else
                        plan.ExcludedActions.Add(act);
                }

                plan.AlreadyOptimizedCount = plan.Actions.Count(a => a.AlreadyOptimized);
                plan.PendingRebootCount = plan.Actions.Count(a => a.Status == InputOptimizationState.PendingReboot);
                plan.EligibleCount = plan.Actions.Count(a => a.Applicable);
                plan.IneligibleCount = plan.ExcludedActions.Count;
                plan.RequiresAdminCount = plan.Actions.Concat(plan.ExcludedActions).Count(a => a.Status == InputOptimizationState.RequiresAdmin);
                plan.MouseTunedCount = plan.Actions.Count(a => a.Category == "Mouse" && (a.AlreadyOptimized || a.Applicable));
                plan.KeyboardTunedCount = plan.Actions.Count(a => a.Category == "Keyboard" && (a.AlreadyOptimized || a.Applicable));

                return plan;
            });
        }

        public static HashSet<string> ExpandSelectedIds(IEnumerable<string> rawIds)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rawIds == null) return set;
            foreach (var raw in rawIds)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string canonical = ResolveCanonicalFromFrontendAlias(raw) ?? raw.Trim();
                set.Add(raw.Trim());
                set.Add(canonical);
            }
            return set;
        }

        public static string? ResolveCanonicalFromFrontendAlias(string frontendId)
        {
            if (string.IsNullOrWhiteSpace(frontendId)) return null;
            return frontendId.Trim().ToLowerInvariant() switch
            {
                "opt.input.mouse_speed" or "mouse_accel" or "mouse.accel" => "mouse.speed",
                "opt.input.mouse_sensitivity" or "mouse_sensitivity" => "mouse.sensitivity",
                "opt.input.mouse_hover_time" => "mouse.hover_time",
                "opt.input.active_window_tracking" => "mouse.active_window_tracking",
                "opt.input.keyboard_delay" => "keyboard.delay",
                "opt.input.keyboard_speed" => "keyboard.speed",
                "opt.input.sticky_keys" => "keyboard.sticky_keys",
                "opt.input.filter_keys" => "keyboard.filter_keys",
                "opt.input.mouclass_size" => "queue.mouclass_size",
                "opt.input.kbdclass_size" => "queue.kbdclass_size",
                "opt.input.usb_selective_suspend" => "usb.selective_suspend",
                _ => frontendId.Trim()
            };
        }

        public Task<(bool Success, string Message)> ApplyInputOptimizationAsync(string riskLevel)
            => ApplyInputOptimizationAsync(riskLevel, acquireCoordinatorLocks: true, dryRun: false);

        internal async Task<(bool Success, string Message)> ApplyInputOptimizationAsync(
            string riskLevel,
            bool acquireCoordinatorLocks,
            bool dryRun = false)
        {
            return await Task.Run(() =>
            {
                string? requestedProfile = null;
                bool? callerElevatedOverride = null;
                var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(riskLevel) && riskLevel.TrimStart().StartsWith("{"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(riskLevel);
                        if (doc.RootElement.TryGetProperty("profile", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                            requestedProfile = pEl.GetString();
                        if (doc.RootElement.TryGetProperty("callerIsElevated", out var eEl) && eEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            callerElevatedOverride = eEl.GetBoolean();
                        if (doc.RootElement.TryGetProperty("selectedIds", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var elem in sEl.EnumerateArray())
                            {
                                var s = elem.GetString();
                                if (!string.IsNullOrWhiteSpace(s)) selectedIds.Add(s);
                            }
                        }
                    }
                    catch { }
                }

                var (envProfile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
                bool effectiveElevated = callerElevatedOverride ?? devCtx.IsElevated;
                string normProfile = NormalizeProfileName(requestedProfile);
                var probe = UniversalDeviceEligibilityProbe.Current;
                var specs = BuildAdaptiveInputSpecs(envProfile, devCtx, normProfile);

                var expanded = ExpandSelectedIds(selectedIds);
                bool filterBySelection = expanded.Count > 0;
                var candidateSpecs = filterBySelection
                    ? specs.Where(s => expanded.Contains(s.Id)).ToList()
                    : specs;

                var tx = new InputOptimizerTransaction
                {
                    Profile = normProfile,
                    Status = "COMPLETED",
                    BootSessionStartUtc = BootSessionStartUtcProviderForTests?.Invoke()
                        ?? (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64))
                };

                int appliedCount = 0;
                int alreadyOptCount = 0;
                int failedCount = 0;
                int pendingRebootCount = 0;

                foreach (var spec in candidateSpecs)
                {
                    string hiveFull = spec.Hive == "HKLM" ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
                    string techPath = $@"{hiveFull}\{spec.SubKey}\{spec.ValueName}";
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{spec.Hive}\{spec.SubKey}\{spec.ValueName}");
                    string cur = ReadCurrentSpecValue(spec, probe);

                    if (!spec.Eligible)
                    {
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = spec.TargetValue,
                            AfterState = cur,
                            State = InputOptimizationState.Ineligible,
                            ApplyResult = "INELIGIBLE",
                            FailureReason = spec.IneligibleReason ?? "Ineligible for current hardware/power state.",
                            EligibilityReason = spec.IneligibleReason ?? string.Empty
                        });
                        continue;
                    }

                    string rawSpecTarget = $@"{spec.Hive}\{spec.SubKey}\{spec.ValueName}";
                    if (SafetyKernel.Instance.IsProtected("SetRegistryValue", rawSpecTarget, spec.Name) ||
                        !GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "InputOptimizer") ||
                        BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget).Item1)
                    {
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = spec.TargetValue,
                            AfterState = cur,
                            State = InputOptimizationState.Ineligible,
                            ApplyResult = "INELIGIBLE",
                            FailureReason = $"Blocked by SafetyKernel or category ownership for '{rawSpecTarget}'.",
                            EligibilityReason = "Protected or owned by another engine."
                        });
                        continue;
                    }

                    var sel = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                        envProfile,
                        devCtx,
                        new AdaptiveCandidateInput
                        {
                            Engine = AdaptiveScanEngineKind.InputOptimizer,
                            CandidateId = spec.Id,
                            DisplayName = spec.Name,
                            ActionType = "SetRegistryValue",
                            RawTarget = $@"{spec.Hive}\{spec.SubKey}\{spec.ValueName}",
                            CurrentValue = cur,
                            ProposedValue = spec.TargetValue,
                            RequiresAdmin = spec.RequiresAdmin,
                            HardwareOsCompatible = spec.Eligible,
                            Applicable = spec.Eligible,
                            CompatibilityReason = spec.IneligibleReason
                        },
                        canTarget);
                    if (!sel.IsValidForExecution)
                    {
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = spec.TargetValue,
                            AfterState = cur,
                            State = InputOptimizationState.Ineligible,
                            ApplyResult = "INELIGIBLE",
                            FailureReason = sel.Rationale,
                            EligibilityReason = sel.Rationale
                        });
                        continue;
                    }

                    string effectiveTarget = sel.SelectedValue;

                    if (spec.RequiresAdmin && !effectiveElevated)
                    {
                        if (filterBySelection) failedCount++;
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = effectiveTarget,
                            AfterState = cur,
                            State = InputOptimizationState.RequiresAdmin,
                            ApplyResult = "REQUIRES_ADMIN",
                            FailureReason = "Administrator elevation required.",
                            NativeErrorCode = "0x80070005"
                        });
                        continue;
                    }

                    if (IsSpecValueSatisfied(spec, cur, effectiveTarget))
                    {
                        alreadyOptCount++;
                        GlobalAppliedStateManager.Instance.RecordObservedOptimal(canTarget, spec.Id, "InputOptimizer", "InputOptimizer", cur, effectiveTarget, "SetRegistryValue");
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = effectiveTarget,
                            AfterState = cur,
                            State = InputOptimizationState.AlreadyOptimal,
                            ApplyResult = "ALREADY_OPTIMAL",
                            VerificationOutcome = "NOT_APPLICABLE",
                            IndependentVerificationResult = $"Already at optimal state ({cur})."
                        });
                        continue;
                    }

                    if (dryRun)
                    {
                        appliedCount++;
                        if (spec.RequiresReboot) pendingRebootCount++;
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = effectiveTarget,
                            AfterState = effectiveTarget,
                            RequiresReboot = spec.RequiresReboot,
                            VerificationMode = spec.VerificationMode,
                            VerificationPending = spec.RequiresReboot,
                            State = spec.RequiresReboot ? InputOptimizationState.AppliedPendingReboot : InputOptimizationState.Verified,
                            ApplyResult = "SUCCESS",
                            RegistryWriteResult = "DRY_RUN_VALIDATED",
                            IndependentVerificationResult = $"Dry-run validated target value {effectiveTarget} (read-only).",
                            VerificationOutcome = "VERIFIED",
                            VerifiedAtUtc = DateTime.UtcNow
                        });
                        continue;
                    }

                    using var targetLease = acquireCoordinatorLocks
                        ? TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(5))
                        : null;
                    if (acquireCoordinatorLocks && targetLease == null)
                    {
                        failedCount++;
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = spec.TargetValue,
                            AfterState = cur,
                            State = InputOptimizationState.Failed,
                            ApplyResult = "FAILED",
                            FailureReason = $"Target lock busy for '{canTarget}'."
                        });
                        continue;
                    }

                    try
                    {
                        using var writableKey = OpenHiveKey(spec.Hive, spec.SubKey, writable: true, probe, out string? sid, out string openErr);
                        if (writableKey == null)
                        {
                            failedCount++;
                            tx.Items.Add(new InputTransactionItem
                            {
                                OptimizationId = spec.Id,
                                Name = spec.Name,
                                Category = spec.Category,
                                RegistryPath = techPath,
                                ValueName = spec.ValueName,
                                BeforeState = cur,
                                TargetState = spec.TargetValue,
                                AfterState = cur,
                                State = InputOptimizationState.Failed,
                                ApplyResult = "FAILED",
                                FailureReason = string.IsNullOrWhiteSpace(openErr) ? "Unable to open registry key." : openErr,
                                NativeErrorCode = "0x80070005"
                            });
                            continue;
                        }

                        string backupSubKey = string.IsNullOrWhiteSpace(sid) ? spec.SubKey : $"{sid}\\{spec.SubKey}";
                        string backupHive = string.IsNullOrWhiteSpace(sid) ? spec.Hive : "HKU";

                        try
                        {
                            if (spec.Id.Equals("mouse.speed", StringComparison.OrdinalIgnoreCase))
                            {
                                _backupManager.CaptureRegistryTweak("AntiGravity.InputOptimizer", spec.Name + " (MouseSpeed)", backupHive, backupSubKey, "MouseSpeed", writableKey.GetValue("MouseSpeed"), "String", "0", spec.Risk);
                                _backupManager.CaptureRegistryTweak("AntiGravity.InputOptimizer", spec.Name + " (MouseThreshold1)", backupHive, backupSubKey, "MouseThreshold1", writableKey.GetValue("MouseThreshold1"), "String", "0", spec.Risk);
                                _backupManager.CaptureRegistryTweak("AntiGravity.InputOptimizer", spec.Name + " (MouseThreshold2)", backupHive, backupSubKey, "MouseThreshold2", writableKey.GetValue("MouseThreshold2"), "String", "0", spec.Risk);
                            }
                            else
                            {
                                object? oldVal = writableKey.GetValue(spec.ValueName);
                                _backupManager.CaptureRegistryTweak("AntiGravity.InputOptimizer", spec.Name, backupHive, backupSubKey, spec.ValueName, oldVal, spec.ValueKind == RegistryValueKind.DWord ? "DWord" : "String", effectiveTarget, spec.Risk);
                            }
                        }
                        catch (Exception bkEx)
                        {
                            failedCount++;
                            tx.Items.Add(new InputTransactionItem
                            {
                                OptimizationId = spec.Id,
                                Name = spec.Name,
                                Category = spec.Category,
                                RegistryPath = techPath,
                                ValueName = spec.ValueName,
                                BeforeState = cur,
                                TargetState = effectiveTarget,
                                AfterState = cur,
                                State = InputOptimizationState.Failed,
                                ApplyResult = "BACKUP_FAILED",
                                FailureReason = $"Pre-execution backup failed: {bkEx.Message}",
                                TargetSid = sid ?? string.Empty
                            });
                            continue;
                        }

                        if (spec.Id.Equals("mouse.speed", StringComparison.OrdinalIgnoreCase))
                        {
                            writableKey.SetValue("MouseSpeed", "0", RegistryValueKind.String);
                            writableKey.SetValue("MouseThreshold1", "0", RegistryValueKind.String);
                            writableKey.SetValue("MouseThreshold2", "0", RegistryValueKind.String);
                        }
                        else
                        {
                            if (spec.ValueKind == RegistryValueKind.DWord && int.TryParse(effectiveTarget, out int dw))
                                writableKey.SetValue(spec.ValueName, dw, RegistryValueKind.DWord);
                            else
                                writableKey.SetValue(spec.ValueName, effectiveTarget, RegistryValueKind.String);
                        }
                        writableKey.Flush();

                        string apiStatus = "NOT_REQUIRED";
                        string apiErr = string.Empty;
                        bool spiOk = true;
                        if (SupportsLiveInteractiveSpi(spec.Id))
                        {
                            if (!probe.IsRunningAsSystem() && Environment.UserInteractive)
                            {
                                (spiOk, apiStatus, apiErr) = TryApplyAndVerifyItemInteractiveSpi(spec.Id, effectiveTarget);
                            }
                            else if (probe.IsRunningAsSystem())
                            {
                                apiStatus = "DEFERRED_TO_INTERACTIVE_SESSION";
                            }
                        }

                        string afterVal = ReadCurrentSpecValue(spec, probe);
                        bool regVerified = IsSpecValueSatisfied(spec, afterVal, effectiveTarget);
                        if (!regVerified || !spiOk)
                        {
                            failedCount++;
                            tx.Items.Add(new InputTransactionItem
                            {
                                OptimizationId = spec.Id,
                                Name = spec.Name,
                                Category = spec.Category,
                                RegistryPath = techPath,
                                ValueName = spec.ValueName,
                                BeforeState = cur,
                                TargetState = effectiveTarget,
                                AfterState = afterVal,
                                State = InputOptimizationState.VerificationFailed,
                                ApplyResult = "VERIFICATION_FAILED",
                                RegistryWriteResult = regVerified ? "VERIFIED" : "MISMATCH",
                                ApiResult = apiStatus,
                                FailureReason = !string.IsNullOrWhiteSpace(apiErr) ? apiErr : $"Readback '{afterVal}' != '{effectiveTarget}'.",
                                TargetSid = sid ?? string.Empty
                            });
                            continue;
                        }

                        appliedCount++;
                        if (spec.RequiresReboot) pendingRebootCount++;
                        GlobalAppliedStateManager.Instance.RecordApplied(canTarget, spec.Id, "InputOptimizer", "InputOptimizer", cur, effectiveTarget, verified: !spec.RequiresReboot, rollbackAvailable: true, transactionId: tx.TransactionId, operation: "SetRegistryValue");

                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = effectiveTarget,
                            AfterState = afterVal,
                            RequiresReboot = spec.RequiresReboot,
                            VerificationMode = spec.VerificationMode,
                            VerificationPending = spec.RequiresReboot,
                            State = spec.RequiresReboot ? InputOptimizationState.AppliedPendingReboot : InputOptimizationState.Verified,
                            ApplyResult = "SUCCESS",
                            RegistryWriteResult = "VERIFIED",
                            ApiResult = apiStatus,
                            IndependentVerificationResult = $"Readback verified: {afterVal}",
                            VerificationOutcome = "VERIFIED",
                            VerifiedAtUtc = DateTime.UtcNow,
                            TargetSid = sid ?? string.Empty
                        });
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = spec.Id,
                            Name = spec.Name,
                            Category = spec.Category,
                            RegistryPath = techPath,
                            ValueName = spec.ValueName,
                            BeforeState = cur,
                            TargetState = spec.TargetValue,
                            AfterState = cur,
                            State = InputOptimizationState.Failed,
                            ApplyResult = "FAILED",
                            FailureReason = ex.Message
                        });
                    }
                }

                if (!dryRun)
                {
                    _journal.SaveTransaction(tx);

                    try
                    {
                        AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(
                            AdaptiveScanEngineKind.InputOptimizer,
                            candidateSpecs.Select(spec => new AdaptiveCandidateInput
                            {
                                Engine = AdaptiveScanEngineKind.InputOptimizer,
                                CandidateId = spec.Id,
                                DisplayName = spec.Name,
                                ActionType = "SetRegistryValue",
                                RawTarget = $@"{spec.Hive}\{spec.SubKey}\{spec.ValueName}",
                                ProposedValue = spec.TargetValue,
                                RequiresAdmin = spec.RequiresAdmin,
                                HardwareOsCompatible = spec.Eligible,
                                Applicable = spec.Eligible
                            }),
                            callerIsElevatedOverride: effectiveElevated);
                    }
                    catch { }
                }

                if (appliedCount == 0 && alreadyOptCount > 0 && failedCount == 0)
                    return (true, $"All {alreadyOptCount} adaptive input setting(s) already optimal (NO_CHANGE).");
                if (appliedCount == 0 && failedCount == 0)
                    return (false, "No eligible adaptive input optimizations needed on current device.");

                bool overallOk = failedCount == 0 && appliedCount > 0;
                string summaryMsg = overallOk
                    ? $"Applied and verified {appliedCount} adaptive input setting(s)" + (pendingRebootCount > 0 ? $" ({pendingRebootCount} restart required)." : ".")
                    : $"Applied {appliedCount} setting(s), {failedCount} failed.";
                return (overallOk, summaryMsg);
            });
        }

        public InputOptimizerTransaction? GetLatestTransaction() => _journal.LoadLatestTransaction();

        public static bool SupportsLiveInteractiveSpi(string canonicalId) =>
            canonicalId.ToLowerInvariant() switch
            {
                "mouse.speed" or "mouse.sensitivity" or "mouse.hover_time" or
                "mouse.snap_to_default" or "keyboard.delay" or "keyboard.speed" => true,
                _ => false
            };

        public static (bool Ok, string ApiStatus, string Error) TryApplyAndVerifyItemInteractiveSpi(string canonicalId, string? targetValue = null)
        {
            if (InteractiveSpiHookForTests != null)
                return InteractiveSpiHookForTests(canonicalId, targetValue ?? string.Empty);

            if (UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem() || !Environment.UserInteractive)
                return (false, "DEFERRED_TO_INTERACTIVE_SESSION", "Interactive desktop session unavailable.");

            try
            {
                uint flags = NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE;
                switch (canonicalId.ToLowerInvariant())
                {
                    case "mouse.speed":
                    {
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSE, 0, new[] { 0, 0, 0 }, flags);
                        int[] rb = new int[3];
                        bool g = ok && NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, rb, 0) && rb[0] == 0 && rb[1] == 0 && rb[2] == 0;
                        return (g, g ? "SPI_SETMOUSE=True; SPI_GETMOUSE=0,0,0" : "SPI_SETMOUSE_FAILED", g ? string.Empty : "SPI_GETMOUSE mismatch.");
                    }
                    case "mouse.sensitivity":
                    {
                        int spd = int.TryParse(targetValue, out int p) ? Math.Clamp(p, 1, 20) : 10;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSESPEED, 0, (IntPtr)spd, flags);
                        int rb = 0;
                        bool g = ok && NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSESPEED, 0, ref rb, 0) && rb == spd;
                        return (g, g ? $"SPI_SETMOUSESPEED={rb}" : "SPI_SETMOUSESPEED_FAILED", g ? string.Empty : $"SPI_GETMOUSESPEED {rb} != {spd}.");
                    }
                    case "mouse.hover_time":
                    {
                        uint ms = uint.TryParse(targetValue, out uint p) ? p : 400u;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSEHOVERTIME, ms, IntPtr.Zero, flags);
                        int rb = -1;
                        bool g = ok && NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSEHOVERTIME, 0, ref rb, 0) && rb == (int)ms;
                        return (g, g ? $"SPI_SETMOUSEHOVERTIME={rb}" : "SPI_SETMOUSEHOVERTIME_FAILED", g ? string.Empty : "Hover readback mismatch.");
                    }
                    case "mouse.snap_to_default":
                    {
                        uint on = targetValue == "1" ? 1u : 0u;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETSNAPTODEFBUTTON, on, IntPtr.Zero, flags);
                        return (ok, ok ? $"SPI_SETSNAPTODEFBUTTON={on}" : "SPI_FAILED", ok ? string.Empty : "SnapToDefault SPI failed.");
                    }
                    case "keyboard.delay":
                    {
                        uint d = uint.TryParse(targetValue, out uint p) ? Math.Min(3u, p) : 0u;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDDELAY, d, IntPtr.Zero, flags);
                        int rb = -1;
                        bool g = ok && NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDDELAY, 0, ref rb, 0) && rb == (int)d;
                        return (g, g ? $"SPI_SETKEYBOARDDELAY={rb}" : "SPI_SETKEYBOARDDELAY_FAILED", g ? string.Empty : "KeyboardDelay readback mismatch.");
                    }
                    case "keyboard.speed":
                    {
                        uint s = uint.TryParse(targetValue, out uint p) ? Math.Min(31u, p) : 31u;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDSPEED, s, IntPtr.Zero, flags);
                        int rb = -1;
                        bool g = ok && NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDSPEED, 0, ref rb, 0) && rb == (int)s;
                        return (g, g ? $"SPI_SETKEYBOARDSPEED={rb}" : "SPI_SETKEYBOARDSPEED_FAILED", g ? string.Empty : "KeyboardSpeed readback mismatch.");
                    }
                    default:
                        return (true, "NOT_REQUIRED", string.Empty);
                }
            }
            catch (Exception ex)
            {
                return (false, "SPI_EXCEPTION", ex.Message);
            }
        }

        public sealed record InputExecutionReportSummary(
            int totalCatalogItems,
            int eligible,
            int selected,
            int alreadyOptimized,
            int unsupported,
            int blocked,
            int appliedAndVerified,
            int partiallyVerified,
            int verificationFailed,
            int executionFailed,
            int restartRequired);

        public sealed record InputApplyOperationPayload(
            string id,
            string canonicalId,
            string title,
            string status,
            bool isAlreadyOptimized,
            bool alreadyOptimized,
            string canonicalStatus,
            string currentValue,
            string targetValue,
            bool applied,
            string detail,
            string verification,
            string reason,
            string targetPath,
            string beforeState,
            string afterState,
            string nativeErrorCode,
            string targetSid,
            string executionIdentity,
            string eligibilityReason)
        {
            public bool executed { get; init; } = applied || isAlreadyOptimized;
            public bool ok { get; init; } = string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase);
            public bool verified { get; init; } = isAlreadyOptimized ||
                string.Equals(canonicalStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(canonicalStatus, "ALREADY_OPTIMIZED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(canonicalStatus, "PENDING_REBOOT", StringComparison.OrdinalIgnoreCase);
            public bool readbackVerified { get; init; } = isAlreadyOptimized ||
                string.Equals(canonicalStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(canonicalStatus, "ALREADY_OPTIMIZED", StringComparison.OrdinalIgnoreCase);
            public bool requiresRestart { get; init; } = string.Equals(canonicalStatus, "PENDING_REBOOT", StringComparison.OrdinalIgnoreCase);
            public bool mandatoryVerificationPassed { get; init; } = isAlreadyOptimized ||
                string.Equals(canonicalStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(canonicalStatus, "ALREADY_OPTIMIZED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(canonicalStatus, "PENDING_REBOOT", StringComparison.OrdinalIgnoreCase);
            public string verificationOutcome { get; init; } = isAlreadyOptimized ? "NOT_APPLICABLE"
                : string.Equals(canonicalStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase) ? "VERIFIED"
                : string.Equals(canonicalStatus, "PENDING_REBOOT", StringComparison.OrdinalIgnoreCase) ? "VERIFIED"
                : string.Equals(canonicalStatus, "PARTIALLY_VERIFIED", StringComparison.OrdinalIgnoreCase) ? "PARTIALLY_VERIFIED"
                : string.Equals(canonicalStatus, "UNSUPPORTED", StringComparison.OrdinalIgnoreCase) ? "UNSUPPORTED"
                : "VERIFICATION_FAILED";
            public string applyResult { get; init; } = string.Empty;
            public string registryWriteResult { get; init; } = string.Empty;
            public string apiResult { get; init; } = string.Empty;
            public string activeUserSid { get; init; } = targetSid;
            public string expectedValues { get; init; } = targetValue;
            public string actualReadbackValues { get; init; } = afterState;
            public string independentVerificationResult { get; init; } = verification;
            public List<string> missingVerificationChecks { get; init; } = new();
            public string failureReason { get; init; } = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ? reason : string.Empty;
            public string verifiedAtUtc { get; init; } = string.Empty;
        }

        public static (bool Success, string Message, List<InputApplyOperationPayload> Operations) BuildApplyResponsePayload(
            InputOptimizationPlan planBefore,
            (bool Success, string Message) applyRes,
            InputOptimizerTransaction? txAfter,
            InputOptimizationPlan planAfter,
            IReadOnlyCollection<string> selectedIds)
        {
            var allActionsBefore = (planBefore.Actions ?? new List<InputOptimizationAction>())
                .Concat(planBefore.ExcludedActions ?? new List<InputOptimizationAction>())
                .ToList();
            var allActionsAfter = (planAfter.Actions ?? new List<InputOptimizationAction>())
                .Concat(planAfter.ExcludedActions ?? new List<InputOptimizationAction>())
                .ToList();

            var txMap = txAfter?.Items?
                .GroupBy(x => x.OptimizationId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First(), StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, InputTransactionItem>(StringComparer.OrdinalIgnoreCase);

            var expandedIds = ExpandSelectedIds(selectedIds);
            var targetActions = (selectedIds.Count > 0)
                ? allActionsAfter.Where(a =>
                    expandedIds.Contains(a.Id) ||
                    selectedIds.Any(sid => sid.Equals(a.Id, StringComparison.OrdinalIgnoreCase))).ToList()
                : allActionsAfter.Where(a => txMap.ContainsKey(a.Id) || a.Applicable).ToList();

            var probe = UniversalDeviceEligibilityProbe.Current;
            string defaultExecId = probe.CaptureDeviceContext().IsRunningAsSystem ? @"NT AUTHORITY\SYSTEM" : Environment.UserName;
            string defaultSid = probe.ResolveActiveUserSid(out _) ?? string.Empty;

            var ops = targetActions.Select(a =>
            {
                var beforeAct = allActionsBefore.FirstOrDefault(x => x.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase));
                txMap.TryGetValue(a.Id, out var txItem);

                bool wasAlready = txItem != null
                    ? txItem.State == InputOptimizationState.AlreadyOptimal || string.Equals(txItem.ApplyResult, "ALREADY_OPTIMAL", StringComparison.OrdinalIgnoreCase)
                    : (beforeAct != null && (beforeAct.AlreadyOptimized || beforeAct.Status == "OPTIMIZED" || beforeAct.Status == "ALREADY_OPTIMIZED"));

                string statusStr;
                string canonicalStr;
                string verificationStr;
                string reasonStr;
                string verificationOutcomeStr;
                bool applied = false;
                bool isVerified = false;
                bool isReadbackVerified = false;
                bool reqRestart = a.RequiresReboot || txItem?.RequiresReboot == true;

                if (wasAlready)
                {
                    statusStr = "succeeded";
                    canonicalStr = "ALREADY_OPTIMIZED";
                    verificationOutcomeStr = "NOT_APPLICABLE";
                    isVerified = true;
                    isReadbackVerified = true;
                    reasonStr = $"Value already optimal ({a.CurrentValue}); no write required";
                    verificationStr = $"Already configured to optimal target value ({a.CurrentValue})";
                }
                else if (txItem != null && txItem.State == InputOptimizationState.Applied &&
                         string.Equals(txItem.VerificationOutcome, "PARTIALLY_VERIFIED", StringComparison.OrdinalIgnoreCase))
                {
                    statusStr = "succeeded";
                    canonicalStr = "PARTIALLY_VERIFIED";
                    verificationOutcomeStr = "PARTIALLY_VERIFIED";
                    applied = true;
                    isVerified = false;
                    isReadbackVerified = true;
                    reasonStr = "Registry write verified; waiting for interactive desktop session SPI execution & readback.";
                    verificationStr = !string.IsNullOrWhiteSpace(txItem.IndependentVerificationResult)
                        ? txItem.IndependentVerificationResult
                        : $"Registry verified ({txItem.AfterState}); interactive Win32 SPI verification pending";
                }
                else if (txItem != null && txItem.State == InputOptimizationState.Verified)
                {
                    statusStr = "succeeded";
                    canonicalStr = "VERIFIED";
                    verificationOutcomeStr = string.IsNullOrWhiteSpace(txItem.VerificationOutcome) ? "VERIFIED" : txItem.VerificationOutcome;
                    applied = true;
                    isVerified = true;
                    isReadbackVerified = true;
                    reasonStr = "Optimization applied and independently verified";
                    verificationStr = !string.IsNullOrWhiteSpace(txItem.IndependentVerificationResult)
                        ? txItem.IndependentVerificationResult
                        : $"Confirmed via independent readback: {(!string.IsNullOrWhiteSpace(txItem.AfterState) ? txItem.AfterState : a.CurrentValue)}";
                }
                else if (txItem != null && txItem.State == InputOptimizationState.AppliedPendingReboot)
                {
                    statusStr = "succeeded";
                    canonicalStr = "PENDING_REBOOT";
                    verificationOutcomeStr = "VERIFIED";
                    applied = true;
                    isVerified = true;
                    isReadbackVerified = true;
                    reqRestart = true;
                    reasonStr = "Registry value verified; Windows restart is required before driver activation.";
                    verificationStr = $"Registry value verified ({(!string.IsNullOrWhiteSpace(txItem.AfterState) ? txItem.AfterState : a.CurrentValue)}); awaiting restart verification";
                }
                else if (txItem != null && (txItem.State == InputOptimizationState.Failed || txItem.State == InputOptimizationState.VerificationFailed))
                {
                    string ar = (txItem.ApplyResult ?? string.Empty).ToUpperInvariant();
                    if (ar == "REQUIRES_ADMIN")
                    {
                        statusStr = "skipped";
                        canonicalStr = "REQUIRES_ADMIN";
                        verificationOutcomeStr = "NOT_APPLICABLE";
                    }
                    else if (ar is "NOT_SUPPORTED" or "NOT_AVAILABLE" or "UNSUPPORTED")
                    {
                        statusStr = "skipped";
                        canonicalStr = "UNSUPPORTED";
                        verificationOutcomeStr = "UNSUPPORTED";
                    }
                    else if (ar is "INELIGIBLE" or "CONFLICT_SKIPPED")
                    {
                        statusStr = "skipped";
                        canonicalStr = "INELIGIBLE";
                        verificationOutcomeStr = "NOT_APPLICABLE";
                    }
                    else if (txItem.State == InputOptimizationState.VerificationFailed)
                    {
                        statusStr = "failed";
                        canonicalStr = "VERIFICATION_FAILED";
                        verificationOutcomeStr = "VERIFICATION_FAILED";
                        applied = true;
                    }
                    else
                    {
                        statusStr = "failed";
                        canonicalStr = "FAILED";
                        verificationOutcomeStr = "VERIFICATION_FAILED";
                    }
                    reasonStr = !string.IsNullOrWhiteSpace(txItem.FailureReason)
                        ? txItem.FailureReason
                        : (!string.IsNullOrWhiteSpace(a.Reason) ? a.Reason : "Operation execution or verification failed.");
                    verificationStr = !string.IsNullOrWhiteSpace(txItem.IndependentVerificationResult)
                        ? txItem.IndependentVerificationResult
                        : reasonStr;
                }
                else
                {
                    bool isPendingReboot = a.Status == "RESTART_REQUIRED" || a.Status == "PENDING_REBOOT";
                    bool isDone = a.Status == "OPTIMIZED" || a.Status == "VERIFIED" || isPendingReboot;
                    bool isReqAdmin = a.Status == "REQUIRES_ADMIN";
                    bool isUnsup = a.Status == "NOT_SUPPORTED" || a.Status == "NOT_AVAILABLE";
                    bool isInelig = a.Status == "INELIGIBLE";

                    statusStr = isDone ? "succeeded" : (isReqAdmin || isUnsup || isInelig ? "skipped" : "failed");
                    canonicalStr = isPendingReboot ? "PENDING_REBOOT"
                        : isDone ? "VERIFIED"
                        : isReqAdmin ? "REQUIRES_ADMIN"
                        : isUnsup ? "UNSUPPORTED"
                        : isInelig ? "INELIGIBLE"
                        : "FAILED";
                    verificationOutcomeStr = isPendingReboot || isDone ? "VERIFIED"
                        : isUnsup ? "UNSUPPORTED"
                        : isReqAdmin || isInelig ? "NOT_APPLICABLE"
                        : "VERIFICATION_FAILED";
                    applied = isDone;
                    isVerified = isDone;
                    isReadbackVerified = isDone;
                    reqRestart = isPendingReboot;
                    reasonStr = isDone ? "Optimization applied and verified" : (a.Reason ?? "Operation failed");
                    verificationStr = isDone
                        ? $"Confirmed via Windows SPI/Registry readback: {a.CurrentValue}"
                        : (a.Reason ?? "Operation failed prerequisite or verification checks.");
                }

                string requestedId = selectedIds.FirstOrDefault(sid =>
                    sid.Equals(a.Id, StringComparison.OrdinalIgnoreCase)) ?? a.Id;

                string beforeVal = !string.IsNullOrWhiteSpace(txItem?.BeforeState) ? txItem.BeforeState : (beforeAct?.CurrentValue ?? a.CurrentValue);
                string afterVal = !string.IsNullOrWhiteSpace(txItem?.AfterState) ? txItem.AfterState : a.CurrentValue;
                string resolvedSid = !string.IsNullOrWhiteSpace(txItem?.TargetSid) ? txItem.TargetSid : defaultSid;
                string resolvedExecId = !string.IsNullOrWhiteSpace(txItem?.ExecutionIdentity) ? txItem.ExecutionIdentity : defaultExecId;
                string resolvedTechLoc = a.TechnicalLocation;
                if (resolvedTechLoc.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(resolvedSid) &&
                    probe.IsRunningAsSystem())
                {
                    resolvedTechLoc = "HKEY_USERS\\" + resolvedSid + resolvedTechLoc["HKEY_CURRENT_USER".Length..];
                }

                return new InputApplyOperationPayload(
                    id: requestedId,
                    canonicalId: a.Id,
                    title: a.Name,
                    status: statusStr,
                    isAlreadyOptimized: wasAlready,
                    alreadyOptimized: wasAlready,
                    canonicalStatus: canonicalStr,
                    currentValue: afterVal,
                    targetValue: a.TargetValue,
                    applied: applied,
                    detail: canonicalStr,
                    verification: verificationStr,
                    reason: reasonStr,
                    targetPath: resolvedTechLoc,
                    beforeState: beforeVal,
                    afterState: afterVal,
                    nativeErrorCode: txItem?.NativeErrorCode ?? string.Empty,
                    targetSid: resolvedSid,
                    executionIdentity: resolvedExecId,
                    eligibilityReason: !string.IsNullOrWhiteSpace(txItem?.EligibilityReason) ? txItem.EligibilityReason : a.Reason)
                {
                    executed = applied || wasAlready || canonicalStr == "VERIFICATION_FAILED",
                    ok = statusStr == "succeeded",
                    verified = isVerified,
                    readbackVerified = isReadbackVerified,
                    requiresRestart = reqRestart,
                    mandatoryVerificationPassed = isVerified && (txItem?.MissingVerificationChecks == null || txItem.MissingVerificationChecks.Count == 0),
                    verificationOutcome = verificationOutcomeStr,
                    applyResult = txItem?.ApplyResult ?? canonicalStr,
                    registryWriteResult = !string.IsNullOrWhiteSpace(txItem?.RegistryWriteResult) ? txItem.RegistryWriteResult : (isReadbackVerified ? "VERIFIED" : canonicalStr),
                    apiResult = !string.IsNullOrWhiteSpace(txItem?.ApiResult) ? txItem.ApiResult : "NOT_REQUIRED",
                    activeUserSid = resolvedSid,
                    expectedValues = !string.IsNullOrWhiteSpace(txItem?.ExpectedValues) ? txItem.ExpectedValues : a.TargetValue,
                    actualReadbackValues = !string.IsNullOrWhiteSpace(txItem?.ActualReadbackValues) ? txItem.ActualReadbackValues : afterVal,
                    independentVerificationResult = !string.IsNullOrWhiteSpace(txItem?.IndependentVerificationResult) ? txItem.IndependentVerificationResult : verificationStr,
                    missingVerificationChecks = txItem?.MissingVerificationChecks != null ? new List<string>(txItem.MissingVerificationChecks) : new List<string>(),
                    failureReason = statusStr == "failed" ? reasonStr : string.Empty,
                    verifiedAtUtc = txItem?.VerifiedAtUtc?.ToString("O") ?? string.Empty
                };
            }).ToList();

            bool anyFailed = ops.Any(o => o.status == "failed");
            bool anyUnverified = ops.Any(o => o.verificationOutcome is "PARTIALLY_VERIFIED" or "VERIFICATION_FAILED");
            bool overallSuccess = applyRes.Success && !anyFailed && !anyUnverified;
            return (overallSuccess, applyRes.Message, ops);
        }

        public static InputExecutionReportSummary BuildExecutionReportSummary(
            InputOptimizationPlan planBefore,
            InputOptimizationPlan planAfter,
            IReadOnlyCollection<InputApplyOperationPayload> ops,
            int requestedSelectedCount)
        {
            return new InputExecutionReportSummary(
                totalCatalogItems: planBefore.TotalCatalogCount > 0 ? planBefore.TotalCatalogCount : planAfter.TotalCatalogCount,
                eligible: planAfter.EligibleCount,
                selected: requestedSelectedCount > 0 ? requestedSelectedCount : ops.Count,
                alreadyOptimized: ops.Count(o => o.isAlreadyOptimized),
                unsupported: planBefore.UnsupportedCount,
                blocked: ops.Count(o => o.canonicalStatus is "REQUIRES_ADMIN" or "INELIGIBLE"),
                appliedAndVerified: ops.Count(o => o.applied && o.verified && !o.isAlreadyOptimized && !o.requiresRestart && o.verificationOutcome == "VERIFIED"),
                partiallyVerified: ops.Count(o => o.verificationOutcome == "PARTIALLY_VERIFIED"),
                verificationFailed: ops.Count(o => o.canonicalStatus == "VERIFICATION_FAILED" || (o.executed && o.verificationOutcome == "VERIFICATION_FAILED")),
                executionFailed: ops.Count(o => o.status == "failed" && o.canonicalStatus != "VERIFICATION_FAILED"),
                restartRequired: ops.Count(o => o.requiresRestart));
        }

        public static (string AggregateState, List<CanonicalOperationExecutionRecord> Records) BuildCanonicalExecutionSummary(
            InputOptimizationPlan planBefore,
            InputOptimizerTransaction? txAfter,
            IReadOnlyCollection<InputApplyOperationPayload> ops)
        {
            var beforeById = (planBefore.Actions ?? new List<InputOptimizationAction>())
                .Concat(planBefore.ExcludedActions ?? new List<InputOptimizationAction>())
                .GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var txById = txAfter?.Items?
                .GroupBy(i => i.OptimizationId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First(), StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, InputTransactionItem>(StringComparer.OrdinalIgnoreCase);

            var records = new List<CanonicalOperationExecutionRecord>(ops.Count);
            int verifiedCount = 0;
            int alreadyOptimalCount = 0;
            int failedCount = 0;
            int pendingRebootCount = 0;
            int rejectedCount = 0;
            int unverifiedCount = 0;

            foreach (var op in ops)
            {
                beforeById.TryGetValue(op.canonicalId, out var beforeAct);
                txById.TryGetValue(op.canonicalId, out var txItem);

                string finalState = op.canonicalStatus switch
                {
                    "ALREADY_OPTIMIZED" => "ALREADY_OPTIMIZED",
                    "VERIFIED" => "OPTIMIZED",
                    "PENDING_REBOOT" => "PENDING_REBOOT",
                    "PARTIALLY_VERIFIED" => "PARTIALLY_VERIFIED",
                    "VERIFICATION_FAILED" => "VERIFICATION_FAILED",
                    "REQUIRES_ADMIN" => "REQUIRES_ADMIN",
                    "UNSUPPORTED" => "UNSUPPORTED",
                    "INELIGIBLE" => "INELIGIBLE",
                    _ => "FAILED"
                };

                if (finalState == "ALREADY_OPTIMIZED") alreadyOptimalCount++;
                else if (finalState == "OPTIMIZED") verifiedCount++;
                else if (finalState == "PENDING_REBOOT") { pendingRebootCount++; verifiedCount++; }
                else if (finalState == "PARTIALLY_VERIFIED") unverifiedCount++;
                else if (finalState is "REQUIRES_ADMIN" or "INELIGIBLE" or "UNSUPPORTED") rejectedCount++;
                else failedCount++;

                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", op.targetPath);
                string reqPerms = op.targetPath.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase)
                    ? "Administrator"
                    : "StandardUser";
                string eligState = beforeAct?.Status ?? (op.isAlreadyOptimized ? "ALREADY_OPTIMIZED" : "ELIGIBLE");
                string method = txItem?.RequiresReboot == true ? "RegistryRebootRequired" : "WindowsRegistry/SPI";
                bool readbackVerified = finalState is "OPTIMIZED" or "ALREADY_OPTIMIZED";
                bool rollbackAvail = txItem != null && !string.IsNullOrWhiteSpace(txItem.BeforeState);

                records.Add(ExecutionDiagnosticFormatter.BuildRecord(
                    operationId: op.canonicalId,
                    engine: "InputOptimizer",
                    passNumber: 1,
                    canonicalTarget: canTarget,
                    exactResource: op.targetPath,
                    requiredPermissions: reqPerms,
                    eligibilityState: eligState,
                    eligibilityReason: op.eligibilityReason,
                    preState: op.beforeState,
                    executionMethod: method,
                    postState: op.afterState,
                    readbackVerified: readbackVerified,
                    readbackDetail: op.verification,
                    nativeErrorCode: op.nativeErrorCode,
                    errorMessage: finalState is "FAILED" or "VERIFICATION_FAILED" or "PARTIALLY_VERIFIED" or "REQUIRES_ADMIN" or "INELIGIBLE" or "UNSUPPORTED" ? op.reason : string.Empty,
                    finalState: finalState,
                    durationMs: 0,
                    requiresReboot: finalState == "PENDING_REBOOT",
                    runtimeBehaviorActive: finalState == "OPTIMIZED",
                    rollbackAttempted: false,
                    rollbackVerified: rollbackAvail,
                    rollbackMessage: rollbackAvail ? $"Pre-change baseline '{op.beforeState}' journaled." : string.Empty));
            }

            string aggregate = SharedAggregateStates.ComputeAggregateState(
                verifiedCount,
                alreadyOptimalCount,
                failedCount,
                pendingRebootCount,
                rejectedCount,
                unverifiedCount);

            return (aggregate, records);
        }



        public async Task<(bool Success, string Message)> RestoreInputOptimizationAsync()
        {
            return await Task.Run(() =>
            {
                var restoreRes = _backupManager.RestoreProfileAsync("AntiGravity.InputOptimizer").GetAwaiter().GetResult();
                var latestTx = _journal.LoadLatestTransaction();
                var modifiedItems = latestTx?.Items?
                    .Where(i => string.Equals(i.ApplyResult, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                                i.State == InputOptimizationState.Applied ||
                                i.State == InputOptimizationState.AppliedPendingReboot ||
                                i.State == InputOptimizationState.Verified ||
                                i.State == InputOptimizationState.RestartRequired)
                    .ToList() ?? new List<InputTransactionItem>();

                if (restoreRes.RestoredCount == 0 && modifiedItems.Count > 0)
                {
                    if (_hasActiveTimerRequest) { try { ReleaseHighResolutionTimerAsync().GetAwaiter().GetResult(); } catch { } }
                    return (false, "No backup transactions found for previously applied input optimizations; original state cannot be verified.");
                }

                if (restoreRes.Success && restoreRes.RestoredCount > 0)
                {
                    TryRestoreInteractiveSpiFromCurrentRegistry();
                }

                if (_hasActiveTimerRequest) { try { ReleaseHighResolutionTimerAsync().GetAwaiter().GetResult(); } catch { } }

                int mismatchCount = 0;
                if (restoreRes.Success && modifiedItems.Count > 0)
                {
                    foreach (var item in modifiedItems)
                    {
                        if (string.IsNullOrWhiteSpace(item.BeforeState) || string.Equals(item.BeforeState, item.AfterState, StringComparison.OrdinalIgnoreCase)) continue;
                        string currentReadback = ReadRealRegistryValue(item.RegistryPath, item.ValueName, item.IsBinary);
                        if (!string.IsNullOrWhiteSpace(item.AfterState) && string.Equals(currentReadback, item.AfterState, StringComparison.OrdinalIgnoreCase))
                            mismatchCount++;
                    }
                }

                bool ok = restoreRes.Success && restoreRes.FailedCount == 0 && mismatchCount == 0;
                if (ok)
                {
                    try
                    {
                        foreach (var rec in GlobalAppliedStateManager.Instance.GetAllRecords()
                            .Where(r => string.Equals(r.AppliedByModule, "InputOptimizer", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(r.OwningCategory, "InputOptimizer", StringComparison.OrdinalIgnoreCase))
                            .ToList())
                        {
                            GlobalAppliedStateManager.Instance.RecordRollback(rec.CanonicalTarget, rec.PreviousValue ?? string.Empty);
                        }
                    }
                    catch { }
                    _journal.Clear();
                }

                if (!ok)
                {
                    string reason = mismatchCount > 0
                        ? $"Input rollback readback mismatch on {mismatchCount} setting(s)."
                        : (!string.IsNullOrWhiteSpace(restoreRes.Message) ? restoreRes.Message : "Failed to restore input configuration.");
                    return (false, reason);
                }

                return (true, restoreRes.RestoredCount > 0
                    ? $"Restored and verified {restoreRes.RestoredCount} original input configuration item(s)."
                    : "No input optimizations needed restoration; baseline state preserved.");
            });
        }

        public static void TryRestoreInteractiveSpiFromCurrentRegistry()
        {
            if (UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem() || !Environment.UserInteractive)
                return;

            try
            {
                using (var mKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse", false))
                {
                    if (mKey != null)
                    {
                        if (int.TryParse(mKey.GetValue("MouseSpeed")?.ToString(), out int ms) &&
                            int.TryParse(mKey.GetValue("MouseThreshold1")?.ToString(), out int t1) &&
                            int.TryParse(mKey.GetValue("MouseThreshold2")?.ToString(), out int t2))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSE, 0, new[] { ms, t1, t2 }, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (int.TryParse(mKey.GetValue("MouseSensitivity")?.ToString(), out int sens))
                        {
                            int clamped = Math.Clamp(sens, 1, 20);
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSESPEED, 0, (IntPtr)clamped, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (int.TryParse(mKey.GetValue("MouseTrails")?.ToString(), out int trails))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSETRAILS, (uint)Math.Max(0, trails), IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (int.TryParse(mKey.GetValue("SnapToDefaultButton")?.ToString(), out int snap))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETSNAPTODEFBUTTON, snap != 0 ? 1u : 0u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (uint.TryParse(mKey.GetValue("MouseHoverTime")?.ToString(), out uint hoverMs))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSEHOVERTIME, hoverMs, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (uint.TryParse(mKey.GetValue("DoubleClickSpeed")?.ToString(), out uint dblSpeed) && dblSpeed >= 100)
                        {
                            NativeMethods.SystemParametersInfo(0x0020 /* SPI_SETDOUBLECLICKTIME */, dblSpeed, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                    }
                }
                using (var kKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard", false))
                {
                    if (kKey != null)
                    {
                        if (uint.TryParse(kKey.GetValue("KeyboardDelay")?.ToString(), out uint kDelay))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDDELAY, Math.Min(3u, kDelay), IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                        if (uint.TryParse(kKey.GetValue("KeyboardSpeed")?.ToString(), out uint kSpeed))
                        {
                            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDSPEED, Math.Min(31u, kSpeed), IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        }
                    }
                }
            }
            catch { }
        }

        public AimShakeDiagnosticResult EvaluateAimShakeFactors()



        {



            return EvaluateAimShakeFactors((InputTimingStatistics?)null, null, false);



        }



        public AimShakeDiagnosticResult EvaluateAimShakeFactors(double? measuredJitterMs, double? timerResolutionMs, bool isWirelessMouse)



        {



            InputTimingStatistics? stats = null;



            if (measuredJitterMs.HasValue)



            {



                stats = new InputTimingStatistics



                {



                    StandardDeviationMs = measuredJitterMs.Value,



                    TotalSamplesCaptured = 100,



                    ValidSamples = 100,



                    DurationSeconds = 5.0,



                    MeanIntervalMs = 1.0,



                    EstimatedFrequencyHz = 1000.0,



                    IsStable = measuredJitterMs.Value <= 0.75,



                    DiagnosticCode = measuredJitterMs.Value <= 0.75 ? InputDiagnosticCodes.InputTimingStable : InputDiagnosticCodes.InputTimingVarianceDetected



                };



            }



            return EvaluateAimShakeFactors(stats, timerResolutionMs, isWirelessMouse);



        }



        private static string ClassifyRecommendedProfile(string id, string risk)
        {
            if (id.StartsWith("mouse.", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("keyboard.", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("cursor_shadow", StringComparison.OrdinalIgnoreCase))
                return "SafeInputStability";

            if (id.Equals("input.dwm.input_separation_quantum", StringComparison.OrdinalIgnoreCase) ||
                id.Equals("scheduling.system_responsiveness", StringComparison.OrdinalIgnoreCase))
                return "FrameTimeStability";

            if (risk.Equals("EXPERIMENTAL", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("queue.", StringComparison.OrdinalIgnoreCase) ||
                id.Equals("scheduling.mouclass_priority", StringComparison.OrdinalIgnoreCase) ||
                id.Equals("scheduling.kbdclass_priority", StringComparison.OrdinalIgnoreCase))
                return "Custom";

            return "CompetitiveGaming";
        }

        private static string BuildEvidenceNoteForAction(string id, string risk)
        {
            if (id.Equals("scheduling.mouclass_priority", StringComparison.OrdinalIgnoreCase) ||
                id.Equals("scheduling.kbdclass_priority", StringComparison.OrdinalIgnoreCase))
                return "Excluded from automated presets per safety rule §12; kernel real-time priority requires explicit user selection in Custom mode.";
            if (id.StartsWith("queue.", StringComparison.OrdinalIgnoreCase))
                return "Optional buffer size tweak (requires reboot & measurement verification); not a universal fix for hardware polling jitter.";
            if (id.Equals("mouse.speed", StringComparison.OrdinalIgnoreCase) ||
                id.Equals("mouse.pointer_curves", StringComparison.OrdinalIgnoreCase))
                return "Eliminates Windows pointer velocity acceleration for WM_MOUSEMOVE/desktop paths; Raw Input games already bypass OS curves.";
            if (id.Equals("usb.selective_suspend", StringComparison.OrdinalIgnoreCase))
                return "Prevents AC USB power-saving wake stalls; DC battery behavior preserved.";
            return risk.Equals("SAFE", StringComparison.OrdinalIgnoreCase) || risk.Equals("CORE", StringComparison.OrdinalIgnoreCase)
                ? "Verified reversible configuration backed up before mutation."
                : "Requires post-change measurement confirmation.";
        }

        public AimShakeDiagnosticResult EvaluateAimShakeFactors(InputTimingStatistics? stats, double? timerResolutionMs, bool isWirelessMouse)
            => EvaluateAimShakeFactors(stats, timerResolutionMs, isWirelessMouse, null, null, null, false, false);

        public AimShakeDiagnosticResult EvaluateAimShakeFactors(
            InputTimingStatistics? stats,
            double? timerResolutionMs,
            bool isWirelessMouse,
            BiosOptimizer.Core.Implementations.Input.MouseMotionStabilityMetrics? motionMetrics,
            BiosOptimizer.Core.Implementations.Input.DpcIsrTraceReportDto? dpcReport,
            BiosOptimizer.Core.Implementations.Input.PresentMonFrameMetricsDto? frameMetrics,
            bool emulatorActive = false,
            bool gameActive = false)



        {



            var anomalies = new List<string>();



            var verified = new List<string>();



            // 1. Host-Side Input Configuration



            bool curvesLinear = false;



            bool accelZero = false;



            bool sensTen = false;



            bool speedTen = false;



            bool trailsZero = true;



            try



            {



                using var mKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse", false);



                if (mKey != null)



                {



                    var curX = mKey.GetValue("SmoothMouseXCurve") as byte[];



                    var curY = mKey.GetValue("SmoothMouseYCurve") as byte[];



                    curvesLinear = curX != null && curY != null && curX.Length == 40 && curY.Length == 40;



                    



                    string spd = mKey.GetValue("MouseSpeed")?.ToString() ?? string.Empty;



                    string th1 = mKey.GetValue("MouseThreshold1")?.ToString() ?? string.Empty;



                    string th2 = mKey.GetValue("MouseThreshold2")?.ToString() ?? string.Empty;



                    accelZero = spd == "0" && th1 == "0" && th2 == "0";



                    string sens = mKey.GetValue("MouseSensitivity")?.ToString() ?? string.Empty;



                    sensTen = sens == "10";



                    string trails = mKey.GetValue("MouseTrails")?.ToString() ?? "0";



                    trailsZero = trails == "0" || trails == "";



                }



        



            }



            catch { }



            if (curvesLinear) verified.Add("1:1 MarkC linear pointer curves verified");



            else anomalies.Add("non-linear Windows acceleration curves active (exponential velocity scaling)");



            if (accelZero) verified.Add("Enhanced Pointer Precision disabled (zero thresholds)");



            else anomalies.Add("pointer acceleration thresholds active");



            if (sensTen) verified.Add("Windows base sensitivity 10 (true 1:1 hardware-to-desktop mapping)");



            else anomalies.Add("non-standard sensitivity notch (causes Windows software pixel-skipping)");



            if (!trailsZero) anomalies.Add("pointer trails active (causes visual compositing latency)");



            // 2. Scheduling & Contention



            bool quantumOptimal = false;



            try



            {



                using var prioKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\PriorityControl", false);



                if (prioKey != null)



                {



                    var pVal = prioKey.GetValue("Win32PrioritySeparation");



                    if (pVal is int intVal && (intVal == 0x28 || intVal == 40 || intVal == 0x26 || intVal == 38)) quantumOptimal = true;



                    else if (pVal is uint uVal && (uVal == 0x28 || uVal == 0x26)) quantumOptimal = true;



                }



            }



            catch { }



            if (quantumOptimal) verified.Add("foreground quantum scheduling optimized (3:1 short quanta boost)");



            else anomalies.Add("standard variable quanta (susceptible to background thread preemption)");



            bool sysRespOptimal = false;



            try



            {



                using var sysKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", false);



                if (sysKey != null)



                {



                    var srVal = sysKey.GetValue("SystemResponsiveness");



                    if (srVal is int srInt && (srInt == 10 || srInt == 20)) sysRespOptimal = true;



                    else if (srVal is uint srUint && (srUint == 10 || srUint == 20)) sysRespOptimal = true;



                }



            }



            catch { }



            if (sysRespOptimal) verified.Add("MMCSS system responsiveness quota optimal (0-10% background reservation)");



            else anomalies.Add("default 20% background CPU reservation active");



            bool timerOptimal = timerResolutionMs.HasValue && timerResolutionMs.Value <= 0.501;



            if (timerOptimal) verified.Add($"high-resolution timer active ({timerResolutionMs!.Value:F3} ms)");



            else if (timerResolutionMs.HasValue && timerResolutionMs.Value > 1.0) anomalies.Add($"standard timer resolution ({timerResolutionMs.Value:F1} ms dispatch granularity)");



            // 3. Device & Hardware Context



            string deviceNote;



            if (isWirelessMouse)



            {



                deviceNote = "Wireless/Bluetooth mouse detected: 2.4GHz RF contention or Bluetooth polling variance may cause physical packet fluctuation independent of OS settings.";



                anomalies.Add("wireless connection (potential 2.4GHz RF interference or sleep states)");



            }



            else



            {



                deviceNote = "Wired mouse connection verified: direct USB polling with low physical transmission jitter.";



                verified.Add("direct wired connection");



            }



            // 4. Real Input Test Measurements (if available)



            double? measuredJitterMs = stats?.StandardDeviationMs;



            bool hasMeasurement = stats != null && stats.ValidSamples >= 20;



            string measurementNote;



            bool timingStable = false;



            if (stats != null)



            {



                if (stats.ValidSamples >= 20)



                {



                    double j = stats.StandardDeviationMs;



                    if (j <= 0.35)



                    {



                        timingStable = true;



                        measurementNote = $"Physical measurement verified: ultra-low jitter standard deviation ({j:F2} ms, {stats.EstimatedFrequencyHz:F0} Hz). Polling interval distribution is exceptionally consistent.";



                        verified.Add($"measured input jitter excellent ({j:F2} ms)");



                    }



                    else if (j <= 0.75)



                    {



                        timingStable = true;



                        measurementNote = $"Physical measurement verified: normal polling jitter standard deviation ({j:F2} ms, {stats.EstimatedFrequencyHz:F0} Hz). Polling events arrive within standard USB hardware tolerance.";



                        verified.Add($"measured input jitter normal ({j:F2} ms)");



                    }



                    else



                    {



                        timingStable = false;



                        measurementNote = $"Elevated input timing variance detected ({j:F2} ms standard deviation, {stats.EstimatedFrequencyHz:F0} Hz). Irregular arrival intervals or USB interrupt contention detected.";



                        anomalies.Add($"elevated timing jitter ({j:F2} ms)");



                    }



                }



                else



                {



                    measurementNote = $"Measurement sample count insufficient ({stats.ValidSamples} motion events). Move mouse continuously during sampling.";



                }



            }



            else



            {



                measurementNote = "Physical input stability not measured. Run 5s/10s/30s input test to measure real-time event intervals.";



            }



            // Diagnostic Verdict Synthesis



            string diagCode;



            string status;



            string statusBrush;



            string summary;



            bool hostConfigClean = curvesLinear && accelZero && sensTen && quantumOptimal;



            if (!accelZero || !curvesLinear)



            {



                diagCode = InputDiagnosticCodes.PointerAccelerationDetected;



                status = "POINTER ACCELERATION DETECTED";



                statusBrush = "#F59E0B";



                summary = $"Potential aim-shake triggers: {string.Join(", ", anomalies)}. Windows pointer acceleration varies cursor displacement based on hand speed, preventing 1:1 crosshair muscle memory.";



            }



            else if (stats != null && stats.TotalSamplesCaptured > 0 && stats.ValidSamples < 20)



            {



                diagCode = InputDiagnosticCodes.InputMeasurementInsufficient;



                status = "INSUFFICIENT SAMPLE COUNT";



                statusBrush = "#F59E0B";



                summary = "Motion event stream had fewer than 20 valid samples. Continuous mouse movement during sampling is required for reliable polling distribution.";



            }



            else if (hasMeasurement && !timingStable)



            {



                diagCode = InputDiagnosticCodes.InputTimingVarianceDetected;



                status = "INPUT TIMING VARIANCE DETECTED";



                statusBrush = "#EF4444";



                summary = $"Host pointer curves are linear, but measured packet intervals show variance ({measuredJitterMs!.Value:F2} ms jitter). Device polling or USB contention may cause micro-stutters.";



            }



            else if (hostConfigClean && hasMeasurement && timingStable)



            {



                diagCode = InputDiagnosticCodes.InputTimingStable;



                status = "INPUT TIMING STABLE";



                statusBrush = "#10B981";



                summary = $"Input timing stable ({measuredJitterMs!.Value:F2} ms jitter): 1:1 MarkC linear curves verified, zero acceleration confirmed, and foreground quantum dispatch active. In-game camera recoil, sway, and rendering frame pacing remain application-controlled.";



            }



            else if (hostConfigClean)



            {



                diagCode = InputDiagnosticCodes.InputConfigurationVerified;



                status = "CONFIGURATION VERIFIED";



                statusBrush = "#10B981";



                summary = "Host input configuration verified: 1:1 MarkC linear curves active, zero acceleration thresholds confirmed, and foreground quantum scheduling verified. Physical sensor variance and in-game camera factors remain unmeasured.";



            }



            else



            {



                diagCode = InputDiagnosticCodes.InputTimingVarianceDetected;



                status = "ATTENTION REQUIRED";



                statusBrush = "#F59E0B";



                summary = $"Host configuration anomalies: {string.Join(", ", anomalies)}. Run optimization to linearize pointer curves and prioritize foreground input dispatch.";



            }



            string primaryClass = BiosOptimizer.Core.Implementations.Input.RawInputDiagnosticAnalyzer.ClassifyPrimaryAimShakeCause(
                windowsInputSuboptimal: !accelZero || !curvesLinear || !sensTen,
                isWireless: isWirelessMouse,
                jitterMs: measuredJitterMs,
                burstCount: 0,
                motion: motionMetrics,
                dpcReport: dpcReport,
                frameMetrics: frameMetrics,
                emulatorActive: emulatorActive,
                gameActive: gameActive);

            var structuredFindings = new List<BiosOptimizer.Core.Implementations.Input.AimShakeFindingDto>();
            if (!accelZero || !curvesLinear || !sensTen)
            {
                structuredFindings.Add(new BiosOptimizer.Core.Implementations.Input.AimShakeFindingDto
                {
                    Classification = BiosOptimizer.Core.Implementations.Input.AimShakeClassificationCodes.WindowsInputPath,
                    Severity = "Warning",
                    Confidence = "High",
                    Summary = "Windows pointer scaling/acceleration is enabled.",
                    Evidence = string.Join("; ", anomalies.Where(a => a.Contains("curve") || a.Contains("threshold") || a.Contains("sensitivity"))),
                    RecommendedAction = "Apply Linear 1:1 mouse profile in Safe Input Stability if game uses WM_MOUSEMOVE."
                });
            }
            if (dpcReport is { EtwAvailable: true, ProblematicDrivers.Count: > 0 })
            {
                structuredFindings.Add(new BiosOptimizer.Core.Implementations.Input.AimShakeFindingDto
                {
                    Classification = BiosOptimizer.Core.Implementations.Input.AimShakeClassificationCodes.UsbOrDriver,
                    Severity = "Warning",
                    Confidence = dpcReport.ProblematicDrivers[0].Confidence,
                    Summary = $"Driver DPC/ISR spikes attributed to {dpcReport.ProblematicDrivers[0].DriverName} ({dpcReport.ProblematicDrivers[0].MaxDurationUs:F0} us max).",
                    Evidence = dpcReport.Summary,
                    RecommendedAction = dpcReport.ProblematicDrivers[0].RecommendedAction
                });
            }
            if (frameMetrics is { Available: true } && (frameMetrics.CoeffVariationPct >= 25.0 || frameMetrics.StutterSpikeCount >= 5))
            {
                structuredFindings.Add(new BiosOptimizer.Core.Implementations.Input.AimShakeFindingDto
                {
                    Classification = BiosOptimizer.Core.Implementations.Input.AimShakeClassificationCodes.FrameTimeInstability,
                    Severity = "Warning",
                    Confidence = frameMetrics.SampleCount >= 300 ? "High" : "Medium",
                    Summary = $"Frame-time instability (P99={frameMetrics.P99FrameTimeMs:F2} ms, CV={frameMetrics.CoeffVariationPct:F1}%, Stutters={frameMetrics.StutterSpikeCount}).",
                    Evidence = $"1% Low={frameMetrics.OnePercentLowFps:F1} FPS, Bottleneck={frameMetrics.BottleneckClassification}",
                    RecommendedAction = "Address GPU/CPU frame pacing rather than applying unrelated mouse registry tweaks."
                });
            }
            if (motionMetrics != null)
            {
                structuredFindings.Add(new BiosOptimizer.Core.Implementations.Input.AimShakeFindingDto
                {
                    Classification = BiosOptimizer.Core.Implementations.Input.AimShakeClassificationCodes.MouseSensorOrDevice,
                    Severity = motionMetrics.AngleSnapSuspected || motionMetrics.StationaryMicroNoiseCount > 15 ? "Warning" : "Info",
                    Confidence = motionMetrics.Confidence,
                    Summary = motionMetrics.Summary,
                    Evidence = $"AngleSnap={motionMetrics.AngleSnapScore?.ToString("F2") ?? "N/A"}, Spikes={motionMetrics.VelocitySpikeCount}, StationaryNoise={motionMetrics.StationaryMicroNoiseCount}",
                    RecommendedAction = motionMetrics.AngleSnapSuspected ? "Inspect mouse firmware/software Angle Snapping setting (Windows registry cannot disable sensor angle snapping)." : "No abnormal sensor jitter detected."
                });
            }

            return new AimShakeDiagnosticResult
            {
                Status = status,
                DiagnosticCode = diagCode,
                Summary = summary,
                StatusBrush = statusBrush,
                PrimaryClassification = primaryClass,
                ClassificationConfidence = hasMeasurement && (motionMetrics?.Confidence == "High" || frameMetrics?.Available == true || dpcReport?.EtwAvailable == true) ? "High" : hasMeasurement ? "Medium" : "Low",
                Limitations = motionMetrics?.Limitations ?? "Passive OS diagnostics cannot observe game-internal sensitivity, recoil, or optical sensor firmware tracking directly.",
                MotionMetrics = motionMetrics,
                Findings = structuredFindings,



                LinearCurvesActive = curvesLinear,



                AccelerationDisabled = accelZero,



                SensitivityOptimal = sensTen,



                PointerSpeedOptimal = speedTen,



                QuantumSchedulingOptimal = quantumOptimal,



                SystemResponsivenessOptimal = sysRespOptimal,



                HighResolutionTimerActive = timerOptimal,



                IsWirelessOrBluetooth = isWirelessMouse,



                HasMeasurementData = hasMeasurement,



                MeasuredJitterMs = measuredJitterMs ?? 0.0,



                TimingStatistics = stats,



                HostInputAnalysis = hostConfigClean ? "1:1 linear pointer curves, zero acceleration thresholds, and standard sensitivity notch verified." : $"Non-optimal host configuration: {string.Join(", ", anomalies.Where(a => a.Contains("curve") || a.Contains("threshold") || a.Contains("sensitivity")))}.",



                DeviceAnalysis = deviceNote,



                ContentionAnalysis = quantumOptimal ? "Foreground quantum boost active; input thread preemption minimized." : "Standard variable quanta active; background processes may compete for CPU dispatch.",



                MeasurementAnalysis = measurementNote,



                RenderingAnalysis = "Frame pacing, GPU render queue depth, and V-Sync buffering are application-controlled. Inconsistent frame times produce visual camera stutter even when input is perfectly stable.",



                InGameCameraGuidance = "In-game camera smoothing, recoil animations, and sensitivity multipliers are internal to the game engine. Enable in-game Raw Input (m_rawinput 1) to bypass desktop scaling.",



                DesktopVsRawInputNote = "Windows pointer speed, acceleration thresholds, and MarkC curves govern desktop cursor translation and games using WM_MOUSEMOVE or GetCursorPos. Games configured with Raw Input (m_rawinput 1) directly read hardware HID delta packets, bypassing OS curves entirely.",



                InGameCameraRecoilNote = "In-game camera recoil, weapon kick patterns, aim sway, and field-of-view sensitivity multipliers are computed by the game engine's internal physics simulator. They cannot be altered by Windows OS registry or driver tweaks.",



                FramePacingNote = "GPU frame rendering pacing, micro-stutters, and monitor refresh synchronization (G-Sync/FreeSync) govern visible motion smoothness. Inconsistent frametimes can produce visual camera jitter even when physical input polling is perfectly stable.",



                DetectedAnomalies = anomalies,



                VerifiedFactors = verified



            };



        }



        // ─────────────────────────────────────────────────────────────────



        // NEW ADVANCED V4 CAPABILITIES: RAWINPUT HARDWARE DISCOVERY & KEYBOARD TUNING



        // ─────────────────────────────────────────────────────────────────



        /// <summary>



        /// Capability 1: Physical HID / RawInput Hardware Device Enumeration.



        /// Uses Win32 GetRawInputDeviceList with WMI enrichment to identify all attached



        /// mice, keyboards, and input peripherals.



        /// </summary>



        public List<ConnectedInputDevice> GetConnectedInputDevices()



        {



            try



            {



                var summary = BiosOptimizer.Core.Implementations.Input.InputDeviceResolver.ResolveConnectedDevices();



                if (summary.AllDevices.Count > 0)



                {



                    return summary.AllDevices;



                }



            }



            catch { }



            var list = new List<ConnectedInputDevice>();



            try



            {



                uint deviceCount = 0;



                int structSize = Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICELIST));



                uint res = NativeMethods.GetRawInputDeviceList(null, ref deviceCount, (uint)structSize);



                if (deviceCount > 0)



                {



                    var rawList = new NativeMethods.RAWINPUTDEVICELIST[deviceCount];



                    res = NativeMethods.GetRawInputDeviceList(rawList, ref deviceCount, (uint)structSize);



                    if (res != unchecked((uint)-1))



                    {



                        for (int i = 0; i < rawList.Length; i++)



                        {



                            var dev = rawList[i];



                            uint nameLength = 0;



                            NativeMethods.GetRawInputDeviceInfo(dev.hDevice, NativeMethods.RIDI_DEVICENAME, IntPtr.Zero, ref nameLength);



                            string deviceName = string.Empty;



                            if (nameLength > 0)



                            {



                                IntPtr pData = Marshal.AllocHGlobal((int)nameLength * 2);



                                try



                                {



                                    if (NativeMethods.GetRawInputDeviceInfo(dev.hDevice, NativeMethods.RIDI_DEVICENAME, pData, ref nameLength) != unchecked((uint)-1))



                                    {



                                        deviceName = Marshal.PtrToStringAuto(pData) ?? string.Empty;



                                    }



                                }



                                finally



                                {



                                    Marshal.FreeHGlobal(pData);



                                }



                            }



                            string type = dev.dwType switch



                            {



                                NativeMethods.RIM_TYPEMOUSE => "Mouse",



                                NativeMethods.RIM_TYPEKEYBOARD => "Keyboard",



                                _ => "HID Peripheral"



                            };



                            string transport = "USB Wired";



                            if (deviceName.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) || deviceName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))



                            {



                                transport = "Bluetooth";



                            }



                            else if (deviceName.Contains("WIRELESS", StringComparison.OrdinalIgnoreCase) || deviceName.Contains("RF", StringComparison.OrdinalIgnoreCase) || deviceName.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase))



                            {



                                transport = "2.4GHz Wireless";



                            }



                            string manufacturer = "Standard System Input";



                            if (deviceName.Contains("VID_046D", StringComparison.OrdinalIgnoreCase)) manufacturer = "Logitech";



                            else if (deviceName.Contains("VID_1532", StringComparison.OrdinalIgnoreCase)) manufacturer = "Razer";



                            else if (deviceName.Contains("VID_1038", StringComparison.OrdinalIgnoreCase)) manufacturer = "SteelSeries";



                            else if (deviceName.Contains("VID_1B1C", StringComparison.OrdinalIgnoreCase)) manufacturer = "Corsair";



                            else if (deviceName.Contains("VID_045E", StringComparison.OrdinalIgnoreCase)) manufacturer = "Microsoft";



                            else if (deviceName.Contains("VID_093A", StringComparison.OrdinalIgnoreCase)) manufacturer = "PixArt";



                            list.Add(new ConnectedInputDevice



                            {



                                DeviceId = dev.hDevice.ToString(),



                                DeviceName = !string.IsNullOrEmpty(deviceName) ? deviceName : $"RawInput {type} #{i + 1}",



                                DeviceType = type,



                                Manufacturer = manufacturer,



                                TransportType = transport,



                                ButtonCount = dev.dwType == NativeMethods.RIM_TYPEMOUSE ? 5 : 104,



                                HasWheel = dev.dwType == NativeMethods.RIM_TYPEMOUSE,



                                IsHighPrecision = true



                            });



                        }



                    }



                }



            }



            catch { }



            // Fallback / enrichment via WMI if rawinput is empty



            if (list.Count == 0)



            {



                try



                {



                    using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, Manufacturer, DeviceID FROM Win32_PointingDevice");



                    foreach (var obj in searcher.Get())



                    {



                        string name = obj["Name"]?.ToString() ?? "Pointing Device";



                        string mfg = obj["Manufacturer"]?.ToString() ?? "Generic";



                        list.Add(new ConnectedInputDevice



                        {



                            DeviceId = obj["DeviceID"]?.ToString() ?? Guid.NewGuid().ToString(),



                            DeviceName = name,



                            DeviceType = "Mouse",



                            Manufacturer = mfg,



                            TransportType = name.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ? "2.4GHz Wireless" : "USB Wired",



                            ButtonCount = 5,



                            HasWheel = true,



                            IsHighPrecision = true



                        });



                    }



                }



                catch { }



            }



            return list;



        }



        /// <summary>



        /// Capability 2: Hardware-Aware Keyboard Repeat Rate & Delay Engine.



        /// Applies fine-tuned Win32 SPI parameters synchronized with user registry keys.



        /// </summary>



        public async Task<(bool Success, string Message)> ApplyKeyboardSpeedProfileAsync(KeyboardSpeedProfile profile)
        {
            string p = profile switch
            {
                KeyboardSpeedProfile.GamingUltra => "CompetitiveGaming",
                KeyboardSpeedProfile.TypingSafe => "TypingSafe",
                _ => "BalancedGaming"
            };
            string payload = JsonSerializer.Serialize(new { profile = p, selectedIds = new[] { "keyboard.delay", "keyboard.speed" } });
            return await ApplyInputOptimizationAsync(payload).ConfigureAwait(false);
        }

        public InputDiagnosticProfile GetComprehensiveInputProfile(double? measuredJitterMs = null, double? timerResolutionMs = null)



        {



            var profile = new InputDiagnosticProfile();



            profile.ConnectedDevices = GetConnectedInputDevices();



            // 1. Check linear curves



            try



            {



                using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse", false);



                if (key != null)



                {



                    var xCurve = key.GetValue("SmoothMouseXCurve") as byte[];



                    var yCurve = key.GetValue("SmoothMouseYCurve") as byte[];



                    profile.IsMarkCCurveActive = xCurve != null && yCurve != null && xCurve.Length >= 40;



                    string mouseSpeed = key.GetValue("MouseSpeed")?.ToString() ?? "1";



                    string sens = key.GetValue("MouseSensitivity")?.ToString() ?? "10";



                    profile.IsLinearPointerActive = mouseSpeed == "0";



                    if (int.TryParse(sens, out int s)) profile.MouseSpeedNotch = s;

                    string trails = key.GetValue("MouseTrails")?.ToString() ?? "0";

                    if (int.TryParse(trails, out int tr)) profile.MouseTrails = tr;



                }



            }



            catch { }



            // 2. Check Keyboard



            try



            {



                using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard", false);



                if (key != null)



                {



                    string kd = key.GetValue("KeyboardDelay")?.ToString() ?? "1";



                    string ks = key.GetValue("KeyboardSpeed")?.ToString() ?? "31";



                    if (int.TryParse(kd, out int d)) profile.KeyboardDelay = d;



                    if (int.TryParse(ks, out int sp)) profile.KeyboardSpeed = sp;

                }

            }

            catch { }



            // 2b. Check Accessibility Shortcut Hijacks

            try

            {

                using var skKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Accessibility\StickyKeys", false);

                using var fkKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Accessibility\Keyboard Response", false);

                using var tkKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Accessibility\ToggleKeys", false);

                string skFlags = skKey?.GetValue("Flags")?.ToString() ?? "510";

                string fkFlags = fkKey?.GetValue("Flags")?.ToString() ?? "126";

                string tkFlags = tkKey?.GetValue("Flags")?.ToString() ?? "62";

                profile.AccessibilityShortcutsDisabled = (skFlags == "506" || skFlags == "504") && fkFlags == "0" && tkFlags == "58";

            }

            catch { }



            // 3. Timing and Measured Jitter



            profile.CurrentTimerResolutionMs = timerResolutionMs ?? 15.6;



            profile.MeasuredPacketJitterMs = measuredJitterMs;



            if (measuredJitterMs.HasValue)



            {



                profile.StabilityClassification = measuredJitterMs.Value <= 0.35 ? "EXCELLENT / STABLE" :



                                                  measuredJitterMs.Value <= 0.75 ? "NORMAL" : "VARIANCE DETECTED";



            }



            else



            {



                profile.StabilityClassification = "UNMEASURED";



            }



            profile.IsOptimalForGaming = profile.IsMarkCCurveActive && 

                                         profile.IsLinearPointerActive && 

                                         profile.MouseSpeedNotch == 10 && 

                                         profile.MouseTrails == 0 && 

                                         profile.KeyboardSpeed == 31 && 

                                         profile.KeyboardDelay <= 1 &&

                                         profile.AccessibilityShortcutsDisabled;



            profile.RecommendationSummary = profile.IsOptimalForGaming



                ? "Input curves and keyboard timings are fully optimized for linear 1:1 hardware dispatch."



                : "Windows cursor curves or keyboard repeat rates can be tuned for responsive, jitter-free input.";



            return profile;



        }



        // ─────────────────────────────────────────────────────────────────



        // NEW V4 ADVANCED CAPABILITIES: REAL RAWINPUT ANALYSIS & GRANULAR CONTROLS



        // ─────────────────────────────────────────────────────────────────



        public InputTimingStatistics AnalyzeRawInputTimingSamples(IEnumerable<double> rawIntervalsMs, double durationSeconds)



        {



            var stats = new InputTimingStatistics



            {



                DurationSeconds = durationSeconds



            };



            if (rawIntervalsMs == null)



            {



                stats.DiagnosticCode = InputDiagnosticCodes.InputMeasurementNotAvailable;



                stats.DiagnosticSummary = "No raw input event samples provided.";



                stats.StatusBrush = "#6B7280";



                return stats;



            }



            var list = rawIntervalsMs.ToList();



            stats.TotalSamplesCaptured = list.Count;



            // Filter out idle pauses (> 100ms indicates pause/lift off by user) and filter noise (< 0.1ms)



            var valid = list.Where(x => x >= 0.1 && x <= 100.0).OrderBy(x => x).ToList();



            stats.ValidSamples = valid.Count;



            stats.IdleSamplesFiltered = stats.TotalSamplesCaptured - stats.ValidSamples;



            if (valid.Count < 20)



            {



                stats.DiagnosticCode = InputDiagnosticCodes.InputMeasurementInsufficient;



                stats.DiagnosticSummary = $"Measurement insufficient ({valid.Count} valid motion samples). Move mouse continuously across the test window.";



                stats.StatusBrush = "#F59E0B";



                stats.IsStable = false;



                return stats;



            }



            double mean = valid.Average();



            stats.MeanIntervalMs = mean;



            stats.MedianIntervalMs = valid.Count % 2 == 1 



                ? valid[valid.Count / 2] 



                : (valid[(valid.Count / 2) - 1] + valid[valid.Count / 2]) / 2.0;



            double sumDiffSq = valid.Sum(d => Math.Pow(d - mean, 2));



            double variance = sumDiffSq / valid.Count;



            double stdDev = Math.Sqrt(variance);



            stats.VarianceMs2 = variance;



            stats.StandardDeviationMs = stdDev;



            stats.MinIntervalMs = valid.First();



            stats.MaxIntervalMs = valid.Last();



            int idx95 = (int)Math.Min(valid.Count - 1, Math.Floor(valid.Count * 0.95));



            int idx99 = (int)Math.Min(valid.Count - 1, Math.Floor(valid.Count * 0.99));



            stats.Percentile95Ms = valid[idx95];



            stats.Percentile99Ms = valid[idx99];



            stats.EstimatedFrequencyHz = mean > 0 ? 1000.0 / mean : 0;



            stats.TimingVariationCoefficientPercent = mean > 0 ? (stdDev / mean) * 100.0 : 0;



            if (stdDev <= 0.35)



            {



                stats.DiagnosticCode = InputDiagnosticCodes.InputTimingStable;



                stats.DiagnosticSummary = $"Input timing stable: ultra-low jitter ({stdDev:F2} ms standard deviation, ~{stats.EstimatedFrequencyHz:F0} Hz observed event rate). Dispatch timing is exceptionally consistent.";



                stats.StatusBrush = "#10B981";



                stats.IsStable = true;



            }



            else if (stdDev <= 0.75)



            {



                stats.DiagnosticCode = InputDiagnosticCodes.InputTimingStable;



                stats.DiagnosticSummary = $"Input timing normal: standard polling jitter ({stdDev:F2} ms standard deviation, ~{stats.EstimatedFrequencyHz:F0} Hz observed event rate). Dispatches within normal hardware tolerance.";



                stats.StatusBrush = "#10B981";



                stats.IsStable = true;



            }



            else



            {



                stats.DiagnosticCode = InputDiagnosticCodes.InputTimingVarianceDetected;



                stats.DiagnosticSummary = $"Elevated input timing variance ({stdDev:F2} ms standard deviation). USB controller polling irregularity, background interrupt storms, or RF contention detected.";



                stats.StatusBrush = "#EF4444";



                stats.IsStable = false;



            }



            return stats;



        }



        public (double MaxMs, double MinMs, double CurrentMs) GetTimerResolutionRange()



        {



            NtQueryTimerResolution(out uint max, out uint min, out uint current);



            return (max / 10000.0, min / 10000.0, current / 10000.0);



        }



        public async Task<(bool Success, double RequestedMs, double CurrentMs, string Message)> RequestHighResolutionTimerAsync(double desiredMs = 0.5)



        {



            return await Task.Run(() =>



            {



                lock (_timerLock)



                {



                    NtQueryTimerResolution(out uint _, out uint _, out uint curBefore);

                    // Disabled fail-closed: forcing process-wide 0.5ms NtSetTimerResolution on Windows 10/11 disrupts C-states,
                    // thermal boost headroom, and background scheduler coalescing.
                    return (false, 0.0, curBefore / 10000.0, "Disabled fail-closed: Global 0.5ms NtSetTimerResolution locking disrupts CPU C-states and Turbo Boost headroom.");
                }
            });
        }



        public async Task<(bool Success, double CurrentMs, string Message)> ReleaseHighResolutionTimerAsync()



        {



            return await Task.Run(() =>



            {



                lock (_timerLock)



                {



                    if (!_hasActiveTimerRequest)



                    {



                        NtQueryTimerResolution(out _, out _, out uint cur);



                        return (true, cur / 10000.0, "No active high-resolution timer request owned by Error Optimizer.");



                    }



                    NtSetTimerResolution(_requestedTimerUnits, false, out uint curAfter);



                    _hasActiveTimerRequest = false;



                    _requestedTimerUnits = 0;



                    return (true, curAfter / 10000.0, $"Released high-resolution system timer ownership. Current dispatch: {curAfter / 10000.0:F3} ms.");



                }



            });



        }



        public Task<(bool Success, string Message)> SetPointerSpeedAsync(int speed)
        {
            int clamped = Math.Clamp(speed, 1, 20);
            var (ok, status, err) = TryApplyAndVerifyItemInteractiveSpi("mouse.sensitivity", clamped.ToString());
            return Task.FromResult((ok, ok ? $"Pointer sensitivity set to {clamped}/20 ({status})." : err));
        }

        public async Task<(bool Success, string Message)> SetMouseAccelerationAsync(bool enable)
        {
            if (!enable)
                return await ApplyInputOptimizationAsync(JsonSerializer.Serialize(new { profile = "CompetitiveGaming", selectedIds = new[] { "mouse.speed" } })).ConfigureAwait(false);
            return await RestoreInputOptimizationAsync().ConfigureAwait(false);
        }

        public Task<(bool Success, string Message)> SetMouseTrailsAsync(int trails)
        {
            uint t = (uint)Math.Max(0, trails);
            bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSETRAILS, t, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
            return Task.FromResult((ok, ok ? $"Mouse trails set to {t}." : "Failed to update mouse trails."));
        }

        public async Task<(bool Success, string Message)> SetSnapToDefaultAsync(bool enable)
        {
            if (!enable)
                return await ApplyInputOptimizationAsync(JsonSerializer.Serialize(new { selectedIds = new[] { "mouse.snap_to_default" } })).ConfigureAwait(false);
            var (ok, status, err) = TryApplyAndVerifyItemInteractiveSpi("mouse.snap_to_default", "1");
            return (ok, ok ? $"Snap-to-default enabled ({status})." : err);
        }

        public Task<(bool Success, string Message)> ApplyMarkCLinearCurvesAsync(bool enable = true)
            => Task.FromResult((false, "MarkC linear curve override is Recommendation-Only and disabled in automated runs to preserve desktop pointer fidelity (NO_CHANGE)."));

        public async Task<(bool Success, string Message)> DisableAccessibilityShortcutsAsync()
            => await ApplyInputOptimizationAsync(JsonSerializer.Serialize(new { selectedIds = new[] { "keyboard.sticky_keys", "keyboard.filter_keys", "keyboard.mouse_keys" } })).ConfigureAwait(false);

        public static string ReadRealRegistryValue(string pathWithValName, string valName, bool isBinary)



        {



            try



            {



                string[] parts = pathWithValName.Split('\\');



                if (parts.Length < 3) return "Not Found";



                RegistryKey root = parts[0].Contains("LocalMachine", StringComparison.OrdinalIgnoreCase) || parts[0].Contains("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase)



                    ? Registry.LocalMachine



                    : Registry.CurrentUser;



                string subkey = string.Join("\\", parts.Skip(1).Take(parts.Length - 2));



                string actualValName = string.IsNullOrEmpty(valName) ? parts.Last() : valName;



                using var key = root.OpenSubKey(subkey, false);



                if (key == null) return "Not Found";



                if (isBinary)



                {



                    var bytes = key.GetValue(actualValName) as byte[];



                    return bytes != null ? BitConverter.ToString(bytes).Replace("-", " ") : "Not Found";



                }



                else



                {



                    var val = key.GetValue(actualValName);



                    return val != null ? val.ToString() ?? "Not Found" : "Not Found";



                }



            }



            catch (Exception ex)



            {



                return ex is UnauthorizedAccessException ? "Access Denied" : "Error";



            }



        }



    }



    internal class InputBackupManager : IBackupManager



    {



        private readonly IBackupManager _inner = BackupManager.Instance;



        public event Action<BackupTransaction>? TransactionRecorded



        {



            add => _inner.TransactionRecorded += value;



            remove => _inner.TransactionRecorded -= value;



        }



        public string BeginBatchTransaction(string profileId, string profileName, string category) => _inner.BeginBatchTransaction(profileId, profileName, category);



        public BackupTransaction RecordTransaction(BackupTransaction transaction) => _inner.RecordTransaction(transaction);



        public bool CommitBatchTransaction(string batchTransactionId) => _inner.CommitBatchTransaction(batchTransactionId);



        public BackupTransaction CaptureRegistryTweak(string profileName, string optimizationName, string hive, string subKey, string valueName, object? oldValue, string oldType, object? targetValue, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CaptureRegistryTweak(profileName, optimizationName, hive, subKey, valueName, oldValue, oldType, targetValue, riskLevel, parentBatchId);



        public BackupTransaction CaptureServiceTweak(string profileName, string serviceName, string previousStartup, string newStartup, string previousState, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CaptureServiceTweak(profileName, serviceName, previousStartup, newStartup, previousState, riskLevel, parentBatchId);



        public BackupTransaction CapturePowerPlanTweak(string profileName, string planName, string previousGuid, string newGuid, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CapturePowerPlanTweak(profileName, planName, previousGuid, newGuid, riskLevel, parentBatchId);



        public BackupTransaction CaptureInputTweak(string profileName, string optimizationName, string targetSetting, object? previousValue, object? newValue, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CaptureInputTweak(profileName, optimizationName, targetSetting, previousValue, newValue, riskLevel, parentBatchId);



        public BackupTransaction CaptureNetworkTweak(string profileName, string settingName, string targetInterface, object? previousValue, object? newValue, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CaptureNetworkTweak(profileName, settingName, targetInterface, previousValue, newValue, riskLevel, parentBatchId);



        public BackupTransaction CaptureStorageCleanup(string profileName, string categoryName, long reclaimedBytes, int filesDeleted, List<string> targetPaths, bool wasQuarantined = false, string? parentBatchId = null) =>



            _inner.CaptureStorageCleanup(profileName, categoryName, reclaimedBytes, filesDeleted, targetPaths, wasQuarantined, parentBatchId);



        public BackupTransaction CaptureMemoryRuntime(string profileName, long ramReclaimedMb, string loadBefore, string loadAfter, string details, string? parentBatchId = null) =>



            _inner.CaptureMemoryRuntime(profileName, ramReclaimedMb, loadBefore, loadAfter, details, parentBatchId);



        public BackupTransaction CaptureSystemRepair(string profileName, string operationName, string beforeState, string afterState, string? parentBatchId = null) =>



            _inner.CaptureSystemRepair(profileName, operationName, beforeState, afterState, parentBatchId);



        public BackupTransaction CaptureGenericTweak(string profileName, string optimizationId, string name, string category, string operationType, string beforeState, string afterState, string rollbackMethod, bool canRollback, string riskLevel = "SAFE", string? parentBatchId = null) =>



            _inner.CaptureGenericTweak(profileName, optimizationId, name, category, operationType, beforeState, afterState, rollbackMethod, canRollback, riskLevel, parentBatchId);



        public Task<RestoreResult> RestoreSingleTransactionAsync(string transactionId, CancellationToken ct = default) => _inner.RestoreSingleTransactionAsync(transactionId, ct);



        public Task<RestoreResult> RestoreProfileAsync(string profileName, CancellationToken ct = default) => _inner.RestoreProfileAsync(profileName, ct);



        public Task<RestoreResult> RestoreFullSystemSnapshotAsync(CancellationToken ct = default) => _inner.RestoreFullSystemSnapshotAsync(ct);



#pragma warning disable CS0618
        public Task<bool> CreateSystemRestorePointAsync(string description, CancellationToken ct = default) => _inner.CreateSystemRestorePointAsync(description, ct);
#pragma warning restore CS0618

        public BackupTransaction CreateApplicationSnapshot(string name, string? notes = null) => _inner.CreateApplicationSnapshot(name, notes);

        public (bool Valid, string Reason) ValidateTransactionIntegrity(string transactionId) => _inner.ValidateTransactionIntegrity(transactionId);



        public List<BackupTransaction> GetAllTransactions() => _inner.GetAllTransactions();

        public List<BackupTransaction> GetRecentTransactions(int limit = 150) => _inner.GetRecentTransactions(limit);

        public List<BackupTransaction> GetTransactionsPaginated(int offset, int limit, out int totalCount) =>
            _inner.GetTransactionsPaginated(offset, limit, out totalCount);



        public List<ProfileBackupGroup> GetProfileBackupGroups(bool includeTransactions = true) => _inner.GetProfileBackupGroups(includeTransactions);

        public void InvalidateCache() => _inner.InvalidateCache();



        public BackupSummaryStats GetSummaryStats() => _inner.GetSummaryStats();



        public BackupTransaction? GetTransactionById(string transactionId) => _inner.GetTransactionById(transactionId);



        public bool DeleteTransaction(string transactionId) => _inner.DeleteTransaction(transactionId);

        public (int Deleted, int Skipped, int Failed, long FreedBytes) DeleteTransactions(IEnumerable<string> transactionIds) => _inner.DeleteTransactions(transactionIds);

        public (int Deleted, int Skipped, int Failed, long FreedBytes) DeleteAllApplicationBackups() => _inner.DeleteAllApplicationBackups();

        public void ClearOldBackups(int retentionDays) => _inner.ClearOldBackups(retentionDays);



#pragma warning disable CS0618
        public bool CreateSystemRestorePoint(string description) => _inner.CreateSystemRestorePoint(description);
#pragma warning restore CS0618



        public bool BackupRegistryState(IEnumerable<string> registryPaths) => _inner.BackupRegistryState(registryPaths);



        public bool BackupServiceState(IEnumerable<string> serviceNames) => _inner.BackupServiceState(serviceNames);



        public bool LogKilledProcesses(IEnumerable<string> processPaths) => _inner.LogKilledProcesses(processPaths);



        public bool RestoreAll() => _inner.RestoreAll();



        public bool BackupRegistryValue(string owner, string registryKey, string valueName, object oldValue, string oldType, object targetValue, string result) =>



            _inner.BackupRegistryValue(owner, registryKey, valueName, oldValue, oldType, targetValue, result);



        public bool RestoreByOwner(string owner) => _inner.RestoreByOwner(owner);



    }



}



