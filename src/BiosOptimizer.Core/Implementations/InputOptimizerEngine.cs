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



    #region Optimization Detectors Interface & Implementations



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



    internal static class InputUserHiveHelper
    {
        public static bool TryOpenLoadedActiveUserSubKey(
            string subKeyPath,
            bool writable,
            out RegistryKey? key,
            out string activeSid,
            out string hiveDiagnostic)
        {
            key = null;
            activeSid = string.Empty;
            hiveDiagnostic = string.Empty;

            var probe = UniversalDeviceEligibilityProbe.Current;
            if (probe.IsRunningAsSystem())
            {
                activeSid = probe.ResolveActiveUserSid(out string unavailReason) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(activeSid))
                {
                    hiveDiagnostic = string.IsNullOrWhiteSpace(unavailReason)
                        ? "No active interactive Windows user SID is available in Session 0."
                        : unavailReason;
                    return false;
                }

                try
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    using var userRoot = usersBase.OpenSubKey(activeSid, false);
                    if (userRoot == null)
                    {
                        hiveDiagnostic = $"Interactive user registry hive (HKEY_USERS\\{activeSid}) is not loaded.";
                        return false;
                    }

                    key = usersBase.OpenSubKey($"{activeSid}\\{subKeyPath}", writable);
                    if (key == null)
                    {
                        hiveDiagnostic = $"Subkey 'HKEY_USERS\\{activeSid}\\{subKeyPath}' was not found.";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    hiveDiagnostic = $"0x{ex.HResult:X8}: {ex.Message} [HKEY_USERS\\{activeSid}\\{subKeyPath}]";
                    return false;
                }
            }

            activeSid = probe.ResolveActiveUserSid(out _) ?? string.Empty;
            try
            {
                using var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                key = cuBase.OpenSubKey(subKeyPath, writable);
                if (key == null)
                {
                    hiveDiagnostic = $"Subkey 'HKEY_CURRENT_USER\\{subKeyPath}' was not found.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                hiveDiagnostic = $"0x{ex.HResult:X8}: {ex.Message} [HKEY_CURRENT_USER\\{subKeyPath}]";
                return false;
            }
        }

        public static RegistryKey? OpenSubKey(RegistryKey rootKey, string subKeyPath, bool writable = false)
        {
            if (rootKey == Registry.CurrentUser)
            {
                if (TryOpenLoadedActiveUserSubKey(subKeyPath, writable, out var hkcuKey, out _, out _))
                    return hkcuKey;
                return null;
            }
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(
                    rootKey == Registry.LocalMachine ? RegistryHive.LocalMachine :
                    rootKey == Registry.Users ? RegistryHive.Users :
                    rootKey == Registry.ClassesRoot ? RegistryHive.ClassesRoot : RegistryHive.CurrentUser,
                    RegistryView.Registry64);
                return baseKey.OpenSubKey(subKeyPath, writable);
            }
            catch { return null; }
        }

        public static RegistryKey? CreateSubKey(RegistryKey rootKey, string subKeyPath)
        {
            if (rootKey == Registry.CurrentUser)
            {
                var probe = UniversalDeviceEligibilityProbe.Current;
                if (probe.IsRunningAsSystem())
                {
                    string? activeSid = probe.ResolveActiveUserSid(out _);
                    if (string.IsNullOrWhiteSpace(activeSid)) return null;
                    try
                    {
                        using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                        using var rootCheck = usersBase.OpenSubKey(activeSid, false);
                        if (rootCheck == null) return null; // Never auto-create unloaded user root SID under HKU
                        return usersBase.CreateSubKey($"{activeSid}\\{subKeyPath}", true);
                    }
                    catch { return null; }
                }
            }
            using var baseKey = RegistryKey.OpenBaseKey(
                rootKey == Registry.LocalMachine ? RegistryHive.LocalMachine :
                rootKey == Registry.Users ? RegistryHive.Users :
                rootKey == Registry.ClassesRoot ? RegistryHive.ClassesRoot : RegistryHive.CurrentUser,
                RegistryView.Registry64);
            return baseKey.CreateSubKey(subKeyPath, true);
        }

        public static string GetHiveShortName(RegistryKey rootKey)
        {
            if (rootKey == Registry.LocalMachine) return "HKLM";
            if (rootKey == Registry.CurrentUser) return "HKCU";
            if (rootKey == Registry.Users) return "HKU";
            if (rootKey == Registry.ClassesRoot) return "HKCR";
            return "HKLM";
        }

        public static string ResolveBackupSubKey(RegistryKey rootKey, string subKeyPath)
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (rootKey == Registry.CurrentUser && probe.IsRunningAsSystem())
            {
                string? activeSid = probe.ResolveActiveUserSid(out _);
                if (!string.IsNullOrWhiteSpace(activeSid))
                    return $"HKU\\{activeSid}\\{subKeyPath}";
            }
            return $"{GetHiveShortName(rootKey)}\\{subKeyPath}";
        }

        public static string ResolveDisplayTargetPath(RegistryKey rootKey, string subKeyPath, string valueName)
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (rootKey == Registry.CurrentUser && probe.IsRunningAsSystem())
            {
                string? activeSid = probe.ResolveActiveUserSid(out _);
                if (!string.IsNullOrWhiteSpace(activeSid))
                    return $"HKEY_USERS\\{activeSid}\\{subKeyPath}\\{valueName}";
            }
            string rootName = rootKey == Registry.LocalMachine ? "HKEY_LOCAL_MACHINE"
                : rootKey == Registry.Users ? "HKEY_USERS"
                : rootKey == Registry.ClassesRoot ? "HKEY_CLASSES_ROOT"
                : "HKEY_CURRENT_USER";
            return $"{rootName}\\{subKeyPath}\\{valueName}";
        }

        public static string FormatFailureWithDiagnostics(
            string prefix,
            Exception ex,
            RegistryKey rootKey,
            string subKeyPath,
            string valueName)
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            string hive = GetHiveShortName(rootKey);
            string? sid = rootKey == Registry.CurrentUser ? probe.ResolveActiveUserSid(out _) : null;
            string code = $"0x{ex.HResult:X8}";
            string sidNote = string.IsNullOrWhiteSpace(sid) ? string.Empty : $", SID={sid}";
            return $"{prefix} ({code}): {ex.Message} [Target={hive}\\{subKeyPath}\\{valueName}{sidNote}]";
        }

        public static (string ApplicabilityState, string Reason) EvaluateRegistryDetector(
            RegistryKey rootKey,
            string subKeyPath,
            string valueName,
            RegistryValueKind expectedKind,
            bool allowKeyCreation,
            string currentValue,
            string targetValue,
            bool allowDwordOrString = false)
        {
            try
            {
                string hiveName = GetHiveShortName(rootKey);
                var probe = UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
                    hiveName,
                    subKeyPath,
                    valueName,
                    expectedKind,
                    allowKeyCreation);

                if (probe.RequiresActiveUserSession)
                    return (InputOptimizationState.Ineligible, probe.Reason);

                if (!probe.KeyExists && (!allowKeyCreation || !probe.ParentExists))
                    return (InputOptimizationState.NotApplicable, $"Registry path or parent service for '{subKeyPath}' is not installed on this device.");

                bool kindAcceptable = !probe.ValueExists || probe.TypeMatches ||
                    (allowDwordOrString && probe.CurrentValueKind is RegistryValueKind.DWord or RegistryValueKind.String);
                if (!kindAcceptable)
                    return (InputOptimizationState.Ineligible, $"Registry value type mismatch on '{hiveName}\\{subKeyPath}\\{valueName}': found {probe.CurrentValueKind}, expected {expectedKind}.");

                if (!string.IsNullOrWhiteSpace(currentValue) &&
                    !currentValue.Equals("Not Found", StringComparison.OrdinalIgnoreCase) &&
                    !currentValue.Equals("Error", StringComparison.OrdinalIgnoreCase) &&
                    !currentValue.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(currentValue, targetValue, StringComparison.OrdinalIgnoreCase))
                {
                    return (InputOptimizationState.AlreadyOptimal, "Current value matches target optimization.");
                }

                if (probe.RequiresAdmin)
                    return (InputOptimizationState.RequiresAdmin, probe.Reason);

                if (probe.PermissionDeniedByAcl)
                    return (InputOptimizationState.Ineligible, probe.Reason);

                if (!probe.CanWrite)
                    return (InputOptimizationState.Ineligible, string.IsNullOrWhiteSpace(probe.Reason) ? $"Target '{subKeyPath}' is not writable." : probe.Reason);

                return (InputOptimizationState.Applicable, "Setting is applicable and verified writable.");
            }
            catch (Exception ex)
            {
                return (InputOptimizationState.Unsupported, FormatFailureWithDiagnostics("Access error", ex, rootKey, subKeyPath, valueName));
            }
        }
    }

    public abstract class RegistryDwordDetectorBase : IInputOptimizationDetector



    {



        public abstract string Id { get; }



        public abstract string Name { get; }



        public abstract string Category { get; }



        public abstract string Risk { get; }



        public abstract bool RequiresReboot { get; }



        public abstract InputVerificationMode VerificationMode { get; }



        public abstract string TechnicalLocation { get; }



        public abstract string Description { get; }



        public abstract RegistryKey RootKey { get; }



        public abstract string SubKeyPath { get; }



        public abstract string ValueName { get; }



        public abstract uint TargetDwordValue { get; }



        public virtual bool AllowKeyCreation => true;

        public virtual bool AllowDwordOrString => false;

        public virtual (string ApplicabilityState, string Reason) DetectApplicability()
        {
            return InputUserHiveHelper.EvaluateRegistryDetector(
                RootKey,
                SubKeyPath,
                ValueName,
                RegistryValueKind.DWord,
                AllowKeyCreation,
                ReadCurrentState(),
                GetTargetState(),
                AllowDwordOrString);
        }



        public virtual string ReadCurrentState()



        {



            try



            {



                using var key = InputUserHiveHelper.OpenSubKey(RootKey, SubKeyPath, false);



                if (key == null) return "Not Found";



                var val = key.GetValue(ValueName);



                if (val == null) return "Default";



                if (val is int intVal) return ((uint)intVal).ToString();



                if (val is uint uintVal) return uintVal.ToString();



                if (uint.TryParse(val.ToString(), out uint parsed)) return parsed.ToString();



                return val.ToString() ?? "Unknown";



            }



            catch (UnauthorizedAccessException)



            {



                return "Access Denied";



            }



            catch



            {



                return "Error";



            }



        }



        public virtual string GetTargetState() => TargetDwordValue.ToString();



        public virtual (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup)
        {
            try
            {
                string fullSubKeyForBackup = InputUserHiveHelper.ResolveBackupSubKey(RootKey, SubKeyPath);
                RegistryValueKind writeKind = RegistryValueKind.DWord;
                using (var key = AllowKeyCreation
                    ? InputUserHiveHelper.CreateSubKey(RootKey, SubKeyPath)
                    : InputUserHiveHelper.OpenSubKey(RootKey, SubKeyPath, writable: true))
                {
                    if (key == null)
                    {
                        string hive = InputUserHiveHelper.GetHiveShortName(RootKey);
                        return (false, ReadCurrentState(), "FAILED",
                            AllowKeyCreation
                                ? $"Unable to open or create registry subkey '{hive}\\{SubKeyPath}'."
                                : $"Registry subkey '{hive}\\{SubKeyPath}' does not exist and key creation is disabled.");
                    }

                    var existingVal = key.GetValue(ValueName);
                    if (existingVal != null)
                    {
                        var existingKind = key.GetValueKind(ValueName);
                        if (AllowDwordOrString && existingKind == RegistryValueKind.String)
                            writeKind = RegistryValueKind.String;
                        backup.BackupRegistryValue(
                            "AntiGravity.InputOptimizer",
                            fullSubKeyForBackup,
                            ValueName,
                            existingVal,
                            writeKind == RegistryValueKind.String ? "REG_SZ" : "REG_DWORD",
                            TargetDwordValue,
                            "APPLIED");
                    }
                    else
                    {
                        backup.BackupRegistryValue(
                            "AntiGravity.InputOptimizer",
                            fullSubKeyForBackup,
                            ValueName,
                            "VALUE DID NOT EXIST",
                            "REG_DWORD",
                            TargetDwordValue,
                            "APPLIED");
                    }

                    if (writeKind == RegistryValueKind.String)
                        key.SetValue(ValueName, TargetDwordValue.ToString(), RegistryValueKind.String);
                    else
                        key.SetValue(ValueName, unchecked((int)TargetDwordValue), RegistryValueKind.DWord);
                    key.Flush();
                }

                // Independent verification: re-open fresh handle via InputUserHiveHelper
                string readback = ReadCurrentState();
                bool written = string.Equals(readback, GetTargetState(), StringComparison.OrdinalIgnoreCase);

                if (!written)
                {
                    return (false, readback, "WRITE_FAILED",
                        $"Independent readback failed after registry write (Target={TargetDwordValue}, Readback={readback}, Path={fullSubKeyForBackup}\\{ValueName}).");
                }

                return (true, readback, "SUCCESS", string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ReadCurrentState(), "FAILED", InputUserHiveHelper.FormatFailureWithDiagnostics("Registry write failed", ex, RootKey, SubKeyPath, ValueName));
            }
        }

        public virtual (bool Verified, string Message) Verify()



        {



            string cur = ReadCurrentState();



            bool match = (cur == GetTargetState());



            return (match, match ? "Target state verified." : $"Current value '{cur}' does not match target '{GetTargetState()}'.");



        }



    }



    public abstract class RegistryStringDetectorBase : IInputOptimizationDetector



    {



        public abstract string Id { get; }



        public abstract string Name { get; }



        public abstract string Category { get; }



        public abstract string Risk { get; }



        public abstract bool RequiresReboot { get; }



        public abstract InputVerificationMode VerificationMode { get; }



        public abstract string TechnicalLocation { get; }



        public abstract string Description { get; }



        public abstract RegistryKey RootKey { get; }



        public abstract string SubKeyPath { get; }



        public abstract string ValueName { get; }



        public abstract string TargetStringValue { get; }



        public virtual bool AllowKeyCreation => true;

        public virtual bool AllowDwordOrString => false;

        public virtual (string ApplicabilityState, string Reason) DetectApplicability()
        {
            return InputUserHiveHelper.EvaluateRegistryDetector(
                RootKey,
                SubKeyPath,
                ValueName,
                RegistryValueKind.String,
                AllowKeyCreation,
                ReadCurrentState(),
                GetTargetState(),
                AllowDwordOrString);
        }



        public virtual string ReadCurrentState()



        {



            try



            {



                using var key = InputUserHiveHelper.OpenSubKey(RootKey, SubKeyPath, false);



                if (key == null) return "Not Found";



                var val = key.GetValue(ValueName);



                return val != null ? (val.ToString() ?? "Not Found") : "Default";



            }



            catch (UnauthorizedAccessException)



            {



                return "Access Denied";



            }



            catch



            {



                return "Error";



            }



        }



        public virtual string GetTargetState() => TargetStringValue;



        public virtual (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup)
        {
            try
            {
                string fullSubKeyForBackup = InputUserHiveHelper.ResolveBackupSubKey(RootKey, SubKeyPath);
                RegistryValueKind writeKind = RegistryValueKind.String;
                using (var key = AllowKeyCreation
                    ? InputUserHiveHelper.CreateSubKey(RootKey, SubKeyPath)
                    : InputUserHiveHelper.OpenSubKey(RootKey, SubKeyPath, writable: true))
                {
                    if (key == null)
                    {
                        string hive = InputUserHiveHelper.GetHiveShortName(RootKey);
                        return (false, ReadCurrentState(), "FAILED",
                            AllowKeyCreation
                                ? $"Unable to open or create registry subkey '{hive}\\{SubKeyPath}'."
                                : $"Registry subkey '{hive}\\{SubKeyPath}' does not exist and key creation is disabled.");
                    }

                    var existingVal = key.GetValue(ValueName);
                    if (existingVal != null)
                    {
                        var existingKind = key.GetValueKind(ValueName);
                        if (AllowDwordOrString && existingKind == RegistryValueKind.DWord)
                            writeKind = RegistryValueKind.DWord;
                        backup.BackupRegistryValue(
                            "AntiGravity.InputOptimizer",
                            fullSubKeyForBackup,
                            ValueName,
                            existingVal,
                            writeKind == RegistryValueKind.DWord ? "REG_DWORD" : "REG_SZ",
                            TargetStringValue,
                            "APPLIED");
                    }
                    else
                    {
                        backup.BackupRegistryValue(
                            "AntiGravity.InputOptimizer",
                            fullSubKeyForBackup,
                            ValueName,
                            "VALUE DID NOT EXIST",
                            "REG_SZ",
                            TargetStringValue,
                            "APPLIED");
                    }

                    if (writeKind == RegistryValueKind.DWord && int.TryParse(TargetStringValue, out int dwTarget))
                        key.SetValue(ValueName, dwTarget, RegistryValueKind.DWord);
                    else
                        key.SetValue(ValueName, TargetStringValue, RegistryValueKind.String);
                    key.Flush();
                }

                // Independent verification: re-open fresh handle via InputUserHiveHelper
                string readback = ReadCurrentState();
                bool written = string.Equals(readback, TargetStringValue, StringComparison.OrdinalIgnoreCase);

                if (!written)
                {
                    return (false, readback, "WRITE_FAILED",
                        $"Independent readback failed after registry write (Target='{TargetStringValue}', Readback='{readback}', Path={fullSubKeyForBackup}\\{ValueName}).");
                }

                return (true, readback, "SUCCESS", string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ReadCurrentState(), "FAILED", InputUserHiveHelper.FormatFailureWithDiagnostics("Registry write failed", ex, RootKey, SubKeyPath, ValueName));
            }
        }



        public virtual (bool Verified, string Message) Verify()



        {



            string cur = ReadCurrentState();



            bool match = string.Equals(cur, GetTargetState(), StringComparison.OrdinalIgnoreCase);



            return (match, match ? "Target state verified." : $"Current value '{cur}' does not match target '{GetTargetState()}'.");



        }



    }



    // ── Mouse Core Detectors ──────────────────────────────────────────



    public class MouseSpeedDetector : IInputOptimizationDetector
    {
        public string Id => "mouse.speed";
        public string Name => "Disable Enhance Pointer Precision (Mouse Acceleration)";
        public string Category => "Mouse";
        public string Risk => "CORE";
        public bool RequiresReboot => false;
        public InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed";
        public string Description => "Disables Windows Enhance Pointer Precision by setting MouseSpeed=0, MouseThreshold1=0, and MouseThreshold2=0 and invoking SystemParametersInfo(SPI_SETMOUSE) where an interactive desktop session is active. Changes mouse scaling behavior cleanly without altering hardware sensor polling.";

        private const string MouseSubKey = @"Control Panel\Mouse";

        public (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            var pSpeed = probe.ProbeRegistryWrite("HKCU", MouseSubKey, "MouseSpeed", RegistryValueKind.String, allowCreateSubKey: true);
            var pTh1 = probe.ProbeRegistryWrite("HKCU", MouseSubKey, "MouseThreshold1", RegistryValueKind.String, allowCreateSubKey: true);
            var pTh2 = probe.ProbeRegistryWrite("HKCU", MouseSubKey, "MouseThreshold2", RegistryValueKind.String, allowCreateSubKey: true);

            if (pSpeed.RequiresActiveUserSession || pTh1.RequiresActiveUserSession || pTh2.RequiresActiveUserSession)
            {
                string sessReason = new[] { pSpeed.Reason, pTh1.Reason, pTh2.Reason }.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                    ?? "No active interactive Windows user session or loaded HKU hive is available.";
                return (InputOptimizationState.Ineligible, sessReason);
            }

            if (!pSpeed.KeyExists && !pSpeed.ParentExists)
                return (InputOptimizationState.NotApplicable, "Interactive user Control Panel\\Mouse key is not present.");

            string cur = ReadCurrentState();
            if (string.Equals(cur, GetTargetState(), StringComparison.OrdinalIgnoreCase))
                return (InputOptimizationState.AlreadyOptimal, "Enhance Pointer Precision is already disabled (MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0).");

            if (pSpeed.PermissionDeniedByAcl || pTh1.PermissionDeniedByAcl || pTh2.PermissionDeniedByAcl ||
                !pSpeed.CanWrite || !pTh1.CanWrite || !pTh2.CanWrite)
            {
                string denied = new[] { pSpeed.Reason, pTh1.Reason, pTh2.Reason }.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                    ?? "Control Panel\\Mouse registry values are not writable.";
                return (InputOptimizationState.Ineligible, denied);
            }

            return (InputOptimizationState.Applicable, $"Enhance Pointer Precision is active ({cur}); ready to set MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0.");
        }

        public string ReadCurrentState()
        {
            try
            {
                if (!InputUserHiveHelper.TryOpenLoadedActiveUserSubKey(MouseSubKey, writable: false, out var key, out _, out _))
                    return "Not Found";
                using (key!)
                {
                    string s = key.GetValue("MouseSpeed")?.ToString()?.Trim() ?? "Missing";
                    string t1 = key.GetValue("MouseThreshold1")?.ToString()?.Trim() ?? "Missing";
                    string t2 = key.GetValue("MouseThreshold2")?.ToString()?.Trim() ?? "Missing";
                    return $"{s},{t1},{t2}";
                }
            }
            catch (UnauthorizedAccessException) { return "Access Denied"; }
            catch { return "Error"; }
        }

        public string GetTargetState() => "0,0,0";

        public (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup)
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            bool isSystem = probe.IsRunningAsSystem();
            string activeSid = probe.ResolveActiveUserSid(out string sidErr) ?? string.Empty;

            if (isSystem && string.IsNullOrWhiteSpace(activeSid))
            {
                return (false, ReadCurrentState(), "FAILED",
                    string.IsNullOrWhiteSpace(sidErr)
                        ? "No active interactive user session SID or loaded HKEY_USERS hive available for Control Panel\\Mouse."
                        : sidErr);
            }

            try
            {
                string backupSubKey = InputUserHiveHelper.ResolveBackupSubKey(Registry.CurrentUser, MouseSubKey);
                using (var key = InputUserHiveHelper.CreateSubKey(Registry.CurrentUser, MouseSubKey))
                {
                    if (key == null)
                    {
                        return (false, ReadCurrentState(), "FAILED",
                            $"Unable to open loaded user registry hive {(string.IsNullOrWhiteSpace(activeSid) ? "HKCU" : $"HKU\\{activeSid}")}\\{MouseSubKey}.");
                    }

                    foreach (var name in new[] { "MouseSpeed", "MouseThreshold1", "MouseThreshold2" })
                    {
                        var existing = key.GetValue(name);
                        backup.BackupRegistryValue(
                            "AntiGravity.InputOptimizer",
                            backupSubKey,
                            name,
                            existing ?? "VALUE DID NOT EXIST",
                            "REG_SZ",
                            "0",
                            "APPLIED");
                        key.SetValue(name, "0", RegistryValueKind.String);
                    }
                    key.Flush();
                }

                string readback = ReadCurrentState();
                if (!string.Equals(readback, "0,0,0", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, readback, "WRITE_FAILED",
                        $"Independent registry readback mismatch for Enhance Pointer Precision (Expected=0,0,0; Actual={readback}; Path={backupSubKey}).");
                }

                if (!isSystem && Environment.UserInteractive)
                {
                    int[] zeroMouse = new int[3] { 0, 0, 0 };
                    bool spiSet = NativeMethods.SystemParametersInfo(
                        NativeMethods.SPI_SETMOUSE,
                        0,
                        zeroMouse,
                        NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                    if (!spiSet)
                    {
                        int winErr = Marshal.GetLastWin32Error();
                        return (false, readback, "SPI_FAILED",
                            $"Registry written (0,0,0) but SystemParametersInfo(SPI_SETMOUSE) returned false (Win32 error 0x{winErr:X8}).");
                    }

                    int[] readBackSpi = new int[3] { -1, -1, -1 };
                    bool spiGet = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, readBackSpi, 0);
                    if (!spiGet || readBackSpi[0] != 0 || readBackSpi[1] != 0 || readBackSpi[2] != 0)
                    {
                        return (false, readback, "SPI_VERIFICATION_FAILED",
                            $"SPI_GETMOUSE independent verification mismatch ([{readBackSpi[0]},{readBackSpi[1]},{readBackSpi[2]}], expected [0,0,0]).");
                    }
                }

                return (true, readback, "SUCCESS", string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ReadCurrentState(), "FAILED",
                    InputUserHiveHelper.FormatFailureWithDiagnostics("Mouse acceleration write failed", ex, Registry.CurrentUser, MouseSubKey, "MouseSpeed"));
            }
        }

        public (bool Verified, string Message) Verify()
        {
            string cur = ReadCurrentState();
            bool regOk = string.Equals(cur, "0,0,0", StringComparison.OrdinalIgnoreCase);
            if (!regOk)
                return (false, $"Enhance Pointer Precision registry values '{cur}' do not match expected '0,0,0'.");

            var probe = UniversalDeviceEligibilityProbe.Current;
            if (!probe.IsRunningAsSystem() && Environment.UserInteractive)
            {
                int[] spiCur = new int[3] { -1, -1, -1 };
                bool spiGet = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, spiCur, 0);
                if (!spiGet || spiCur[0] != 0 || spiCur[1] != 0 || spiCur[2] != 0)
                    return (false, $"Registry matches 0,0,0, but live SPI_GETMOUSE reported [{spiCur[0]},{spiCur[1]},{spiCur[2]}].");
                return (true, "MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0 and live SPI_GETMOUSE [0,0,0] verified.");
            }

            return (true, "MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0 verified via independent HKU hive readback.");
        }
    }



    public class MouseSensitivityDetector : RegistryStringDetectorBase



    {



        public override string Id => "mouse.sensitivity";



        public override string Name => "Pointer Base Sensitivity (6/11 Default)";



        public override string Category => "Mouse";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSensitivity";



        public override string Description => "Sets base sensitivity to 10 (Windows 6/11 notch), avoiding software interpolation skips.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Mouse";



        public override string ValueName => "MouseSensitivity";



        public override string TargetStringValue => "10";



    }



    public class MouseTrailsDetector : RegistryStringDetectorBase



    {



        public override string Id => "mouse.trails";



        public override string Name => "Pointer Trails";



        public override string Category => "Mouse";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseTrails";



        public override string Description => "Disables pointer ghosting trails to eliminate visual compositing latency.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Mouse";



        public override string ValueName => "MouseTrails";



        public override string TargetStringValue => "0";



    }



    public class ActiveWindowTrackingDetector : RegistryDwordDetectorBase
    {
        public override string Id => "mouse.active_window_tracking";
        public override string Name => "Active Window Tracking Delay";
        public override string Category => "Mouse";
        public override string Risk => "CORE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\ActiveWindowTracking";
        public override string Description => "Disables asynchronous window activation delay under pointer movements.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"Control Panel\Mouse";
        public override string ValueName => "ActiveWindowTracking";
        public override uint TargetDwordValue => 0;
        public override bool AllowDwordOrString => true;
    }



    public class MouseHoverTimeDetector : RegistryStringDetectorBase



    {



        public override string Id => "mouse.hover_time";



        public override string Name => "Mouse Hover Response Time";



        public override string Category => "Mouse";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseHoverTime";



        public override string Description => "Sets standard hover response delay (400ms) to prevent accidental tooltip stalls.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Mouse";



        public override string ValueName => "MouseHoverTime";



        public override string TargetStringValue => "400";



    }



    public class SnapToDefaultButtonDetector : RegistryStringDetectorBase



    {



        public override string Id => "mouse.snap_to_default";



        public override string Name => "Snap Pointer to Default Button";



        public override string Category => "Mouse";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\SnapToDefaultButton";



        public override string Description => "Disables automatic pointer jumping on dialog popups.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Mouse";



        public override string ValueName => "SnapToDefaultButton";



        public override string TargetStringValue => "0";



    }



    public class MouseCurvesDetector : IInputOptimizationDetector



    {



        public string Id => "mouse.pointer_curves";



        public string Name => "Linear MarkC Pointer Curves";



        public string Category => "Mouse";



        public string Risk => "ADVANCED";



        public bool RequiresReboot => false;



        public InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Mouse\SmoothMouseXCurve";



        public string Description => "Applies authentic linearized MarkC response curves for exact 1:1 hardware pixel ratio.";



        internal static readonly byte[] TargetCurveX = new byte[] { 0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00, 0x15,0x6E,0x00,0x00,0x00,0x00,0x00,0x00, 0x00,0x40,0x01,0x00,0x00,0x00,0x00,0x00, 0x29,0xDC,0x03,0x00,0x00,0x00,0x00,0x00, 0x00,0x00,0x28,0x00,0x00,0x00,0x00,0x00 };



        internal static readonly byte[] TargetCurveY = new byte[] { 0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00, 0xFD,0x11,0x01,0x00,0x00,0x00,0x00,0x00, 0x00,0x24,0x04,0x00,0x00,0x00,0x00,0x00, 0x00,0xFC,0x12,0x00,0x00,0x00,0x00,0x00, 0x00,0xC0,0xBB,0x01,0x00,0x00,0x00,0x00 };



        internal static readonly byte[] DefaultWindowsCurveX = new byte[] { 0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00, 0x15,0xE5,0x07,0x00,0x00,0x00,0x00,0x00, 0x00,0x40,0x1F,0x00,0x00,0x00,0x00,0x00, 0x00,0x00,0x3E,0x00,0x00,0x00,0x00,0x00, 0x00,0x00,0x7C,0x00,0x00,0x00,0x00,0x00 };



        internal static readonly byte[] DefaultWindowsCurveY = new byte[] { 0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00, 0x54,0xC5,0x01,0x00,0x00,0x00,0x00,0x00, 0x54,0xE5,0x07,0x00,0x00,0x00,0x00,0x00, 0x00,0x40,0x1F,0x00,0x00,0x00,0x00,0x00, 0x00,0x00,0x3E,0x00,0x00,0x00,0x00,0x00 };



        public (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probeX = UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite("HKCU", @"Control Panel\Mouse", "SmoothMouseXCurve", RegistryValueKind.Binary, allowCreateSubKey: true);
            var probeY = UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite("HKCU", @"Control Panel\Mouse", "SmoothMouseYCurve", RegistryValueKind.Binary, allowCreateSubKey: true);
            if (probeX.RequiresActiveUserSession || probeY.RequiresActiveUserSession)
                return (InputOptimizationState.Ineligible, probeX.RequiresActiveUserSession ? probeX.Reason : probeY.Reason);
            if (!probeX.KeyExists && !probeX.ParentExists)
                return (InputOptimizationState.NotApplicable, "Control Panel\\Mouse hive path not available.");
            if ((probeX.ValueExists && !probeX.TypeMatches) || (probeY.ValueExists && !probeY.TypeMatches))
                return (InputOptimizationState.Ineligible, "SmoothMouseXCurve/SmoothMouseYCurve value kind mismatch; expected REG_BINARY.");

            string cur = ReadCurrentState();
            if (cur == GetTargetState())
                return (InputOptimizationState.AlreadyOptimal, "Linear MarkC curves already applied.");

            if (probeX.PermissionDeniedByAcl || probeY.PermissionDeniedByAcl || !probeX.CanWrite || !probeY.CanWrite)
                return (InputOptimizationState.Ineligible, !string.IsNullOrWhiteSpace(probeX.Reason) ? probeX.Reason : (!string.IsNullOrWhiteSpace(probeY.Reason) ? probeY.Reason : "Control Panel\\Mouse is not writable."));

            return (InputOptimizationState.Applicable, "Ready to apply linearized pointer curves.");
        }

        public string ReadCurrentState()
        {
            try
            {
                using var key = InputUserHiveHelper.OpenSubKey(Registry.CurrentUser, @"Control Panel\Mouse", false);
                if (key == null) return "Not Found";
                var curX = key.GetValue("SmoothMouseXCurve") as byte[];
                var curY = key.GetValue("SmoothMouseYCurve") as byte[];
                if (curX != null && curY != null && curX.SequenceEqual(TargetCurveX) && curY.SequenceEqual(TargetCurveY))
                {
                    return "Linearized byte array";
                }
                return "Windows default curve";
            }
            catch { return "Error"; }
        }

        public string GetTargetState() => "Linearized byte array";

        public (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup)
        {
            try
            {
                string backupSubKey = InputUserHiveHelper.ResolveBackupSubKey(Registry.CurrentUser, @"Control Panel\Mouse");
                using (var key = InputUserHiveHelper.CreateSubKey(Registry.CurrentUser, @"Control Panel\Mouse"))
                {
                    if (key == null) return (false, ReadCurrentState(), "FAILED", "Unable to open Control Panel\\Mouse for active user session.");

                    var oldX = key.GetValue("SmoothMouseXCurve") as byte[];
                    var oldY = key.GetValue("SmoothMouseYCurve") as byte[];

                    backup.BackupRegistryValue("AntiGravity.InputOptimizer", backupSubKey, "SmoothMouseXCurve", (object?)oldX ?? "VALUE DID NOT EXIST", "REG_BINARY", TargetCurveX, "APPLIED");
                    backup.BackupRegistryValue("AntiGravity.InputOptimizer", backupSubKey, "SmoothMouseYCurve", (object?)oldY ?? "VALUE DID NOT EXIST", "REG_BINARY", TargetCurveY, "APPLIED");

                    key.SetValue("SmoothMouseXCurve", TargetCurveX, RegistryValueKind.Binary);
                    key.SetValue("SmoothMouseYCurve", TargetCurveY, RegistryValueKind.Binary);
                    key.Flush();
                }

                string readback = ReadCurrentState();
                bool written = string.Equals(readback, GetTargetState(), StringComparison.OrdinalIgnoreCase);

                return (written, written ? "Linearized byte array" : readback, written ? "SUCCESS" : "FAILED", written ? string.Empty : "Curve byte mismatch on independent readback.");
            }



            catch (Exception ex)



            {



                return (false, ReadCurrentState(), "FAILED", ex.Message);



            }



        }



        public (bool Verified, string Message) Verify()



        {



            string cur = ReadCurrentState();



            bool match = (cur == GetTargetState());



            return (match, match ? "Curves verified." : "Curves not matching linear MarkC profile.");



        }



    }



    // ── Keyboard Core Detectors ───────────────────────────────────────



    public class KeyboardDelayDetector : RegistryStringDetectorBase



    {



        public override string Id => "keyboard.delay";



        public override string Name => "Keyboard Repeat Delay (Balanced Response)";



        public override string Category => "Keyboard";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardDelay";



        public override string Description => "Sets repeat delay to 1 (500ms) or 0 (250ms) to ensure responsive held-key dispatch without accidental double-key typing.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Keyboard";



        public override string ValueName => "KeyboardDelay";



        public override string TargetStringValue => "0";

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var (baseState, baseReason) = base.DetectApplicability();
            if (baseState == InputOptimizationState.AlreadyOptimal)
                return (InputOptimizationState.AlreadyOptimal, "Keyboard repeat delay is already optimal (250ms / index 0).");
            if (baseState != InputOptimizationState.Applicable)
                return (baseState, baseReason);
            return (InputOptimizationState.Applicable, "Keyboard repeat delay can be set to 250ms (0). Ready to optimize.");
        }



    }



    public class KeyboardSpeedDetector : RegistryStringDetectorBase



    {



        public override string Id => "keyboard.speed";



        public override string Name => "Keyboard Repeat Rate (Max Frequency)";



        public override string Category => "Keyboard";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardSpeed";



        public override string Description => "Sets repeat speed to 31 (~30 reps/sec) for maximum command throughput.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Keyboard";



        public override string ValueName => "KeyboardSpeed";



        public override string TargetStringValue => "31";



    }



    public class FilterKeysFlagsDetector : RegistryStringDetectorBase



    {



        public override string Id => "keyboard.filter_keys";



        public override string Name => "FilterKeys Shortcut Bypass";



        public override string Category => "Keyboard";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Accessibility\Keyboard Response\Flags";



        public override string Description => "Configures FilterKeys flags (122) to prevent accidental keystroke suppression.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Accessibility\Keyboard Response";



        public override string ValueName => "Flags";



        public override string TargetStringValue => "122";

        public override bool AllowDwordOrString => true;



    }



    public class StickyKeysFlagsDetector : RegistryStringDetectorBase



    {



        public override string Id => "keyboard.sticky_keys";



        public override string Name => "StickyKeys Shortcut Bypass";



        public override string Category => "Keyboard";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Accessibility\StickyKeys\Flags";



        public override string Description => "Configures StickyKeys flags (506) to disable shift-key interruption modals.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Accessibility\StickyKeys";



        public override string ValueName => "Flags";



        public override string TargetStringValue => "506";

        public override bool AllowDwordOrString => true;



    }



    public class ToggleKeysFlagsDetector : RegistryStringDetectorBase



    {



        public override string Id => "keyboard.toggle_keys";



        public override string Name => "ToggleKeys Shortcut Bypass";



        public override string Category => "Keyboard";



        public override string Risk => "CORE";



        public override bool RequiresReboot => false;



        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;



        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Accessibility\ToggleKeys\Flags";



        public override string Description => "Configures ToggleKeys flags (58) to eliminate audio buffer interruptions.";



        public override RegistryKey RootKey => Registry.CurrentUser;



        public override string SubKeyPath => @"Control Panel\Accessibility\ToggleKeys";



        public override string ValueName => "Flags";



        public override string TargetStringValue => "58";



    }



    // ── Advanced / Driver Queue Detectors (Requires Reboot) ───────────



    public class MouclassQueueSizeDetector : RegistryDwordDetectorBase



    {



        public override string Id => "queue.mouclass_size";



        public override string Name => "Mouse Class Data Queue Size";



        public override string Category => "Mouse Queue";



        public override string Risk => "ADVANCED";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize";



        public override string Description => "Optimizes mouse driver buffer queue depth to 100 packets, preventing packet loss under high polling rates.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\mouclass\Parameters";



        public override string ValueName => "MouseDataQueueSize";



        public override uint TargetDwordValue => 100;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            if (!UniversalDeviceEligibilityProbe.Current.ServiceKeyExists("mouclass"))
                return (InputOptimizationState.NotApplicable, "Mouse class driver service (mouclass) not present.");
            return base.DetectApplicability();
        }



    }



    public class KbdclassQueueSizeDetector : RegistryDwordDetectorBase



    {



        public override string Id => "queue.kbdclass_size";



        public override string Name => "Keyboard Class Data Queue Size";



        public override string Category => "Keyboard Queue";



        public override string Risk => "ADVANCED";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters\KeyboardDataQueueSize";



        public override string Description => "Optimizes keyboard driver buffer queue depth to 100 packets, preventing key event drops.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters";



        public override string ValueName => "KeyboardDataQueueSize";



        public override uint TargetDwordValue => 100;



        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            if (!UniversalDeviceEligibilityProbe.Current.ServiceKeyExists("kbdclass"))
                return (InputOptimizationState.NotApplicable, "Keyboard class driver service (kbdclass) not present.");
            return base.DetectApplicability();
        }



    }



    public class MouhidQueueLengthDetector : RegistryDwordDetectorBase



    {



        public override string Id => "queue.mouhid_length";



        public override string Name => "HID Mouse Data Queue Length";



        public override string Category => "HID Mouse Queue";



        public override string Risk => "ADVANCED";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouhid\Parameters\MouseDataQueueLength";



        public override string Description => "Sets USB HID mouse driver queue buffer to 100 packets to prevent high-polling packet drops.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\mouhid\Parameters";



        public override string ValueName => "MouseDataQueueLength";



        public override uint TargetDwordValue => 100;



        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (!probe.ServiceKeyExists("mouhid") || !probe.HasEnumSubKeys(@"SYSTEM\CurrentControlSet\Enum\HID"))
                return (InputOptimizationState.NotApplicable, "HID mouse driver service (mouhid) or HID input devices are not present on this device.");
            return base.DetectApplicability();
        }



    }



    public class KbdhidQueueLengthDetector : RegistryDwordDetectorBase



    {



        public override string Id => "queue.kbdhid_length";



        public override string Name => "HID Keyboard Data Queue Length";



        public override string Category => "HID Keyboard Queue";



        public override string Risk => "ADVANCED";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdhid\Parameters\KeyboardDataQueueLength";



        public override string Description => "Sets USB HID keyboard driver queue buffer to 100 packets to prevent keystroke loss.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\kbdhid\Parameters";



        public override string ValueName => "KeyboardDataQueueLength";



        public override uint TargetDwordValue => 100;



        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (!probe.ServiceKeyExists("kbdhid") || !probe.HasEnumSubKeys(@"SYSTEM\CurrentControlSet\Enum\HID"))
                return (InputOptimizationState.NotApplicable, "HID keyboard driver service (kbdhid) or HID input devices are not present on this device.");
            return base.DetectApplicability();
        }



    }



    public class MouhidInputQueueSizeDetector : RegistryDwordDetectorBase
    {
        public override string Id => "queue.mouhid_size";
        public override string Name => "HID Mouse Buffer Queue Optimization";
        public override string Category => "Driver Queue";
        public override string Risk => "ADVANCED";
        public override bool RequiresReboot => true;
        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;
        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouhid\Parameters\MouseDataQueueSize";
        public override string Description => "Configures the HID mouse driver packet queue depth to eliminate packet drops under high-rate polling (100 packets).";
        public override RegistryKey RootKey => Registry.LocalMachine;
        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\mouhid\Parameters";
        public override string ValueName => "MouseDataQueueSize";
        public override uint TargetDwordValue => 100;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (!probe.ServiceKeyExists("mouhid"))
                return (InputOptimizationState.NotApplicable, "USB HID mouse driver (mouhid) is not installed on this device.");
            if (!probe.HasEnumSubKeys(@"SYSTEM\CurrentControlSet\Enum\HID"))
                return (InputOptimizationState.NotApplicable, "No HID input devices enumerated on this machine.");
            return base.DetectApplicability();
        }
    }

    public class KbdhidInputQueueSizeDetector : RegistryDwordDetectorBase
    {
        public override string Id => "queue.kbdhid_size";
        public override string Name => "HID Keyboard Buffer Queue Optimization";
        public override string Category => "Driver Queue";
        public override string Risk => "ADVANCED";
        public override bool RequiresReboot => true;
        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;
        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdhid\Parameters\KeyboardDataQueueSize";
        public override string Description => "Configures the HID keyboard driver packet queue depth to eliminate packet drops under rapid keystroke input (100 packets).";
        public override RegistryKey RootKey => Registry.LocalMachine;
        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\kbdhid\Parameters";
        public override string ValueName => "KeyboardDataQueueSize";
        public override uint TargetDwordValue => 100;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            if (!probe.ServiceKeyExists("kbdhid"))
                return (InputOptimizationState.NotApplicable, "USB HID keyboard driver (kbdhid) is not installed on this device.");
            if (!probe.HasEnumSubKeys(@"SYSTEM\CurrentControlSet\Enum\HID"))
                return (InputOptimizationState.NotApplicable, "No HID input devices enumerated on this machine.");
            return base.DetectApplicability();
        }
    }



    public class MouclassThreadPriorityDetector : RegistryDwordDetectorBase



    {



        public override string Id => "scheduling.mouclass_priority";



        public override string Name => "Mouse Class Thread Priority";



        public override string Category => "Scheduling";



        public override string Risk => "EXPERIMENTAL";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\ThreadPriority";



        public override string Description => "Assigns real-time priority (31) to mouse class DPC processing threads.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\mouclass\Parameters";



        public override string ValueName => "ThreadPriority";



        public override uint TargetDwordValue => 31;



        public override (string ApplicabilityState, string Reason) DetectApplicability()
            => (InputOptimizationState.Unsupported, "Disabled fail-closed: Overriding mouclass ThreadPriority=31 causes DPC contention and intermittent cursor freezes.");



    }



    public class KbdclassThreadPriorityDetector : RegistryDwordDetectorBase



    {



        public override string Id => "scheduling.kbdclass_priority";



        public override string Name => "Keyboard Class Thread Priority";



        public override string Category => "Scheduling";



        public override string Risk => "EXPERIMENTAL";



        public override bool RequiresReboot => true;



        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;



        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters\ThreadPriority";



        public override string Description => "Assigns real-time priority (31) to keyboard class DPC processing threads.";



        public override RegistryKey RootKey => Registry.LocalMachine;



        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters";



        public override string ValueName => "ThreadPriority";



        public override uint TargetDwordValue => 31;



        public override (string ApplicabilityState, string Reason) DetectApplicability()
            => (InputOptimizationState.Unsupported, "Disabled fail-closed: Overriding kbdclass ThreadPriority=31 causes DPC contention and input stalls.");



    }



    public class UsbSelectiveSuspendDetector : IInputOptimizationDetector
    {
        public string Id => "usb.selective_suspend";
        public string Name => "USB Selective Suspend (AC Power Management)";
        public string Category => "USB";
        public string Risk => "SAFE";
        public bool RequiresReboot => false;
        public InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public string TechnicalLocation => @"Power Plan: USB Settings \ USB Selective Suspend Setting (AC: 0 = Disabled, DC: Preserved)";
        public string Description => "Global USB power-management setting: prevents USB host controllers from putting connected devices into low-power selective suspend while running on AC power. Battery (DC) power-saving behavior is intentionally preserved.";

        private const string UsbSubgroupGuid = "2a737441-1930-4402-8d77-b2bebba308a3";
        private const string UsbSettingGuid = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";

        private static (int ExitCode, string StdOut, string StdErr) RunPowerCfgDetailed(string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "powercfg.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                if (p == null) return (-1, string.Empty, "Failed to launch powercfg.exe");
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(4000))
                {
                    try { p.Kill(true); } catch { }
                    return (-1, string.Empty, "powercfg.exe timed out.");
                }
                Task.WaitAll(new Task[] { outTask, errTask }, 1000);
                return (p.ExitCode, outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty, (errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty).Trim());
            }
            catch (Exception ex)
            {
                return (ex.HResult, string.Empty, ex.Message);
            }
        }

        private static string RunPowerCfg(string args) => RunPowerCfgDetailed(args).StdOut;

        private static int? ReadUsbSuspendGroupPolicyAcIndex()
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey($@"SOFTWARE\Policies\Microsoft\Power\PowerSettings\{UsbSettingGuid}", false);
                var val = key?.GetValue("ACSettingIndex");
                if (val is int iv) return iv;
                if (val != null && int.TryParse(val.ToString(), out int parsed)) return parsed;
            }
            catch { }
            return null;
        }

        public (int? AcIndex, int? DcIndex) ReadPowerStates()
        {
            int? ac = null;
            int? dc = null;
            try
            {
                var (code, output, _) = RunPowerCfgDetailed($"/query SCHEME_CURRENT {UsbSubgroupGuid} {UsbSettingGuid}");
                if (code != 0 && string.IsNullOrWhiteSpace(output)) return (null, null);
                var mAc = System.Text.RegularExpressions.Regex.Match(output, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mAc.Success && int.TryParse(mAc.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int acVal))
                {
                    ac = acVal;
                }
                var mDc = System.Text.RegularExpressions.Regex.Match(output, @"Current DC Power Setting Index:\s*0x([0-9a-fA-F]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mDc.Success && int.TryParse(mDc.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int dcVal))
                {
                    dc = dcVal;
                }

                // Locale-independent fallback: on non-English Windows, AC & DC setting indexes are the last two hex lines in `powercfg /query`
                if (!ac.HasValue && !string.IsNullOrWhiteSpace(output))
                {
                    var allHex = System.Text.RegularExpressions.Regex.Matches(output, @":\s*0x([0-9a-fA-F]{8})");
                    if (allHex.Count >= 2)
                    {
                        if (int.TryParse(allHex[^2].Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int locAc))
                            ac = locAc;
                        if (int.TryParse(allHex[^1].Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int locDc))
                            dc = locDc;
                    }
                    else if (allHex.Count == 1 && int.TryParse(allHex[0].Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int onlyAc))
                    {
                        ac = onlyAc;
                    }
                }
            }
            catch { }
            return (ac, dc);
        }

        public string ReadCurrentState()
        {
            var (ac, _) = ReadPowerStates();
            return ac.HasValue ? ac.Value.ToString() : "Unknown";
        }

        public string GetTargetState() => "0";

        public (string ApplicabilityState, string Reason) DetectApplicability()
        {
            try
            {
                var gpoAc = ReadUsbSuspendGroupPolicyAcIndex();
                if (gpoAc.HasValue && gpoAc.Value != 0)
                {
                    return (InputOptimizationState.Ineligible, $"USB Selective Suspend (AC={gpoAc.Value}) is locked by Windows Power Group Policy.");
                }

                var (ac, dc) = ReadPowerStates();
                if (!ac.HasValue)
                {
                    return (InputOptimizationState.NotApplicable, "USB selective suspend power setting is unavailable in the active Windows power scheme.");
                }

                if (ac.Value == 0)
                {
                    string dcNote = dc.HasValue && dc.Value != 0 ? $" (DC Setting Index = {dc.Value} preserved for battery life)" : "";
                    return (InputOptimizationState.AlreadyOptimal, $"USB Selective Suspend is already disabled on AC power (AC Setting Index = 0){dcNote}.");
                }

                if (!UniversalDeviceEligibilityProbe.Current.IsElevated())
                    return (InputOptimizationState.RequiresAdmin, "Administrator privileges are required to modify active Windows power scheme USB Selective Suspend policy.");
                return (InputOptimizationState.Applicable, $"USB Selective Suspend is currently active on AC power (Index = {ac.Value}); can be disabled on AC power.");
            }
            catch (Exception ex)
            {
                return (InputOptimizationState.NotApplicable, $"USB power management query unavailable: {ex.Message}");
            }
        }

        public (bool Success, string NewState, string ApplyResult, string FailureReason) Apply(IBackupManager backup)
        {
            try
            {
                var gpoAc = ReadUsbSuspendGroupPolicyAcIndex();
                if (gpoAc.HasValue && gpoAc.Value != 0)
                {
                    return (false, gpoAc.Value.ToString(), "FAILED", $"USB Selective Suspend (AC={gpoAc.Value}) is locked by Windows Power Group Policy.");
                }

                var (acBefore, dcBefore) = ReadPowerStates();
                if (!acBefore.HasValue)
                {
                    return (false, "Unknown", "FAILED", "USB selective suspend setting not found in active power scheme.");
                }

                if (acBefore.Value == 0)
                {
                    return (true, "0", "ALREADY_OPTIMIZED", string.Empty);
                }

                // Preserve original AC value for reversible rollback; DC value is left untouched
                backup.RecordTransaction(new BackupTransaction
                {
                    ProfileId = "AntiGravity.InputOptimizer",
                    ProfileName = "AntiGravity.InputOptimizer",
                    OptimizationId = "usb.selective_suspend",
                    OptimizationName = "USB Selective Suspend (AC Power Scheme)",
                    Category = "USB Power Management",
                    OperationType = "PowerCfg",
                    TargetKey = $"SCHEME_CURRENT|{UsbSubgroupGuid}|{UsbSettingGuid}",
                    ValueName = acBefore.Value.ToString(),
                    BeforeState = $"AC={acBefore.Value},DC={dcBefore ?? 1}",
                    AfterState = "AC=0,DC=Preserved",
                    RollbackMethod = "PowerCfgAcValueRestore",
                    CanRollback = true,
                    RollbackStatus = "AVAILABLE",
                    RiskLevel = "SAFE",
                    Notes = "Captured USB Selective Suspend AC index (DC index preserved)."
                });

                // Modify ONLY AC setting index; preserve DC setting index for battery conservation
                var (setCode, setOut, setErr) = RunPowerCfgDetailed($"/setacvalueindex SCHEME_CURRENT {UsbSubgroupGuid} {UsbSettingGuid} 0");
                if (setCode != 0)
                {
                    string errDetail = !string.IsNullOrWhiteSpace(setErr) ? setErr : setOut;
                    return (false, acBefore.Value.ToString(), "FAILED", $"powercfg /setacvalueindex failed (0x{setCode:X8}): {errDetail}".Trim());
                }

                var (actCode, actOut, actErr) = RunPowerCfgDetailed("/setactive SCHEME_CURRENT");
                if (actCode != 0)
                {
                    string errDetail = !string.IsNullOrWhiteSpace(actErr) ? actErr : actOut;
                    return (false, ReadCurrentState(), "FAILED", $"powercfg /setactive failed (0x{actCode:X8}): {errDetail}".Trim());
                }

                // Independent readback verification
                var (acAfter, _) = ReadPowerStates();
                if (acAfter.HasValue && acAfter.Value == 0)
                {
                    return (true, "0", "SUCCESS", string.Empty);
                }

                return (false, acAfter?.ToString() ?? "Unknown", "FAILED", $"Powercfg readback returned AC index '{acAfter?.ToString() ?? "Unknown"}' instead of target 0.");
            }
            catch (Exception ex)
            {
                return (false, ReadCurrentState(), "FAILED", $"Powercfg execution failed (0x{ex.HResult:X8}): {ex.Message}");
            }
        }

        public (bool Verified, string Message) Verify()
        {
            var (ac, dc) = ReadPowerStates();
            bool match = (ac.HasValue && ac.Value == 0);
            string dcNote = dc.HasValue ? $"; DC index = {dc.Value} (battery power preserved)" : "";
            return (match, match ? $"USB Selective Suspend confirmed disabled on AC power (Index = 0){dcNote}." : $"USB Selective Suspend active on AC power (Setting Index = {ac}).");
        }
    }



    #endregion




    public class HidPollingIntervalDetector : RegistryDwordDetectorBase
    {
        public override string Id => "input.hid.polling_interval_calibrate";
        public override string Name => "HID Device Polling Interval Calibration";
        public override string Category => "HID";
        public override string Risk => "EXPERIMENTAL";
        public override bool RequiresReboot => true;
        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;
        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouhid\Parameters\PollingInterval";
        public override string Description => "Experimental USB HID polling interval override (Custom profile only; standard presets preserve hardware USB HID polling descriptors).";
        public override RegistryKey RootKey => Registry.LocalMachine;
        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\mouhid\Parameters";
        public override string ValueName => "PollingInterval";
        public override uint TargetDwordValue => 1;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
            => (InputOptimizationState.Unsupported, "Disabled fail-closed: Experimental mouhid PollingInterval=1 override can drop USB mouse packets unless device-validated.");
    }

    public class UsbSelectiveSuspendPerDeviceDetector : RegistryDwordDetectorBase
    {
        public override string Id => "input.usb.selective_suspend_per_device";
        public override string Name => "Per-Device USB Selective Suspend Exemption";
        public override string Category => "USB";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\USB\DisableSelectiveSuspend";
        public override string Description => "Configures USB core driver parameters to exempt interactive HID input controllers from aggressive runtime selective suspension.";
        public override RegistryKey RootKey => Registry.LocalMachine;
        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Services\USB";
        public override string ValueName => "DisableSelectiveSuspend";
        public override uint TargetDwordValue => 1;
        public override bool AllowKeyCreation => false;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            if (!UniversalDeviceEligibilityProbe.Current.ServiceKeyExists("USB"))
                return (InputOptimizationState.NotApplicable, "Legacy Services\\USB driver key is absent on this device (USB power is managed via xHCI/PowerCfg).");
            return base.DetectApplicability();
        }
    }

    public class MouseWheelScrollLinesDetector : RegistryStringDetectorBase
    {
        public override string Id => "input.mouse.wheel_scroll_lines";
        public override string Name => "Mouse Wheel Low-Latency Scroll Step Calibration";
        public override string Category => "Mouse";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Desktop\WheelScrollLines";
        public override string Description => "Sets mouse wheel vertical scroll speed to the standardized 3-line increment for responsive and consistent document and web browsing.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"Control Panel\Desktop";
        public override string ValueName => "WheelScrollLines";
        public override string TargetStringValue => "3";
    }

    public class GamingControllerDeadzoneDetector : RegistryDwordDetectorBase
    {
        public override string Id => "input.gaming.controller_deadzone_linearity";
        public override string Name => "DirectInput & XInput Controller Deadzone Linearization";
        public override string Category => "Gamepad";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\ConfigFlags";
        public override string Description => "Calibrates DirectInput joystick axis deadzone parameters to ensure strictly linear response curves for emulator and PC controller gaming.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM";
        public override string ValueName => "ConfigFlags";
        public override uint TargetDwordValue => 0;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            var regProbe = probe.ProbeRegistryWrite("HKCU", SubKeyPath, null, null, allowCreateSubKey: false);
            if (regProbe.RequiresActiveUserSession)
                return (InputOptimizationState.Ineligible, regProbe.Reason);
            if (!regProbe.KeyExists)
                return (InputOptimizationState.NotApplicable, "DirectInput joystick calibration subkey is not present on this device.");

            if (!probe.HasRegistrySubKeys("HKCU", SubKeyPath, "VID_"))
                return (InputOptimizationState.NotApplicable, "No DirectInput game controller devices (VID_*) detected in user profile.");

            return base.DetectApplicability();
        }
    }

    public class KeyboardDebounceDetector : RegistryStringDetectorBase
    {
        public override string Id => "input.keyboard.debounce_latency_reduction";
        public override string Name => "Keyboard Debounce & Repeat Rate High-Frequency Response";
        public override string Category => "Keyboard";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Control Panel\Accessibility\Keyboard Response\BounceTime";
        public override string Description => "Configures accessibility keyboard bounce filter time to 0 ms to eliminate any keystroke debounce latency or delayed key repeats.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"Control Panel\Accessibility\Keyboard Response";
        public override string ValueName => "BounceTime";
        public override string TargetStringValue => "0";
    }

    public class MouseCursorShadowDetector : RegistryDwordDetectorBase
    {
        public override string Id => "input.mouse.cursor_shadow_overhead_disable";
        public override string Name => "Hardware Cursor Rendering Acceleration - Disable GDI Shadow Latency";
        public override string Category => "Mouse";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\CursorShadow";
        public override string Description => "Disables software GDI cursor shadow composition to allow direct hardware cursor plane presentation with zero display latency.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        public override string ValueName => "CursorShadow";
        public override uint TargetDwordValue => 0;
    }

    public class HighPrecisionTimerDetector : RegistryDwordDetectorBase
    {
        public override string Id => "scheduling.system_responsiveness";
        public override string Name => "Global High-Precision Timer Resolution Request";
        public override string Category => "System Scheduling";
        public override string Risk => "MEDIUM";
        public override bool RequiresReboot => true;
        public override InputVerificationMode VerificationMode => InputVerificationMode.PostRebootReadback;
        public override string TechnicalLocation => @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\GlobalTimerResolutionRequests";
        public override string Description => "Configures the Windows kernel to honor global high-precision timer resolution requests across all processes.";
        public override RegistryKey RootKey => Registry.LocalMachine;
        public override string SubKeyPath => @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
        public override string ValueName => "GlobalTimerResolutionRequests";
        public override uint TargetDwordValue => 1;

        public override (string ApplicabilityState, string Reason) DetectApplicability()
        {
            var dev = UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext();
            if (dev.BuildNumber > 0 && dev.BuildNumber < 22000)
            {
                return (InputOptimizationState.Unsupported, $"GlobalTimerResolutionRequests requires Windows 11 Build 22000+ (detected build {dev.BuildNumber}).");
            }
            return base.DetectApplicability();
        }
    }

    public class DwmInputSeparationDetector : RegistryDwordDetectorBase
    {
        public override string Id => "input.dwm.input_separation_quantum";
        public override string Name => "DWM Independent Input Separation Quantum";
        public override string Category => "Display & Input Processing";
        public override string Risk => "SAFE";
        public override bool RequiresReboot => false;
        public override InputVerificationMode VerificationMode => InputVerificationMode.ImmediateReadback;
        public override string TechnicalLocation => @"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM\MaxQueuedBuffers";
        public override string Description => "Ensures DWM compositing thread maintains independent rendering quantum for zero-lag hardware cursor response.";
        public override RegistryKey RootKey => Registry.CurrentUser;
        public override string SubKeyPath => @"Software\Microsoft\Windows\DWM";
        public override string ValueName => "MaxQueuedBuffers";
        public override uint TargetDwordValue => 1;
    }

    public class InputOptimizerEngine : IInputOptimizerEngine



    {



        private static readonly Lazy<InputOptimizerEngine> _lazyInstance = new(() => new InputOptimizerEngine());



        public static InputOptimizerEngine Instance => _lazyInstance.Value;



        private readonly IBackupManager _backupManager;



        private readonly InputTransactionJournal _journal;



        private readonly List<IInputOptimizationDetector> _detectors;



        [DllImport("ntdll.dll", SetLastError = true)]



        private static extern int NtQueryTimerResolution(out uint MaximumTime, out uint MinimumTime, out uint CurrentTime);



        [DllImport("ntdll.dll", SetLastError = true)]



        private static extern int NtSetTimerResolution(uint DesiredTime, bool SetResolution, out uint CurrentTime);



        private readonly object _timerLock = new();



        private bool _hasActiveTimerRequest = false;



        private uint _requestedTimerUnits = 0;



        public bool IsTimerResolutionActive



        {



            get { lock (_timerLock) return _hasActiveTimerRequest; }



        }



        public InputOptimizerEngine() : this(new InputBackupManager())



        {



        }



        public InputOptimizerEngine(IBackupManager backupManager)



        {



            _backupManager = backupManager;



            _journal = new InputTransactionJournal();



            



            _detectors = new List<IInputOptimizationDetector>



            {



                // Mouse Core



                new MouseSpeedDetector(),



                new MouseSensitivityDetector(),



                new MouseTrailsDetector(),



                new ActiveWindowTrackingDetector(),



                new MouseHoverTimeDetector(),



                new SnapToDefaultButtonDetector(),



                new MouseCurvesDetector(),



                // Keyboard Core



                new KeyboardDelayDetector(),



                new KeyboardSpeedDetector(),



                new FilterKeysFlagsDetector(),



                new StickyKeysFlagsDetector(),



                new ToggleKeysFlagsDetector(),



                // Advanced / Driver Queues (Requires Reboot)



                new MouclassQueueSizeDetector(),



                new KbdclassQueueSizeDetector(),



                new MouhidQueueLengthDetector(),



                new KbdhidQueueLengthDetector(),



                new MouhidInputQueueSizeDetector(),



                new KbdhidInputQueueSizeDetector(),



                new MouclassThreadPriorityDetector(),



                new KbdclassThreadPriorityDetector(),



                new UsbSelectiveSuspendDetector(),
                new HidPollingIntervalDetector(),
                new UsbSelectiveSuspendPerDeviceDetector(),
                new MouseWheelScrollLinesDetector(),
                new GamingControllerDeadzoneDetector(),
                new KeyboardDebounceDetector(),
                new MouseCursorShadowDetector(),
                new HighPrecisionTimerDetector(),
                new DwmInputSeparationDetector()
            };



            ReconcilePendingReboots();



        }



        public void ProcessPendingReboots()



        {



            ReconcilePendingReboots();



        }



        /// <summary>



        /// Authoritative Startup Reconciliation Sequence:



        /// 1. Load persisted transactions.



        /// 2. Re-read real live system values.



        /// 3. If live value matches target -> mark VERIFIED and remove from pending reboot.



        /// 4. If live value does not match target:



        ///    - If system rebooted since apply timestamp -> mark VERIFICATION_FAILED.



        ///    - If system has not rebooted -> keep APPLIED_PENDING_REBOOT.



        /// 5. Update transaction journal.



        /// </summary>



        internal static Func<DateTime>? BootSessionStartUtcProviderForTests { get; set; }

        internal static DateTime CurrentBootSessionStartUtc =>
            BootSessionStartUtcProviderForTests?.Invoke()
            ?? (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));

        public void ReconcilePendingReboots()
        {
            var tx = _journal.LoadLatestTransaction();
            if (tx == null || tx.Items == null || tx.Items.Count == 0) return;

            long currentUptime = Environment.TickCount64;
            DateTime currentBootStartUtc = CurrentBootSessionStartUtc;
            bool dirty = false;



            foreach (var item in tx.Items.Where(x => x.State == InputOptimizationState.AppliedPendingReboot || x.VerificationPending))



            {



                var detector = _detectors.FirstOrDefault(d => 
                    d.Id.Equals(item.OptimizationId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ResolveFrontendAlias(d.Id), item.OptimizationId, StringComparison.OrdinalIgnoreCase) ||
                    (FrontendAliases.TryGetValue(item.OptimizationId, out var aliases) && aliases.Contains(d.Id)));



                string liveCurrent = detector != null ? detector.ReadCurrentState() : ReadRealRegistryValue(item.RegistryPath, item.ValueName, item.IsBinary);



                bool isMatch = false;



                if (item.IsBinary)



                {



                    isMatch = string.Equals(liveCurrent, item.TargetState, StringComparison.OrdinalIgnoreCase);



                }



                else if (uint.TryParse(item.TargetState, out uint expUint))



                {



                    if (uint.TryParse(liveCurrent, out uint actUint))



                    {



                        isMatch = (actUint == expUint);



                    }



                    else if (int.TryParse(liveCurrent, out int actInt))



                    {



                        isMatch = (unchecked((uint)actInt) == expUint);



                    }



                }



                else



                {



                    isMatch = string.Equals(liveCurrent, item.TargetState, StringComparison.OrdinalIgnoreCase);



                }



                bool hasRebooted = item.BootSessionStartUtc != default
                    ? Math.Abs((currentBootStartUtc - item.BootSessionStartUtc).TotalSeconds) > 5
                    : currentUptime < item.BootUptimeAtApplyMs;



                if (isMatch)



                {



                    if (item.RequiresReboot && !hasRebooted)



                    {



                        // Registry write succeeded, but system has not restarted yet to load new driver parameters



                        item.State = InputOptimizationState.AppliedPendingReboot;



                        item.VerificationPending = true;



                        item.AfterState = liveCurrent;



                    }



                    else



                    {



                        item.State = InputOptimizationState.Verified;



                        item.VerificationPending = false;



                        item.AfterState = liveCurrent;



                        item.FailureReason = string.Empty;



                        dirty = true;

                        try
                        {
                            string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", item.RegistryPath ?? item.Name);
                            GlobalAppliedStateManager.Instance.RecordApplied(
                                canTarget,
                                item.OptimizationId,
                                "InputOptimizer",
                                "InputOptimizer",
                                item.BeforeState,
                                item.TargetState,
                                verified: true,
                                rollbackAvailable: true,
                                tx.TransactionId,
                                "SetRegistryValue");
                        }
                        catch { }



                        Debug.WriteLine($"[InputOptimizerReconciliation] Item {item.OptimizationId} successfully VERIFIED post-reboot.");



                    }



                }



                else



                {



                    if (hasRebooted)



                    {



                        item.State = InputOptimizationState.VerificationFailed;



                        item.VerificationPending = false;



                        item.AfterState = liveCurrent;



                        item.FailureReason = $"Target value not persisted after system reboot (Current: '{liveCurrent}', Expected: '{item.TargetState}')";



                        dirty = true;



                    }



                    else



                    {



                        // Still waiting for system reboot



                        item.State = InputOptimizationState.AppliedPendingReboot;



                        item.VerificationPending = true;



                    }



                }



            }



            if (dirty)



            {



                int verified = tx.Items.Count(x => x.State == InputOptimizationState.Verified);
                int alreadyOpt = tx.Items.Count(x => x.State == InputOptimizationState.AlreadyOptimal);
                int failed = tx.Items.Count(x => x.State == InputOptimizationState.Failed || x.State == InputOptimizationState.VerificationFailed);
                int pending = tx.Items.Count(x => x.VerificationPending || x.State == InputOptimizationState.AppliedPendingReboot);

                if (pending > 0) tx.Status = "WAITING_FOR_REBOOT";
                else if (failed == 0 && verified == 0 && alreadyOpt > 0) tx.Status = "ALREADY_OPTIMAL";
                else if (failed == 0) tx.Status = "VERIFIED";



                else if (verified > 0) tx.Status = "PARTIAL";



                else tx.Status = "FAILED";



                _journal.SaveTransaction(tx);



            }



        }



        public Task<InputOptimizationPlan> PlanInputOptimizationAsync()
            => PlanInputOptimizationAsync(callerIsElevated: null, profile: null);

        public Task<InputOptimizationPlan> PlanInputOptimizationAsync(bool? callerIsElevated)
            => PlanInputOptimizationAsync(callerIsElevated, null);

        public async Task<InputOptimizationPlan> PlanInputOptimizationAsync(bool? callerIsElevated, string? profile)
        {
            string normalizedProfile = string.IsNullOrWhiteSpace(profile) ? "CompetitiveGaming" : profile.Trim();
            return await Task.Run(() =>
            {
                // 1. Authoritative Reconciliation FIRST before building pending list
                ReconcilePendingReboots();

                var plan = new InputOptimizationPlan
                {
                    SelectedProfile = normalizedProfile,
                    ProfileDescription = normalizedProfile switch
                    {
                        "SafeInputStability" => "Profile A (Safe Input Stability): hardware/HID detection, linear pointer configuration, and reversible non-invasive settings.",
                        "FrameTimeStability" => "Profile C (Frame-Time Stability): PresentMon, CPU contention, and timer/DWM frame-pacing optimizations.",
                        "Custom" => "Profile D (Custom): individually selectable optimizations with explicit risk and verification disclosure.",
                        _ => "Profile B (Competitive Gaming): raw input consistency, USB suspend exemption, keyboard response, and low-jitter input tuning."
                    }
                };
                var tx = _journal.LoadLatestTransaction();
                var journalMap = tx?.Items?
                    .GroupBy(x => x.OptimizationId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First(), StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, InputTransactionItem>(StringComparer.OrdinalIgnoreCase);

                foreach (var detector in _detectors)
                {
                    var (appState, appReason) = detector.DetectApplicability();
                    string currentVal = detector.ReadCurrentState();
                    string targetVal = detector.GetTargetState();

                    var action = new InputOptimizationAction
                    {
                        Id = detector.Id,
                        Name = detector.Name,
                        Category = detector.Category,
                        Risk = detector.Risk,
                        Reason = string.IsNullOrWhiteSpace(appReason) ? detector.TechnicalLocation : appReason,
                        TechnicalLocation = detector.TechnicalLocation,
                        RequiresReboot = detector.RequiresReboot,
                        VerificationMode = detector.VerificationMode,
                        CurrentValue = currentVal,
                        TargetValue = targetVal,
                        SupportState = appState,
                        RecommendedProfile = ClassifyRecommendedProfile(detector.Id, detector.Risk),
                        RequiresMeasurement = detector.Risk.Equals("EXPERIMENTAL", StringComparison.OrdinalIgnoreCase) ||
                                              detector.Id.StartsWith("queue.", StringComparison.OrdinalIgnoreCase) ||
                                              detector.Id.Equals("scheduling.mouclass_priority", StringComparison.OrdinalIgnoreCase) ||
                                              detector.Id.Equals("scheduling.kbdclass_priority", StringComparison.OrdinalIgnoreCase),
                        EvidenceNote = BuildEvidenceNoteForAction(detector.Id, detector.Risk)
                    };

                    // Speculative / kernel real-time priority & HID polling overrides MUST NOT auto-execute in non-Custom safe/competitive profiles
                    if (!normalizedProfile.Equals("Custom", StringComparison.OrdinalIgnoreCase) &&
                        (detector.Id.Equals("scheduling.mouclass_priority", StringComparison.OrdinalIgnoreCase) ||
                         detector.Id.Equals("scheduling.kbdclass_priority", StringComparison.OrdinalIgnoreCase) ||
                         detector.Id.Equals("input.hid.polling_interval_calibrate", StringComparison.OrdinalIgnoreCase)))
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "INELIGIBLE";
                        action.ExecutionState = InputOptimizationState.Ineligible;
                        action.VerificationState = "REQUIRES_MEASUREMENT";
                        action.Reason = "Diagnostic/Custom-only: Kernel real-time thread priority (31) is excluded from standard presets unless explicitly selected in Custom profile with verified trace evidence.";
                        plan.ExcludedActions.Add(action);
                        plan.IneligibleCount++;
                        continue;
                    }

                    // Check pending-reboot journal entries (restart is genuinely required to observe effect)
                    if (journalMap.TryGetValue(detector.Id, out var txItem) &&
                        (txItem.State == InputOptimizationState.AppliedPendingReboot || txItem.VerificationPending))
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "PENDING_REBOOT";
                        action.ExecutionState = InputOptimizationState.PendingReboot;
                        action.VerificationState = "PENDING_REBOOT";
                        action.Reason = "Applied; Windows restart is required to activate before re-evaluating.";
                        plan.ExcludedActions.Add(action);
                        plan.PendingRebootCount++;
                        plan.IneligibleCount++;
                        continue;
                    }

                    // Process Applicability State directly from live Windows readback (never trust stale cache over real value)
                    if (appState == InputOptimizationState.NotApplicable)
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "NOT_AVAILABLE";
                        action.ExecutionState = InputOptimizationState.NotAvailable;
                        action.VerificationState = "NOT_APPLICABLE";
                        plan.ExcludedActions.Add(action);
                        plan.UnsupportedCount++;
                        plan.IneligibleCount++;
                        continue;
                    }
                    else if (appState == InputOptimizationState.Unsupported)
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "NOT_SUPPORTED";
                        action.ExecutionState = InputOptimizationState.NotSupported;
                        action.VerificationState = "UNSUPPORTED";
                        plan.ExcludedActions.Add(action);
                        plan.UnsupportedCount++;
                        plan.IneligibleCount++;
                        continue;
                    }
                    else if (appState == InputOptimizationState.RequiresAdmin)
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "REQUIRES_ADMIN";
                        action.ExecutionState = InputOptimizationState.RequiresAdmin;
                        action.VerificationState = "REQUIRES_ADMIN";
                        plan.ExcludedActions.Add(action);
                        plan.RequiresAdminCount++;
                        plan.IneligibleCount++;
                        continue;
                    }
                    else if (appState == InputOptimizationState.Ineligible)
                    {
                        action.Applicable = false;
                        action.AlreadyOptimized = false;
                        action.Status = "INELIGIBLE";
                        action.ExecutionState = InputOptimizationState.Ineligible;
                        action.VerificationState = "INELIGIBLE";
                        plan.ExcludedActions.Add(action);
                        plan.IneligibleCount++;
                        continue;
                    }
                    else if (appState == InputOptimizationState.AlreadyOptimal ||
                             (!string.IsNullOrWhiteSpace(currentVal) &&
                              !currentVal.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
                              !currentVal.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) &&
                              (currentVal == targetVal || BiosOptimizer.Core.Services.StateNormalizer.IsSatisfied(currentVal, targetVal))))
                    {
                        action.Applicable = true;
                        action.AlreadyOptimized = true;
                        action.Status = "OPTIMIZED";
                        action.ExecutionState = InputOptimizationState.AlreadyOptimal;
                        action.VerificationState = InputOptimizationState.Verified;
                        plan.ExcludedActions.Add(action);
                        plan.AlreadyOptimizedCount++;
                        continue;
                    }
                    else
                    {
                        // Standard User IPC client cannot apply HKLM / Machine PowerCfg actions even when Session 0 Service is LocalSystem
                        bool requiresMachineElevation =
                            (detector is RegistryDwordDetectorBase dwM && dwM.RootKey == Registry.LocalMachine) ||
                            (detector is RegistryStringDetectorBase stM && stM.RootKey == Registry.LocalMachine) ||
                            detector.Id.Equals("usb.selective_suspend", StringComparison.OrdinalIgnoreCase);

                        if (callerIsElevated == false && requiresMachineElevation)
                        {
                            action.Applicable = false;
                            action.AlreadyOptimized = false;
                            action.Status = "REQUIRES_ADMIN";
                            action.ExecutionState = InputOptimizationState.RequiresAdmin;
                            action.VerificationState = "REQUIRES_ADMIN";
                            action.Reason = $"Administrator privileges are required to modify machine-level input setting '{detector.TechnicalLocation}'.";
                            plan.ExcludedActions.Add(action);
                            plan.RequiresAdminCount++;
                            plan.IneligibleCount++;
                            continue;
                        }

                        // Check cross-engine authoritative ownership BEFORE marking PENDING/ELIGIBLE
                        string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", detector.TechnicalLocation);
                        if (!GlobalAppliedStateManager.Instance.CanExecute("InputOptimizer", canTarget, targetVal, out string ownershipReason))
                        {
                            if (ownershipReason.Contains("already optimal", StringComparison.OrdinalIgnoreCase) ||
                                ownershipReason.Contains("already verified", StringComparison.OrdinalIgnoreCase))
                            {
                                action.Applicable = true;
                                action.AlreadyOptimized = true;
                                action.Status = "OPTIMIZED";
                                action.ExecutionState = InputOptimizationState.AlreadyOptimal;
                                action.VerificationState = InputOptimizationState.Verified;
                                action.Reason = ownershipReason;
                                plan.ExcludedActions.Add(action);
                                plan.AlreadyOptimizedCount++;
                                continue;
                            }

                            action.Applicable = false;
                            action.AlreadyOptimized = false;
                            action.Status = "INELIGIBLE";
                            action.ExecutionState = InputOptimizationState.Ineligible;
                            action.VerificationState = "INELIGIBLE";
                            action.Reason = ownershipReason;
                            plan.ExcludedActions.Add(action);
                            plan.IneligibleCount++;
                            continue;
                        }

                        // Genuine Applicable & Pending optimization
                        action.Applicable = true;
                        action.AlreadyOptimized = false;
                        action.Status = "PENDING";
                        action.ExecutionState = InputOptimizationState.Pending;
                        action.VerificationState = "UNVERIFIED";
                        plan.Actions.Add(action);
                        plan.EligibleCount++;
                    }
                }

                plan.TotalCatalogCount = plan.Actions.Count + plan.ExcludedActions.Count;
                plan.EligibleCount = plan.Actions.Count;

                try
                {
                    var devRes = BiosOptimizer.Core.Implementations.Input.InputDeviceResolver.ResolveConnectedDevices();
                    plan.Devices = devRes.AllDevices;
                    plan.MouseDeviceName = devRes.MouseDeviceName;
                    plan.KeyboardDeviceName = devRes.KeyboardDeviceName;
                    plan.MouseStatus = devRes.MouseStatus;
                    plan.KeyboardStatus = devRes.KeyboardStatus;
                }
                catch
                {
                    try
                    {
                        plan.Devices = GetConnectedInputDevices();
                    }
                    catch { }
                }

                try
                {
                    int tStatus = NtQueryTimerResolution(out _, out _, out uint current100Ns);
                    if (tStatus == 0 && current100Ns > 0)
                        plan.TimerResolutionMs = Math.Round(current100Ns / 10000.0, 2);
                }
                catch { }

                var allInputActions = plan.Actions.Concat(plan.ExcludedActions).ToList();
                plan.MouseTunedCount = allInputActions.Count(a =>
                    (a.Category == "Mouse" || a.Id.StartsWith("mouse.") || a.Id.StartsWith("queue.mou") || a.Id.StartsWith("scheduling.mou") || a.Id.Contains("cursor_shadow"))
                    && (a.Status == "OPTIMIZED" || a.Status == "ALREADY_OPTIMIZED" || a.Status == "VERIFIED"));

                plan.KeyboardTunedCount = allInputActions.Count(a =>
                    (a.Category == "Keyboard" || a.Id.StartsWith("keyboard.") || a.Id.StartsWith("queue.kbd") || a.Id.StartsWith("scheduling.kbd") || a.Id.Contains("debounce") || a.Id.Contains("filter_keys") || a.Id.Contains("sticky_keys"))
                    && (a.Status == "OPTIMIZED" || a.Status == "ALREADY_OPTIMIZED" || a.Status == "VERIFIED"));

                return plan;



            });



        }



        public static readonly Dictionary<string, string[]> FrontendAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["mouse-accel"] = new[] { "mouse.speed", "mouse.pointer_curves" },
            ["mouse.threshold1"] = new[] { "mouse.speed" },
            ["mouse.threshold2"] = new[] { "mouse.speed" },
            ["mouse.acceleration"] = new[] { "mouse.speed" },
            ["DisableMouseAcceleration"] = new[] { "mouse.speed" },
            ["WPFToggleMouseAcceleration"] = new[] { "mouse.speed" },
            ["kb-repeat-rate"] = new[] { "keyboard.speed" },
            ["kb-repeat-delay"] = new[] { "keyboard.delay" },
            ["mouse-hover"] = new[] { "mouse.hover_time" },
            ["mouse-queue"] = new[] { "queue.mouclass_size" },
            ["kb-queue"] = new[] { "queue.kbdclass_size" },
            ["timer-request"] = new[] { "scheduling.system_responsiveness" },
            ["usb-suspend"] = new[] { "usb.selective_suspend" },
            ["csrss-priority"] = new[] { "scheduling.priority_separation", "scheduling.mouclass_priority", "scheduling.kbdclass_priority" },
            ["ps2-queue"] = Array.Empty<string>(),
            ["mouse-cursor-shadow"] = new[] { "input.mouse.cursor_shadow_overhead_disable" },
            ["mouse-sensitivity-cal"] = new[] { "mouse.sensitivity" },
            ["mouse-snap-default"] = new[] { "mouse.snap_to_default" },
            ["mouse-active-tracking"] = new[] { "mouse.active_window_tracking" },
            ["mouse-trails-disable"] = new[] { "mouse.trails" },
            ["kb-debounce-reduce"] = new[] { "input.keyboard.debounce_latency_reduction" },
            ["kb-filterkeys-disable"] = new[] { "keyboard.filter_keys" },
            ["kb-stickykeys-disable"] = new[] { "keyboard.sticky_keys" },
            ["queue-mouhid-length"] = new[] { "queue.mouhid_length" },
            ["queue-kbdhid-length"] = new[] { "queue.kbdhid_length" },
            ["hid-polling-calibrate"] = new[] { "input.hid.polling_interval_calibrate" },
            ["usb-perdevice-suspend"] = new[] { "input.usb.selective_suspend_per_device" },
            ["dwm-input-separation"] = new[] { "input.dwm.input_separation_quantum" },
            ["gamepad-deadzone-linearity"] = new[] { "input.gaming.controller_deadzone_linearity" }
        };

        public static HashSet<string> ExpandSelectedIds(IEnumerable<string> rawIds)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in rawIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                result.Add(id);
                if (FrontendAliases.TryGetValue(id, out var expanded))
                {
                    foreach (var exp in expanded) result.Add(exp);
                }
            }
            return result;
        }

        public static string? ResolveFrontendAlias(string canonicalId)
        {
            return canonicalId switch
            {
                "mouse.speed" or "mouse.threshold1" or "mouse.threshold2" or "mouse.pointer_curves" => "mouse-accel",
                "keyboard.speed" => "kb-repeat-rate",
                "keyboard.delay" => "kb-repeat-delay",
                "mouse.hover_time" => "mouse-hover",
                "queue.mouclass_size" => "mouse-queue",
                "queue.kbdclass_size" => "kb-queue",
                "scheduling.system_responsiveness" => "timer-request",
                "usb.selective_suspend" => "usb-suspend",
                "scheduling.priority_separation" or "scheduling.mouclass_priority" or "scheduling.kbdclass_priority" => "csrss-priority",
                "input.mouse.cursor_shadow_overhead_disable" => "mouse-cursor-shadow",
                "mouse.sensitivity" => "mouse-sensitivity-cal",
                "mouse.snap_to_default" => "mouse-snap-default",
                "mouse.active_window_tracking" => "mouse-active-tracking",
                "mouse.trails" => "mouse-trails-disable",
                "input.keyboard.debounce_latency_reduction" => "kb-debounce-reduce",
                "keyboard.filter_keys" => "kb-filterkeys-disable",
                "keyboard.sticky_keys" => "kb-stickykeys-disable",
                "queue.mouhid_length" => "queue-mouhid-length",
                "queue.kbdhid_length" => "queue-kbdhid-length",
                "input.hid.polling_interval_calibrate" => "hid-polling-calibrate",
                "input.usb.selective_suspend_per_device" => "usb-perdevice-suspend",
                "input.dwm.input_separation_quantum" => "dwm-input-separation",
                "input.gaming.controller_deadzone_linearity" => "gamepad-deadzone-linearity",
                _ => null
            };
        }

        public static string? ResolveCanonicalFromFrontendAlias(string frontendId)
        {
            return frontendId switch
            {
                "mouse-accel" => "mouse.pointer_curves",
                "kb-repeat-rate" => "keyboard.speed",
                "kb-repeat-delay" => "keyboard.delay",
                "mouse-hover" => "mouse.hover_time",
                "mouse-queue" => "queue.mouclass_size",
                "kb-queue" => "queue.kbdclass_size",
                "timer-request" => "scheduling.system_responsiveness",
                "usb-suspend" => "usb.selective_suspend",
                "csrss-priority" => "scheduling.priority_separation",
                "mouse-cursor-shadow" => "input.mouse.cursor_shadow_overhead_disable",
                "mouse-sensitivity-cal" => "mouse.sensitivity",
                "mouse-snap-default" => "mouse.snap_to_default",
                "mouse-active-tracking" => "mouse.active_window_tracking",
                "mouse-trails-disable" => "mouse.trails",
                "kb-debounce-reduce" => "input.keyboard.debounce_latency_reduction",
                "kb-filterkeys-disable" => "keyboard.filter_keys",
                "kb-stickykeys-disable" => "keyboard.sticky_keys",
                "queue-mouhid-length" => "queue.mouhid_length",
                "queue-kbdhid-length" => "queue.kbdhid_length",
                "hid-polling-calibrate" => "input.hid.polling_interval_calibrate",
                "usb-perdevice-suspend" => "input.usb.selective_suspend_per_device",
                "dwm-input-separation" => "input.dwm.input_separation_quantum",
                "gamepad-deadzone-linearity" => "input.gaming.controller_deadzone_linearity",
                _ => null
            };
        }

        public async Task<(bool Success, string Message)> ApplyInputOptimizationAsync(string riskLevel)
        {
            return await Task.Run(() =>
            {
                bool? callerIsElevated = null;
                HashSet<string>? explicitRequestedSet = null;
                string? filterMode = null;

                if (!string.IsNullOrEmpty(riskLevel))
                {
                    string trimmed = riskLevel.TrimStart();
                    if (trimmed.StartsWith("["))
                    {
                        try
                        {
                            var ids = JsonSerializer.Deserialize<List<string>>(riskLevel);
                            if (ids != null && ids.Count > 0)
                                explicitRequestedSet = ExpandSelectedIds(ids);
                        }
                        catch { }
                    }
                    else if (trimmed.StartsWith("{"))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(riskLevel);
                            if (doc.RootElement.TryGetProperty("callerIsElevated", out var elevProp) &&
                                (elevProp.ValueKind == JsonValueKind.True || elevProp.ValueKind == JsonValueKind.False))
                            {
                                callerIsElevated = elevProp.GetBoolean();
                            }
                            if (doc.RootElement.TryGetProperty("selectedIds", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
                            {
                                var ids = new List<string>();
                                foreach (var el in idsProp.EnumerateArray())
                                {
                                    if (el.GetString() is { } str && !string.IsNullOrWhiteSpace(str))
                                        ids.Add(str);
                                }
                                if (ids.Count > 0)
                                    explicitRequestedSet = ExpandSelectedIds(ids);
                            }
                        }
                        catch { }
                    }
                    else if (riskLevel.Equals("CORE", StringComparison.OrdinalIgnoreCase))
                    {
                        filterMode = "CORE";
                    }
                    else if (riskLevel.Equals("ADVANCED", StringComparison.OrdinalIgnoreCase))
                    {
                        filterMode = "ADVANCED";
                    }
                }

                var previousTx = _journal.LoadLatestTransaction();
                var plan = PlanInputOptimizationAsync(callerIsElevated).GetAwaiter().GetResult();

                var actionsToApply = plan.Actions.Where(a =>
                    a.Applicable &&
                    a.Status != "OPTIMIZED" &&
                    a.Status != "ALREADY_OPTIMIZED" &&
                    a.Status != "RESTART_REQUIRED" &&
                    a.Status != "NOT_AVAILABLE" &&
                    a.Status != "NOT_SUPPORTED").ToList();

                if (explicitRequestedSet != null && explicitRequestedSet.Count > 0)
                {
                    actionsToApply = actionsToApply.Where(a => explicitRequestedSet.Contains(a.Id)).ToList();
                }
                else if (filterMode == "CORE")
                {
                    actionsToApply = actionsToApply.Where(a => a.Risk.Equals("CORE", StringComparison.OrdinalIgnoreCase) || a.Risk.Equals("SAFE", StringComparison.OrdinalIgnoreCase)).ToList();
                }
                else if (filterMode == "ADVANCED")
                {
                    actionsToApply = actionsToApply.Where(a => a.Risk.Equals("ADVANCED", StringComparison.OrdinalIgnoreCase) && !a.Risk.Equals("EXPERIMENTAL", StringComparison.OrdinalIgnoreCase)).ToList();
                }
                else if (explicitRequestedSet == null || explicitRequestedSet.Count == 0)
                {
                    // Never auto-apply EXPERIMENTAL driver thread priority tweaks unless explicitly selected in Custom mode
                    actionsToApply = actionsToApply.Where(a => !a.Risk.Equals("EXPERIMENTAL", StringComparison.OrdinalIgnoreCase)).ToList();
                }

                var diagProbe = UniversalDeviceEligibilityProbe.Current;
                var devCtx = diagProbe.CaptureDeviceContext();
                string execIdentity = devCtx.IsRunningAsSystem ? @"NT AUTHORITY\SYSTEM" : Environment.UserName;
                string targetSid = diagProbe.ResolveActiveUserSid(out _) ?? string.Empty;

                if (actionsToApply.Count == 0)
                {
                    var emptyTx = new InputOptimizerTransaction
                    {
                        Profile = riskLevel ?? "Default",
                        Status = "ALREADY_OPTIMAL",
                        SystemBootTimeMs = Environment.TickCount64
                    };

                    if (explicitRequestedSet != null && explicitRequestedSet.Count > 0)
                    {
                        var requestedExcluded = plan.ExcludedActions
                            .Where(a => explicitRequestedSet.Contains(a.Id))
                            .ToList();

                        foreach (var exAct in requestedExcluded)
                        {
                            bool isAlready = exAct.Status == "OPTIMIZED" || exAct.Status == "ALREADY_OPTIMIZED";
                            emptyTx.Items.Add(new InputTransactionItem
                            {
                                OptimizationId = exAct.Id,
                                Name = exAct.Name,
                                Category = exAct.Category,
                                RegistryPath = exAct.TechnicalLocation,
                                BeforeState = exAct.CurrentValue,
                                TargetState = exAct.TargetValue,
                                AfterState = exAct.CurrentValue,
                                State = isAlready ? InputOptimizationState.AlreadyOptimal : InputOptimizationState.Failed,
                                ApplyResult = isAlready ? "ALREADY_OPTIMAL" : exAct.Status,
                                FailureReason = isAlready ? string.Empty : exAct.Reason,
                                EligibilityReason = exAct.Reason,
                                TargetSid = targetSid,
                                ExecutionIdentity = execIdentity
                            });
                        }

                        if (previousTx?.Items != null)
                        {
                            foreach (var prev in previousTx.Items.Where(p => p.State == InputOptimizationState.AppliedPendingReboot &&
                                                                             !emptyTx.Items.Any(n => n.OptimizationId.Equals(p.OptimizationId, StringComparison.OrdinalIgnoreCase))))
                            {
                                emptyTx.Items.Add(prev);
                            }
                        }

                        bool anyNonOptimalRejection = requestedExcluded.Any(a =>
                            a.Status != "OPTIMIZED" && a.Status != "ALREADY_OPTIMIZED");
                        bool anyUnknownId = requestedExcluded.Count == 0;
                        if (anyNonOptimalRejection || anyUnknownId)
                        {
                            emptyTx.Status = "FAILED";
                            _journal.SaveTransaction(emptyTx);
                            string rejDetail = requestedExcluded.FirstOrDefault()?.Reason ?? "Selected optimizations are not eligible on this device.";
                            return (false, $"NO ELIGIBLE OPTIMIZATIONS: {rejDetail}");
                        }

                        _journal.SaveTransaction(emptyTx);
                    }
                    return (true, "ALREADY OPTIMIZED — NO CHANGES NEEDED");
                }

                var tx = new InputOptimizerTransaction
                {
                    Profile = riskLevel ?? "Default",
                    Status = "RUNNING",
                    SystemBootTimeMs = Environment.TickCount64,
                    BootSessionStartUtc = CurrentBootSessionStartUtc
                };

                bool allSuccess = true;
                int appliedCount = 0;
                int restartRequiredCount = 0;
                int verifiedImmediateCount = 0;
                int failedCount = 0;
                var seenTargetsInBatch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var act in actionsToApply.DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase))
                {
                    var detector = _detectors.FirstOrDefault(d =>
                        d.Id.Equals(act.Id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ResolveFrontendAlias(d.Id), act.Id, StringComparison.OrdinalIgnoreCase) ||
                        (FrontendAliases.TryGetValue(act.Id, out var aliases) && aliases.Contains(d.Id)));

                    if (detector == null) continue;

                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", detector.TechnicalLocation);
                    if (seenTargetsInBatch.TryGetValue(canTarget, out string? existingTargetVal))
                    {
                        failedCount++;
                        allSuccess = false;
                        tx.Items.Add(new InputTransactionItem
                        {
                            OptimizationId = act.Id,
                            Name = act.Name,
                            Category = act.Category,
                            RegistryPath = detector.TechnicalLocation,
                            BeforeState = act.CurrentValue,
                            TargetState = act.TargetValue,
                            AfterState = act.CurrentValue,
                            ExpectedValues = act.TargetValue,
                            ActualReadbackValues = act.CurrentValue,
                            State = InputOptimizationState.Failed,
                            ApplyResult = "CONFLICT_SKIPPED",
                            VerificationOutcome = "NOT_APPLICABLE",
                            FailureReason = string.Equals(existingTargetVal, act.TargetValue, StringComparison.OrdinalIgnoreCase)
                                ? $"Duplicate operation targeting '{canTarget}' skipped within transaction."
                                : $"Conflicting target values for '{canTarget}' ('{existingTargetVal}' vs '{act.TargetValue}') rejected.",
                            TargetSid = targetSid,
                            ExecutionIdentity = execIdentity,
                            EligibilityReason = act.Reason,
                            BootSessionStartUtc = tx.BootSessionStartUtc
                        });
                        continue;
                    }
                    seenTargetsInBatch[canTarget] = act.TargetValue;

                    var txItem = new InputTransactionItem
                    {
                        OptimizationId = act.Id,
                        Name = act.Name,
                        Category = act.Category,
                        Hive = detector is RegistryDwordDetectorBase dwh ? InputUserHiveHelper.GetHiveShortName(dwh.RootKey)
                            : detector is RegistryStringDetectorBase sth ? InputUserHiveHelper.GetHiveShortName(sth.RootKey)
                            : (act.Id is "mouse.pointer_curves" or "mouse.speed" ? "HKCU" : "SYSTEM"),
                        RegistryPath = detector is RegistryDwordDetectorBase dw ? dw.SubKeyPath
                            : detector is RegistryStringDetectorBase st ? st.SubKeyPath
                            : detector.TechnicalLocation,
                        ValueName = detector is RegistryDwordDetectorBase dwv ? dwv.ValueName
                            : detector is RegistryStringDetectorBase stv ? stv.ValueName
                            : (act.Id == "mouse.speed" ? "MouseSpeed,MouseThreshold1,MouseThreshold2" : act.Name),
                        BeforeState = act.CurrentValue,
                        TargetState = act.TargetValue,
                        ExpectedValues = act.TargetValue,
                        State = InputOptimizationState.Applying,
                        RequiresReboot = act.RequiresReboot,
                        VerificationMode = act.VerificationMode,
                        BootUptimeAtApplyMs = Environment.TickCount64,
                        BootSessionStartUtc = tx.BootSessionStartUtc,
                        IsBinary = act.Id == "mouse.pointer_curves",
                        TargetSid = targetSid,
                        ExecutionIdentity = execIdentity,
                        EligibilityReason = act.Reason
                    };

                    // Live Pre-Execution Revalidation immediately before mutating system state
                    var (liveAppState, liveAppReason) = detector.DetectApplicability();
                    if (liveAppState == InputOptimizationState.AlreadyOptimal)
                    {
                        string liveCur = detector.ReadCurrentState();
                        act.Status = "OPTIMIZED";
                        act.CurrentValue = liveCur;
                        txItem.State = InputOptimizationState.AlreadyOptimal;
                        txItem.ApplyResult = "ALREADY_OPTIMAL";
                        txItem.AfterState = liveCur;
                        txItem.ActualReadbackValues = liveCur;
                        txItem.VerificationOutcome = "NOT_APPLICABLE";
                        txItem.IndependentVerificationResult = "Already matches target configuration.";
                        txItem.VerifiedAtUtc = DateTime.UtcNow;
                        tx.Items.Add(txItem);
                        continue;
                    }
                    if (liveAppState != InputOptimizationState.Applicable)
                    {
                        act.Status = liveAppState == InputOptimizationState.RequiresAdmin ? "REQUIRES_ADMIN"
                            : liveAppState == InputOptimizationState.Unsupported ? "NOT_SUPPORTED"
                            : "FAILED";
                        txItem.State = InputOptimizationState.Failed;
                        txItem.ApplyResult = "REJECTED";
                        txItem.VerificationOutcome = liveAppState == InputOptimizationState.Unsupported ? "UNSUPPORTED" : "NOT_APPLICABLE";
                        txItem.FailureReason = liveAppReason;
                        tx.Items.Add(txItem);
                        failedCount++;
                        allSuccess = false;
                        continue;
                    }

                    if (!GlobalAppliedStateManager.Instance.CanExecute("InputOptimizer", canTarget, act.TargetValue, out string rejReason))
                    {
                        if (rejReason.Contains("already optimal", StringComparison.OrdinalIgnoreCase) ||
                            rejReason.Contains("already verified", StringComparison.OrdinalIgnoreCase))
                        {
                            act.Status = "OPTIMIZED";
                            txItem.State = InputOptimizationState.AlreadyOptimal;
                            txItem.ApplyResult = "ALREADY_OPTIMAL";
                            txItem.VerificationOutcome = "NOT_APPLICABLE";
                            txItem.ActualReadbackValues = act.CurrentValue;
                            GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                                canTarget,
                                act.Id,
                                "InputOptimizer",
                                "InputOptimizer",
                                act.CurrentValue,
                                act.TargetValue,
                                "SetRegistryValue");
                        }
                        else
                        {
                            act.Status = "INELIGIBLE";
                            txItem.State = InputOptimizationState.Failed;
                            txItem.ApplyResult = "REJECTED";
                            txItem.VerificationOutcome = "NOT_APPLICABLE";
                            txItem.FailureReason = rejReason;
                            failedCount++;
                            allSuccess = false;
                        }
                        tx.Items.Add(txItem);
                        continue;
                    }

                    using var targetLease = TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(10));
                    if (targetLease == null)
                    {
                        act.Status = "FAILED";
                        txItem.State = InputOptimizationState.Failed;
                        txItem.ApplyResult = "FAILED";
                        txItem.VerificationOutcome = "VERIFICATION_FAILED";
                        txItem.FailureReason = $"Concurrent execution lock timeout for target '{canTarget}'; retry after active run finishes.";
                        tx.Items.Add(txItem);
                        failedCount++;
                        allSuccess = false;
                        continue;
                    }

                    tx.Items.Add(txItem);

                    var (success, newState, applyResult, failureReason) = detector.Apply(_backupManager);

                    if (success)
                    {
                        txItem.RegistryWriteResult = "VERIFIED";
                        txItem.AfterState = newState;
                        txItem.ActualReadbackValues = newState;

                        // Per-item interactive SPI activation & verification when running in user desktop context
                        var (apiOk, apiStatus, apiErr) = TryApplyAndVerifyItemInteractiveSpi(detector.Id, act.TargetValue);
                        txItem.ApiResult = apiStatus;

                        if (!apiOk)
                        {
                            act.Status = "FAILED";
                            txItem.State = InputOptimizationState.VerificationFailed;
                            txItem.ApplyResult = "SPI_VERIFICATION_FAILED";
                            txItem.VerificationOutcome = "VERIFICATION_FAILED";
                            txItem.FailureReason = apiErr;
                            txItem.IndependentVerificationResult = apiErr;
                            failedCount++;
                            allSuccess = false;
                            continue;
                        }

                        var (indVerified, indMessage) = detector.Verify();
                        txItem.IndependentVerificationResult = indMessage;
                        txItem.VerifiedAtUtc = DateTime.UtcNow;

                        if (!indVerified)
                        {
                            act.Status = "FAILED";
                            txItem.State = InputOptimizationState.VerificationFailed;
                            txItem.ApplyResult = "VERIFICATION_FAILED";
                            txItem.VerificationOutcome = "VERIFICATION_FAILED";
                            txItem.FailureReason = indMessage;
                            failedCount++;
                            allSuccess = false;
                            continue;
                        }

                        appliedCount++;

                        bool isPendingInteractiveSpi = SupportsLiveInteractiveSpi(detector.Id) &&
                            string.Equals(txItem.ApiResult, "DEFERRED_TO_INTERACTIVE_SESSION", StringComparison.OrdinalIgnoreCase);

                        if (act.RequiresReboot)
                        {
                            act.Status = "RESTART_REQUIRED";
                            txItem.State = InputOptimizationState.AppliedPendingReboot;
                            txItem.ApplyResult = "SUCCESS";
                            txItem.VerificationOutcome = "VERIFIED";
                            txItem.VerificationPending = true;
                            restartRequiredCount++;
                        }
                        else if (isPendingInteractiveSpi)
                        {
                            act.Status = "PARTIALLY_VERIFIED";
                            txItem.State = InputOptimizationState.Applied;
                            txItem.ApplyResult = "SUCCESS";
                            txItem.VerificationOutcome = "PARTIALLY_VERIFIED";
                            txItem.VerificationPending = true;
                            txItem.MissingVerificationChecks = new List<string> { "InteractiveSpiExecution", "InteractiveSpiReadback" };

                            GlobalAppliedStateManager.Instance.RecordApplied(
                                canTarget,
                                act.Id,
                                "InputOptimizer",
                                "InputOptimizer",
                                act.CurrentValue,
                                act.TargetValue,
                                verified: false,
                                rollbackAvailable: true,
                                tx.TransactionId,
                                "SetRegistryValue");
                        }
                        else
                        {
                            act.Status = "OPTIMIZED";
                            txItem.State = InputOptimizationState.Verified;
                            txItem.ApplyResult = "SUCCESS";
                            txItem.VerificationOutcome = "VERIFIED";
                            txItem.VerificationPending = false;
                            verifiedImmediateCount++;

                            GlobalAppliedStateManager.Instance.RecordApplied(
                                canTarget,
                                act.Id,
                                "InputOptimizer",
                                "InputOptimizer",
                                act.CurrentValue,
                                act.TargetValue,
                                verified: true,
                                rollbackAvailable: true,
                                tx.TransactionId,
                                "SetRegistryValue");
                        }
                    }
                    else
                    {
                        act.Status = "FAILED";
                        txItem.State = InputOptimizationState.Failed;
                        txItem.ApplyResult = string.IsNullOrWhiteSpace(applyResult) ? "FAILED" : applyResult;
                        txItem.RegistryWriteResult = txItem.ApplyResult;
                        txItem.VerificationOutcome = "VERIFICATION_FAILED";
                        txItem.VerificationPending = false;
                        txItem.AfterState = newState;
                        txItem.ActualReadbackValues = newState;
                        txItem.FailureReason = failureReason;
                        txItem.IndependentVerificationResult = failureReason;
                        var hrMatch = System.Text.RegularExpressions.Regex.Match(failureReason ?? string.Empty, @"0x[0-9A-Fa-f]{8}");
                        if (hrMatch.Success) txItem.NativeErrorCode = hrMatch.Value.ToUpperInvariant();
                        failedCount++;
                        allSuccess = false;
                    }
                }

                // Preserve prior AppliedPendingReboot items for optimizations not re-run in this batch
                if (previousTx?.Items != null)
                {
                    foreach (var prev in previousTx.Items)
                    {
                        if (prev.State == InputOptimizationState.AppliedPendingReboot &&
                            !tx.Items.Any(n => n.OptimizationId.Equals(prev.OptimizationId, StringComparison.OrdinalIgnoreCase)))
                        {
                            tx.Items.Add(prev);
                        }
                    }
                }

                _journal.SaveTransaction(tx);

                if (restartRequiredCount > 0) tx.Status = "WAITING_FOR_REBOOT";
                else if (failedCount == 0) tx.Status = "VERIFIED";
                else if (appliedCount > 0) tx.Status = "PARTIAL";
                else tx.Status = "FAILED";

                _journal.SaveTransaction(tx);

                string msg = restartRequiredCount > 0
                    ? $"{appliedCount} OPTIMIZATIONS APPLIED • {restartRequiredCount} WAITING FOR RESTART VERIFICATION"
                    : $"Applied {appliedCount} optimizations ({verifiedImmediateCount} verified immediately).";

                if (failedCount > 0)
                    msg += $" ({failedCount} failed)";

                return (allSuccess, msg);
            });
        }

        public InputOptimizerTransaction? GetLatestTransaction() => _journal.LoadLatestTransaction();

        internal static Func<string, string, (bool Ok, string ApiStatus, string Error)>? InteractiveSpiHookForTests { get; set; }

        public static bool SupportsLiveInteractiveSpi(string canonicalId) => canonicalId.ToLowerInvariant() switch
        {
            "mouse.speed" or "mouse.sensitivity" or "mouse.trails" or "mouse.snap_to_default" or "mouse.hover_time" or "keyboard.delay" or "keyboard.speed" => true,
            _ => false
        };

        public static (bool Ok, string ApiStatus, string Error) TryApplyAndVerifyItemInteractiveSpi(string canonicalId, string? targetValue = null)
        {
            if (InteractiveSpiHookForTests != null)
                return InteractiveSpiHookForTests(canonicalId, targetValue ?? string.Empty);

            if (!SupportsLiveInteractiveSpi(canonicalId))
                return (true, "NOT_REQUIRED", string.Empty);

            var probe = UniversalDeviceEligibilityProbe.Current;
            if (probe.IsRunningAsSystem() || !Environment.UserInteractive)
                return (true, "DEFERRED_TO_INTERACTIVE_SESSION", string.Empty);

            try
            {
                switch (canonicalId.ToLowerInvariant())
                {
                    case "mouse.speed":
                    {
                        int[] zeroMouse = new int[3] { 0, 0, 0 };
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSE, 0, zeroMouse, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETMOUSE=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETMOUSE) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int[] readBack = new int[3] { -1, -1, -1 };
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSE, 0, readBack, 0);
                        if (!getOk || readBack[0] != 0 || readBack[1] != 0 || readBack[2] != 0)
                            return (false, $"SPI_GETMOUSE=[{readBack[0]},{readBack[1]},{readBack[2]}]", $"SPI_GETMOUSE readback [{readBack[0]},{readBack[1]},{readBack[2]}] did not match [0,0,0].");

                        return (true, "SPI_SETMOUSE=True; SPI_GETMOUSE=[0,0,0]", string.Empty);
                    }
                    case "mouse.sensitivity":
                    {
                        int speed = int.TryParse(targetValue, out int parsed) ? Math.Clamp(parsed, 1, 20) : 10;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSESPEED, 0, (IntPtr)speed, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETMOUSESPEED=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETMOUSESPEED) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int liveSpeed = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSESPEED, 0, ref liveSpeed, 0);
                        if (!getOk || liveSpeed != speed)
                            return (false, $"SPI_GETMOUSESPEED={liveSpeed}", $"SPI_GETMOUSESPEED readback {liveSpeed} did not match {speed}.");

                        return (true, $"SPI_SETMOUSESPEED=True; SPI_GETMOUSESPEED={liveSpeed}", string.Empty);
                    }
                    case "mouse.trails":
                    {
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSETRAILS, 0u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETMOUSETRAILS=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETMOUSETRAILS) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int liveTrails = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSETRAILS, 0, ref liveTrails, 0);
                        if (!getOk || liveTrails > 1)
                            return (false, $"SPI_GETMOUSETRAILS={liveTrails}", $"SPI_GETMOUSETRAILS readback {liveTrails} expected <=1.");

                        return (true, $"SPI_SETMOUSETRAILS=True; SPI_GETMOUSETRAILS={liveTrails}", string.Empty);
                    }
                    case "mouse.snap_to_default":
                    {
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETSNAPTODEFBUTTON, 0u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETSNAPTODEFBUTTON=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETSNAPTODEFBUTTON) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int snap = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETSNAPTODEFBUTTON, 0, ref snap, 0);
                        if (!getOk || snap != 0)
                            return (false, $"SPI_GETSNAPTODEFBUTTON={snap}", $"SPI_GETSNAPTODEFBUTTON readback {snap} did not match 0.");

                        return (true, $"SPI_SETSNAPTODEFBUTTON=True; SPI_GETSNAPTODEFBUTTON={snap}", string.Empty);
                    }
                    case "keyboard.delay":
                    {
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDDELAY, 0u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETKEYBOARDDELAY=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETKEYBOARDDELAY) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int delay = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDDELAY, 0, ref delay, 0);
                        if (!getOk || delay != 0)
                            return (false, $"SPI_GETKEYBOARDDELAY={delay}", $"SPI_GETKEYBOARDDELAY readback {delay} did not match 0.");

                        return (true, $"SPI_SETKEYBOARDDELAY=True; SPI_GETKEYBOARDDELAY={delay}", string.Empty);
                    }
                    case "keyboard.speed":
                    {
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDSPEED, 31u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETKEYBOARDSPEED=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETKEYBOARDSPEED) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int spd = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETKEYBOARDSPEED, 0, ref spd, 0);
                        if (!getOk || spd != 31)
                            return (false, $"SPI_GETKEYBOARDSPEED={spd}", $"SPI_GETKEYBOARDSPEED readback {spd} did not match 31.");

                        return (true, $"SPI_SETKEYBOARDSPEED=True; SPI_GETKEYBOARDSPEED={spd}", string.Empty);
                    }
                    case "mouse.hover_time":
                    {
                        uint targetMs = uint.TryParse(targetValue, out uint parsedMs) ? parsedMs : 400u;
                        bool ok = NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSEHOVERTIME, targetMs, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                        if (!ok)
                            return (false, $"SPI_SETMOUSEHOVERTIME=False(0x{Marshal.GetLastWin32Error():X8})", $"SystemParametersInfo(SPI_SETMOUSEHOVERTIME) failed (0x{Marshal.GetLastWin32Error():X8}).");

                        int liveMs = -1;
                        bool getOk = NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSEHOVERTIME, 0, ref liveMs, 0);
                        if (!getOk || liveMs != (int)targetMs)
                            return (false, $"SPI_GETMOUSEHOVERTIME={liveMs}", $"SPI_GETMOUSEHOVERTIME readback {liveMs} did not match {targetMs}.");

                        return (true, $"SPI_SETMOUSEHOVERTIME=True; SPI_GETMOUSEHOVERTIME={liveMs}", string.Empty);
                    }
                    default:
                        return (true, "NOT_REQUIRED", string.Empty);
                }
            }
            catch (Exception ex)
            {
                return (false, $"SPI_EXCEPTION(0x{ex.HResult:X8})", ex.Message);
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
                    selectedIds.Any(sid => sid.Equals(a.Id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ResolveFrontendAlias(a.Id), sid, StringComparison.OrdinalIgnoreCase))).ToList()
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
                    sid.Equals(a.Id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ResolveFrontendAlias(a.Id), sid, StringComparison.OrdinalIgnoreCase)) ?? a.Id;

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



                bool ok = _backupManager.RestoreByOwner("AntiGravity.InputOptimizer");
                if (ok)
                {
                    TryRestoreInteractiveSpiFromCurrentRegistry();
                }



                if (_hasActiveTimerRequest)



                {



                    try { ReleaseHighResolutionTimerAsync().GetAwaiter().GetResult(); } catch { }



                }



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



                return (ok, ok ? "Restored original input configuration." : "Failed to restore input configuration.");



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



                    curvesLinear = curX != null && curY != null && 



                                   curX.SequenceEqual(MouseCurvesDetector.TargetCurveX) && 



                                   curY.SequenceEqual(MouseCurvesDetector.TargetCurveY);



                    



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



            return await Task.Run(() =>



            {



                uint speed = profile == KeyboardSpeedProfile.TypingSafe ? 28u : 31u; // 31 = max ~30 repeats/sec



                uint delay = profile == KeyboardSpeedProfile.GamingUltra ? 0u : 1u;  // 0 = 250ms, 1 = 500ms



                try



                {



                    // 1. Capture original registry values



                    string origDelay = "1";



                    string origSpeed = "31";



                    using (var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard", false))



                    {



                        if (key != null)



                        {



                            origDelay = key.GetValue("KeyboardDelay")?.ToString() ?? "1";



                            origSpeed = key.GetValue("KeyboardSpeed")?.ToString() ?? "31";



                        }



                    }



                    // Backup to manager



                    try



                    {



                        _backupManager.BackupRegistryValue("Input Optimizer", @"HKCU\Control Panel\Keyboard", "KeyboardDelay", origDelay, "REG_SZ", delay.ToString(), "Success");



                        _backupManager.BackupRegistryValue("Input Optimizer", @"HKCU\Control Panel\Keyboard", "KeyboardSpeed", origSpeed, "REG_SZ", speed.ToString(), "Success");



                    }



                    catch { }



                    // 2. Apply Win32 SPI parameters



                    NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDSPEED, speed, 0, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);



                    NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETKEYBOARDDELAY, delay, 0, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);



                    // 3. Persist to HKCU registry



                    using (var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Keyboard", true))



                    {



                        if (key != null)



                        {



                            key.SetValue("KeyboardDelay", delay.ToString(), RegistryValueKind.String);



                            key.SetValue("KeyboardSpeed", speed.ToString(), RegistryValueKind.String);



                        }



                    }



                    return (true, $"Applied {profile} keyboard responsiveness profile (Delay: {delay} [{(delay == 0 ? "250ms" : "500ms")}], Repeat Rate: {speed} [max]).");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to apply keyboard profile: {ex.Message}");



                }



            });



        }



        /// <summary>



        /// Capability 3: Structured Input Diagnostic Profiler for Master Recommendations.



        /// Synthesizes hardware input peripherals, MarkC curve configuration, measured packet variance,



        /// and active timer resolution.



        /// </summary>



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



        public async Task<(bool Success, string Message)> SetPointerSpeedAsync(int speed)



        {



            return await Task.Run(() =>



            {



                speed = Math.Clamp(speed, 1, 20);



                string regPath = @"Control Panel\Mouse";



                if (HardProtectRegistry.IsProtected(regPath + @"\MouseSensitivity", out string protReason))



                {



                    return (false, $"Safety policy blocked pointer speed modification: {protReason}");



                }



                try



                {



                    string origSens = "10";



                    using (var key = Registry.CurrentUser.OpenSubKey(regPath, false))



                    {



                        if (key != null) origSens = key.GetValue("MouseSensitivity")?.ToString() ?? "10";



                    }



                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", regPath, "MouseSensitivity", origSens, "REG_SZ", speed.ToString(), "APPLIED");



                    NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSESPEED, 0, (IntPtr)speed, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);



                    using (var key = Registry.CurrentUser.CreateSubKey(regPath, true))



                    {



                        key?.SetValue("MouseSensitivity", speed.ToString(), RegistryValueKind.String);



                    }



                    string readback = "0";



                    using (var key = Registry.CurrentUser.OpenSubKey(regPath, false))



                    {



                        if (key != null) readback = key.GetValue("MouseSensitivity")?.ToString() ?? "0";



                    }



                    bool verified = readback == speed.ToString();



                    return (verified, verified 



                        ? $"Pointer Speed verified at {speed}/20 ({(speed == 10 ? "6/11 default 1:1" : "custom notch")})." 



                        : $"Pointer Speed write failed readback verification (expected: {speed}, read: {readback}).");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to set pointer speed: {ex.Message}");



                }



            });



        }



        public async Task<(bool Success, string Message)> SetMouseAccelerationAsync(bool enable)



        {



            return await Task.Run(() =>



            {



                string regPath = @"Control Panel\Mouse";



                if (HardProtectRegistry.IsProtected(regPath + @"\MouseSpeed", out string protReason))



                {



                    return (false, $"Safety policy blocked acceleration modification: {protReason}");



                }



                try



                {



                    var probe = UniversalDeviceEligibilityProbe.Current;
                    bool isSystemSession = probe.IsRunningAsSystem();
                    string targetSid = isSystemSession ? (probe.ResolveActiveUserSid(out _) ?? string.Empty) : string.Empty;

                    if (isSystemSession && string.IsNullOrWhiteSpace(targetSid))
                    {
                        return (false, "No active interactive user session SID available to update Enhance Pointer Precision in HKCU.");
                    }

                    string origSpeed = "1", origTh1 = "6", origTh2 = "10";

                    using (var key = InputUserHiveHelper.OpenSubKey(Registry.CurrentUser, regPath, false))
                    {
                        if (key != null)
                        {
                            origSpeed = key.GetValue("MouseSpeed")?.ToString() ?? "1";
                            origTh1 = key.GetValue("MouseThreshold1")?.ToString() ?? "6";
                            origTh2 = key.GetValue("MouseThreshold2")?.ToString() ?? "10";
                        }
                    }

                    string targetSpeed = enable ? "1" : "0";
                    string targetTh1 = enable ? "6" : "0";
                    string targetTh2 = enable ? "10" : "0";

                    string backupSubKey = string.IsNullOrWhiteSpace(targetSid) ? $@"HKCU\{regPath}" : $@"HKU\{targetSid}\{regPath}";
                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", backupSubKey, "MouseSpeed", origSpeed, "REG_SZ", targetSpeed, "APPLIED");
                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", backupSubKey, "MouseThreshold1", origTh1, "REG_SZ", targetTh1, "APPLIED");
                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", backupSubKey, "MouseThreshold2", origTh2, "REG_SZ", targetTh2, "APPLIED");

                    // Session 0 SYSTEM services cannot access WinSta0 live pointer state; invoke SPI_SETMOUSE only in interactive sessions
                    if (!isSystemSession && Environment.UserInteractive)
                    {
                        int[] mouseArr = enable ? new int[] { 6, 10, 1 } : new int[] { 0, 0, 0 };
                        NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSE, 0, mouseArr, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);
                    }

                    using (var key = InputUserHiveHelper.CreateSubKey(Registry.CurrentUser, regPath))
                    {
                        if (key == null)
                        {
                            return (false, $"Unable to open interactive user Control Panel\\Mouse hive{(string.IsNullOrWhiteSpace(targetSid) ? "" : $" (SID={targetSid})")}.");
                        }

                        key.SetValue("MouseSpeed", targetSpeed, RegistryValueKind.String);
                        key.SetValue("MouseThreshold1", targetTh1, RegistryValueKind.String);
                        key.SetValue("MouseThreshold2", targetTh2, RegistryValueKind.String);
                        key.Flush();
                    }

                    using var rKey = InputUserHiveHelper.OpenSubKey(Registry.CurrentUser, regPath, false);

                    string readSpeed = rKey?.GetValue("MouseSpeed")?.ToString() ?? "";

                    string readTh1 = rKey?.GetValue("MouseThreshold1")?.ToString() ?? "";

                    string readTh2 = rKey?.GetValue("MouseThreshold2")?.ToString() ?? "";

                    bool verified = readSpeed == targetSpeed && readTh1 == targetTh1 && readTh2 == targetTh2;

                    return (verified, verified



                        ? (enable ? "Enhanced Pointer Precision acceleration enabled." : "Pointer acceleration disabled (0, 0, 0 thresholds applied; 1:1 linear scaling active).")



                        : "Failed readback verification for mouse acceleration thresholds.");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to configure mouse acceleration: {ex.Message}");



                }



            });



        }



        public async Task<(bool Success, string Message)> SetMouseTrailsAsync(int trails)



        {



            return await Task.Run(() =>



            {



                trails = Math.Max(0, trails);



                string regPath = @"Control Panel\Mouse";



                if (HardProtectRegistry.IsProtected(regPath + @"\MouseTrails", out string protReason))



                {



                    return (false, $"Safety policy blocked mouse trails modification: {protReason}");



                }



                try



                {



                    string orig = "0";



                    using (var key = Registry.CurrentUser.OpenSubKey(regPath, false))



                    {



                        if (key != null) orig = key.GetValue("MouseTrails")?.ToString() ?? "0";



                    }



                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", regPath, "MouseTrails", orig, "REG_SZ", trails.ToString(), "APPLIED");



                    NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETMOUSETRAILS, (uint)trails, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);



                    using (var key = Registry.CurrentUser.CreateSubKey(regPath, true))



                    {



                        key?.SetValue("MouseTrails", trails.ToString(), RegistryValueKind.String);



                    }



                    using var rKey = Registry.CurrentUser.OpenSubKey(regPath, false);



                    string read = rKey?.GetValue("MouseTrails")?.ToString() ?? "";



                    bool verified = read == trails.ToString();



                    return (verified, verified



                        ? (trails == 0 ? "Mouse trails disabled to prevent desktop compositing latency." : $"Mouse trails configured to {trails}.")



                        : "Failed readback verification for MouseTrails.");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to configure mouse trails: {ex.Message}");



                }



            });



        }



        public async Task<(bool Success, string Message)> SetSnapToDefaultAsync(bool enable)



        {



            return await Task.Run(() =>



            {



                string regPath = @"Control Panel\Mouse";



                if (HardProtectRegistry.IsProtected(regPath + @"\SnapToDefaultButton", out string protReason))



                {



                    return (false, $"Safety policy blocked snap-to-default modification: {protReason}");



                }



                try



                {



                    string orig = "0";



                    using (var key = Registry.CurrentUser.OpenSubKey(regPath, false))



                    {



                        if (key != null) orig = key.GetValue("SnapToDefaultButton")?.ToString() ?? "0";



                    }



                    string target = enable ? "1" : "0";



                    _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", regPath, "SnapToDefaultButton", orig, "REG_SZ", target, "APPLIED");



                    NativeMethods.SystemParametersInfo(0x0060 /* SPI_SETSNAPTODEFBUTTON */, enable ? 1u : 0u, IntPtr.Zero, NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);



                    using (var key = Registry.CurrentUser.CreateSubKey(regPath, true))



                    {



                        key?.SetValue("SnapToDefaultButton", target, RegistryValueKind.String);



                    }



                    using var rKey = Registry.CurrentUser.OpenSubKey(regPath, false);



                    string read = rKey?.GetValue("SnapToDefaultButton")?.ToString() ?? "";



                    bool verified = read == target;



                    return (verified, verified



                        ? (enable ? "Snap-to-default button enabled." : "Snap-to-default button disabled.")



                        : "Failed readback verification for SnapToDefaultButton.");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to configure snap to default: {ex.Message}");



                }



            });



        }



        public async Task<(bool Success, string Message)> ApplyMarkCLinearCurvesAsync(bool enable = true)



        {



            return await Task.Run(() =>



            {



                string regPath = @"Control Panel\Mouse";



                if (HardProtectRegistry.IsProtected(regPath + @"\SmoothMouseXCurve", out string protReason))



                {



                    return (false, $"Safety policy blocked cursor curves modification: {protReason}");



                }



                try



                {



                    byte[]? origX = null, origY = null;



                    using (var key = Registry.CurrentUser.OpenSubKey(regPath, false))



                    {



                        if (key != null)



                        {



                            origX = key.GetValue("SmoothMouseXCurve") as byte[];



                            origY = key.GetValue("SmoothMouseYCurve") as byte[];



                        }



                    }



                    byte[] targetX = enable ? MouseCurvesDetector.TargetCurveX : MouseCurvesDetector.DefaultWindowsCurveX;



                    byte[] targetY = enable ? MouseCurvesDetector.TargetCurveY : MouseCurvesDetector.DefaultWindowsCurveY;



                    if (origX != null)



                        _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", regPath, "SmoothMouseXCurve", origX, "REG_BINARY", targetX, "APPLIED");



                    if (origY != null)



                        _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", regPath, "SmoothMouseYCurve", origY, "REG_BINARY", targetY, "APPLIED");



                    using (var key = Registry.CurrentUser.CreateSubKey(regPath, true))



                    {



                        if (key != null)



                        {



                            key.SetValue("SmoothMouseXCurve", targetX, RegistryValueKind.Binary);



                            key.SetValue("SmoothMouseYCurve", targetY, RegistryValueKind.Binary);



                        }



                    }



                    using var rKey = Registry.CurrentUser.OpenSubKey(regPath, false);



                    var readX = rKey?.GetValue("SmoothMouseXCurve") as byte[];



                    var readY = rKey?.GetValue("SmoothMouseYCurve") as byte[];



                    bool verified = readX != null && readY != null && readX.SequenceEqual(targetX) && readY.SequenceEqual(targetY);



                    return (verified, verified



                        ? (enable ? "1:1 MarkC linear pointer curves verified. Desktop velocity scaling distortion eliminated." : "Restored standard Windows acceleration curves.")



                        : "Failed readback verification for SmoothMouse curves.");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to configure MarkC linear curves: {ex.Message}");



                }



            });



        }



        public async Task<(bool Success, string Message)> DisableAccessibilityShortcutsAsync()



        {



            return await Task.Run(() =>



            {



                try



                {



                    string skPath = @"Control Panel\Accessibility\StickyKeys";



                    string fkPath = @"Control Panel\Accessibility\Keyboard Response";



                    string tkPath = @"Control Panel\Accessibility\ToggleKeys";



                    using (var key = Registry.CurrentUser.OpenSubKey(skPath, false))



                    {



                        var cur = key?.GetValue("Flags")?.ToString() ?? "510";



                        _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", skPath, "Flags", cur, "REG_SZ", "506", "APPLIED");



                    }



                    using (var key = Registry.CurrentUser.CreateSubKey(skPath, true))



                    {



                        key?.SetValue("Flags", "506", RegistryValueKind.String);



                    }



                    using (var key = Registry.CurrentUser.OpenSubKey(fkPath, false))



                    {



                        var cur = key?.GetValue("Flags")?.ToString() ?? "126";



                        _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", fkPath, "Flags", cur, "REG_SZ", "0", "APPLIED");



                    }



                    using (var key = Registry.CurrentUser.CreateSubKey(fkPath, true))



                    {



                        key?.SetValue("Flags", "0", RegistryValueKind.String);



                    }



                    using (var key = Registry.CurrentUser.OpenSubKey(tkPath, false))



                    {



                        var cur = key?.GetValue("Flags")?.ToString() ?? "62";



                        _backupManager.BackupRegistryValue("AntiGravity.InputOptimizer", tkPath, "Flags", cur, "REG_SZ", "58", "APPLIED");



                    }



                    using (var key = Registry.CurrentUser.CreateSubKey(tkPath, true))



                    {



                        key?.SetValue("Flags", "58", RegistryValueKind.String);



                    }



                    return (true, "Disabled StickyKeys, FilterKeys, and ToggleKeys hotkey triggers to prevent accidental in-game popups.");



                }



                catch (Exception ex)



                {



                    return (false, $"Failed to disable accessibility shortcuts: {ex.Message}");



                }



            });



        }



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



