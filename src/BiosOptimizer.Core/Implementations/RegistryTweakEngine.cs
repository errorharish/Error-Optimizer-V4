using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Interop;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.Implementations
{
    public class RegistryTweakOperationResult
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Status { get; set; } = "succeeded"; // "succeeded", "failed", "skipped", "unverified"
        public string State { get; set; } = string.Empty; // "APPLIED", "ALREADY_OPTIMAL", "SKIPPED", "BLOCKED", "FAILED"
        public string? Reason { get; set; }
        public string? Verification { get; set; }
        public bool Applied { get; set; }
        public bool AlreadyDesired { get; set; }
        public bool ReadbackVerified { get; set; }
        public bool Failed { get; set; }
        public bool Skipped { get; set; }
        public bool Unverified { get; set; }
        public bool RollbackAvailable { get; set; }
        public string? FailureReason { get; set; }
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string KeyPath { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string OriginalValue { get; set; } = string.Empty;
        public string RequestedValue { get; set; } = string.Empty;
        public bool WriteAttempted { get; set; }
        public bool WriteSucceeded { get; set; }
        public string ReadbackValue { get; set; } = string.Empty;
        public string VerificationResult { get; set; } = "UNVERIFIED";
        public bool AlreadyOptimized => AlreadyDesired;
        public string? ErrorReason => FailureReason;
        public string Detail { get; set; } = string.Empty;
    }

    public class RegistryTweakExecutionResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int AttemptedCount { get; set; }
        public int AppliedCount { get; set; }
        public int AlreadyDesiredCount { get; set; }
        public int VerifiedCount { get; set; }
        public int RestartRequiredCount { get; set; }
        public int FailedCount { get; set; }
        public int SkippedCount { get; set; }
        public string? TransactionId { get; set; }
        public RollbackInfoDto? Rollback => !string.IsNullOrEmpty(TransactionId) ? new RollbackInfoDto { Available = true, RestorePoint = TransactionId, TransactionId = TransactionId } : null;
        public List<RegistryTweakOperationResult> Operations { get; set; } = new();
        public List<RegistryTweakOperationResult> Results => Operations;
    }

    public class RegistryTransactionEntry
    {
        public string TransactionId { get; set; } = Guid.NewGuid().ToString("N");
        public string OptimizationId { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string Path { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string ValueType { get; set; } = "REG_DWORD";
        public string BeforeValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string Applicability { get; set; } = "APPLICABLE";
        public string ApplyState { get; set; } = "APPLIED";
        public bool RequiresReboot { get; set; } = false;
        public string VerificationState { get; set; } = "UNVERIFIED";
        public string RegistryView { get; set; } = "Registry64";
        public string ErrorCode { get; set; } = "0x00000000";
        public string ErrorMessage { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public DateTime? RebootVerifiedTimestamp { get; set; }
    }

    public class RegistryDiagnosticEntry
    {
        public string OptimizationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Hive { get; set; } = "HKLM";
        public string SubKey { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public string RequiredType { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string WindowsBuild { get; set; } = string.Empty;
        public string RegistryView { get; set; } = string.Empty;
        public string PermissionState { get; set; } = string.Empty;
        public string ApplicabilityResult { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string VerificationState { get; set; } = string.Empty;
        public string ErrorCode { get; set; } = "0x00000000";
        public string DiagnosticDetail { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class RegistryTransactionJournal
    {
        private static readonly object _sync = new object();
        private readonly string _journalPath;
        private readonly string _diagnosticsPath;
        private const string RegistryKeyPath = @"Software\ErrorOptimizer\RegistryOptimizer\Transactions";

        public RegistryTransactionJournal()
        {
            string dir = BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory("RegistryOptimizer");
            _journalPath = Path.Combine(dir, "registry_transaction_journal.json");
            _diagnosticsPath = Path.Combine(dir, "registry_diagnostics.json");
        }

        public List<RegistryTransactionEntry> LoadEntries()
        {
            lock (_sync)
            {
                var list = new Dictionary<string, RegistryTransactionEntry>(StringComparer.OrdinalIgnoreCase);

                // 1. Load from file
                try
                {
                    if (File.Exists(_journalPath))
                    {
                        var json = File.ReadAllText(_journalPath);
                        var fromFile = JsonSerializer.Deserialize<List<RegistryTransactionEntry>>(json);
                        if (fromFile != null)
                        {
                            foreach (var item in fromFile)
                            {
                                if (!string.IsNullOrEmpty(item.OptimizationId))
                                    list[item.OptimizationId] = item;
                            }
                        }
                    }
                }
                catch { }

                // 2. Load from registry fallback mirror
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                    if (key != null)
                    {
                        foreach (var subName in key.GetSubKeyNames())
                        {
                            using var sub = key.OpenSubKey(subName, false);
                            if (sub != null)
                            {
                                string optId = sub.GetValue("OptimizationId")?.ToString() ?? subName;
                                if (!list.ContainsKey(optId))
                                {
                                    list[optId] = new RegistryTransactionEntry
                                    {
                                        TransactionId = sub.GetValue("TransactionId")?.ToString() ?? Guid.NewGuid().ToString("N"),
                                        OptimizationId = optId,
                                        Hive = sub.GetValue("Hive")?.ToString() ?? "HKLM",
                                        Path = sub.GetValue("Path")?.ToString() ?? "",
                                        ValueName = sub.GetValue("ValueName")?.ToString() ?? "",
                                        ValueType = sub.GetValue("ValueType")?.ToString() ?? "REG_DWORD",
                                        BeforeValue = sub.GetValue("BeforeValue")?.ToString() ?? "",
                                        TargetValue = sub.GetValue("TargetValue")?.ToString() ?? "",
                                        CurrentValue = sub.GetValue("CurrentValue")?.ToString() ?? "",
                                        Applicability = sub.GetValue("Applicability")?.ToString() ?? "APPLICABLE",
                                        ApplyState = sub.GetValue("ApplyState")?.ToString() ?? "APPLIED",
                                        RequiresReboot = Convert.ToBoolean(sub.GetValue("RequiresReboot") ?? false),
                                        VerificationState = sub.GetValue("VerificationState")?.ToString() ?? "UNVERIFIED",
                                        RegistryView = sub.GetValue("RegistryView")?.ToString() ?? "Registry64",
                                        ErrorCode = sub.GetValue("ErrorCode")?.ToString() ?? "0x00000000",
                                        ErrorMessage = sub.GetValue("ErrorMessage")?.ToString() ?? "",
                                        Timestamp = DateTime.TryParse(sub.GetValue("Timestamp")?.ToString(), out var dt) ? dt : DateTime.UtcNow
                                    };
                                }
                            }
                        }
                    }
                }
                catch { }

                return list.Values.ToList();
            }
        }

        public void SaveEntry(RegistryTransactionEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.OptimizationId)) return;

            lock (_sync)
            {
                var all = LoadEntries();
                int idx = all.FindIndex(x => string.Equals(x.OptimizationId, entry.OptimizationId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) all[idx] = entry;
                else all.Add(entry);

                // 1. Write to JSON
                try
                {
                    string json = JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(_journalPath, json);
                }
                catch { }

                // 2. Mirror to HKCU Registry
                try
                {
                    using var root = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, true);
                    if (root != null)
                    {
                        using var sub = root.CreateSubKey(entry.OptimizationId, true);
                        if (sub != null)
                        {
                            sub.SetValue("TransactionId", entry.TransactionId);
                            sub.SetValue("OptimizationId", entry.OptimizationId);
                            sub.SetValue("Hive", entry.Hive);
                            sub.SetValue("Path", entry.Path);
                            sub.SetValue("ValueName", entry.ValueName);
                            sub.SetValue("ValueType", entry.ValueType);
                            sub.SetValue("BeforeValue", entry.BeforeValue ?? "");
                            sub.SetValue("TargetValue", entry.TargetValue ?? "");
                            sub.SetValue("CurrentValue", entry.CurrentValue ?? "");
                            sub.SetValue("Applicability", entry.Applicability);
                            sub.SetValue("ApplyState", entry.ApplyState);
                            sub.SetValue("RequiresReboot", entry.RequiresReboot ? 1 : 0, RegistryValueKind.DWord);
                            sub.SetValue("VerificationState", entry.VerificationState);
                            sub.SetValue("RegistryView", entry.RegistryView ?? "Registry64");
                            sub.SetValue("ErrorCode", entry.ErrorCode ?? "0x00000000");
                            sub.SetValue("ErrorMessage", entry.ErrorMessage ?? "");
                            sub.SetValue("Timestamp", entry.Timestamp.ToString("O"));
                            if (entry.RebootVerifiedTimestamp.HasValue)
                                sub.SetValue("RebootVerifiedTimestamp", entry.RebootVerifiedTimestamp.Value.ToString("O"));
                        }
                    }
                }
                catch { }
            }
        }

        public void SaveDiagnostics(List<RegistryDiagnosticEntry> diagnostics)
        {
            if (diagnostics == null || diagnostics.Count == 0) return;
            lock (_sync)
            {
                try
                {
                    string json = JsonSerializer.Serialize(diagnostics, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(_diagnosticsPath, json);
                }
                catch { }
            }
        }
    }

    public class RegistryTweakEngine : IRegistryTweakEngine
    {
        private readonly IBackupManager _backupManager;
        private readonly RegistryTransactionJournal _journal;

        public class RegistryTweakDefinition
        {
            public string Id { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public string RootKey { get; set; } = "HKLM"; // "HKLM" or "HKCU"
            public string SubKey { get; set; } = string.Empty;
            public string ValueName { get; set; } = string.Empty;
            public RegistryValueKind ValueKind { get; set; } = RegistryValueKind.DWord;
            public string DefaultValueStr { get; set; } = string.Empty;
            public string TargetValueStr { get; set; } = string.Empty;
            public string DisplayTargetStr { get; set; } = string.Empty;
            public string RiskLevel { get; set; } = "Low";
            public bool RequiresRestart { get; set; } = false;
            public bool RequiresAdmin { get; set; } = true;
            public string SupportedOS { get; set; } = "Windows 10 / 11 (x64 / ARM64)";
            public string HardwarePrerequisites { get; set; } = "None";
            public MissingValueBehavior MissingBehavior { get; set; } = MissingValueBehavior.SafeToCreate;
            public RegistryView PreferredView { get; set; } = RegistryView.Registry64;
            public Func<(bool IsApplicable, string Reason)>? CustomApplicability { get; set; }
            public Func<(bool IsRecommended, string Reason)>? CustomRecommendation { get; set; }
        }

        private readonly List<RegistryTweakDefinition> _tweakDatabase = new List<RegistryTweakDefinition>();

        internal static Func<string, string, string, (bool Handled, object? Value, string ErrorCode)>? RegistryReadHookForTests { get; set; }
        internal static Func<string, string, string, object?, RegistryValueKind, (bool Handled, bool Success, string ErrorCode, string ErrorDetail)>? RegistryWriteHookForTests { get; set; }

        private static (object? Value, RegistryView ResolvedView, string ErrorCode) ReadTargetValue(
            string root, string subKey, string valueName, RegistryView preferredView)
        {
            if (RegistryReadHookForTests != null)
            {
                var (handled, value, errCode) = RegistryReadHookForTests(root, subKey, valueName);
                if (handled)
                    return (value, preferredView, string.IsNullOrEmpty(errCode) ? "0x00000000" : errCode);
            }

            var (rk, resolvedView, code, _) = OpenTargetKeyWithPreflight(root, subKey, false, preferredView);
            object? val = null;
            if (rk != null)
            {
                using (rk) { val = rk.GetValue(valueName); }
            }
            return (val, resolvedView, code);
        }

        public RegistryTweakEngine(IBackupManager backupManager)
        {
            _backupManager = backupManager;
            _journal = new RegistryTransactionJournal();
        }

        public static bool IsRunningAsSystem()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.IsSystem;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsUserProfileSid(string? sid)
        {
            if (string.IsNullOrWhiteSpace(sid))
                return false;
            if (sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                return false;
            return sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ||
                   sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase);
        }

        public static List<string> GetInteractiveUserSids()
        {
            var sids = new List<string>();
            try
            {
                string? activeSid = UniversalDeviceEligibilityProbe.Current.ResolveActiveUserSid(out _);
                if (IsUserProfileSid(activeSid))
                {
                    sids.Add(activeSid!);
                }

                using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                foreach (var name in usersBase.GetSubKeyNames())
                {
                    if (IsUserProfileSid(name) &&
                        !sids.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        using var testSub = usersBase.OpenSubKey(name, false);
                        if (testSub != null)
                        {
                            sids.Add(name);
                        }
                    }
                }
            }
            catch { }
            return sids;
        }

        private static bool IsWindowsVersionSupported(string supportedOS)
        {
            try
            {
                var id = CanonicalSystemIdentity.GetWindowsIdentity();
                int build = id.Build > 0 ? id.Build : Environment.OSVersion.Version.Build;
                return CanonicalSystemIdentity.IsWindowsRuleSupported(supportedOS, build, id.Architecture, id.ProductName, id.Edition);
            }
            catch
            {
                return true;
            }
        }

        public static bool IsWindowsVersionSupportedForProfile(
            string supportedOS,
            int build,
            string architecture = "x64",
            string? productName = null,
            string? edition = null)
        {
            return CanonicalSystemIdentity.IsWindowsRuleSupported(supportedOS, build, architecture, productName, edition);
        }

        #region Robust Cross-PC Registry Access & Read-Back

        public static (RegistryKey? Key, RegistryView ResolvedView, string ErrorCode, string ErrorDetail) OpenTargetKeyWithPreflight(
            string root, string subKey, bool writable, RegistryView preferredView = RegistryView.Registry64)
        {
            var viewsToTry = new[] { preferredView, preferredView == RegistryView.Registry64 ? RegistryView.Registry32 : RegistryView.Registry64 };

            foreach (var view in viewsToTry)
            {
                try
                {
                    if (string.Equals(root, "HKCU", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1. If running under NT AUTHORITY\SYSTEM (Service), resolve active user profile in HKEY_USERS
                        // Fail closed instead of falling back to HKU\.DEFAULT if no interactive profile hive is mounted.
                        if (IsRunningAsSystem())
                        {
                            var sids = GetInteractiveUserSids();
                            if (sids.Count == 0)
                            {
                                return (null, view, "0x80070005", $"Access Denied: No active interactive user SID available in Session 0 for HKCU\\{subKey}.");
                            }

                            var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, view);
                            string primarySid = sids[0];
                            string userSubKey = $"{primarySid}\\{subKey}";

                            try
                            {
                                var key = writable ? usersBase.CreateSubKey(userSubKey, true) : usersBase.OpenSubKey(userSubKey, false);
                                if (key != null)
                                {
                                    if (writable && sids.Count > 1)
                                    {
                                        for (int i = 1; i < sids.Count; i++)
                                        {
                                            try
                                            {
                                                using var mirrorKey = usersBase.CreateSubKey($"{sids[i]}\\{subKey}", true);
                                            }
                                            catch { }
                                        }
                                    }
                                    return (key, view, "0x00000000", "Success via HKEY_USERS interactive SID");
                                }
                                continue;
                            }
                            catch (UnauthorizedAccessException ex)
                            {
                                return (null, view, "0x80070005", $"Access Denied opening HKCU\\{subKey}: {ex.Message}");
                            }
                            catch (System.Security.SecurityException ex)
                            {
                                return (null, view, "0x80070005", $"Security error opening HKCU\\{subKey}: {ex.Message}");
                            }
                            catch (Exception ex)
                            {
                                return (null, view, "0x80004005", $"Error accessing HKEY_USERS: {ex.Message}");
                            }
                        }

                        // 2. Interactive user context (GUI or standard user)
                        try
                        {
                            var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                            var key = writable ? cuBase.CreateSubKey(subKey, true) : cuBase.OpenSubKey(subKey, false);
                            if (key != null) return (key, view, "0x00000000", "Success");
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            return (null, view, "0x80070005", $"Access Denied opening HKCU\\{subKey}: {ex.Message}");
                        }
                        catch (System.Security.SecurityException ex)
                        {
                            return (null, view, "0x80070005", $"Security error opening HKCU\\{subKey}: {ex.Message}");
                        }
                    }
                    else
                    {
                        // Local Machine hive via explicit RegistryView
                        try
                        {
                            var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                            var key = writable ? lmBase.CreateSubKey(subKey, true) : lmBase.OpenSubKey(subKey, false);
                            if (key != null) return (key, view, "0x00000000", "Success");
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            return (null, view, "0x80070005", $"Access Denied opening HKLM\\{subKey}: {ex.Message}");
                        }
                        catch (System.Security.SecurityException ex)
                        {
                            return (null, view, "0x80070005", $"Security error opening HKLM\\{subKey}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    return (null, view, "0x80004005", $"Exception opening base key: {ex.Message}");
                }
            }

            return (null, preferredView, "0x80070002", $"Registry key '{root}\\{subKey}' not found.");
        }

        /// <summary>
        /// Non-mutating write-permission probe across an existing target key or its nearest existing ancestor.
        /// Prevents false ELIGIBLE status for ACL/TrustedInstaller-locked registry paths on client PCs.
        /// </summary>
        private static bool CanProbeWriteAccess(string root, string subKey, RegistryView preferredView, out string errorCode)
        {
            errorCode = "0x00000000";
            if (RegistryReadHookForTests != null)
                return true;

            try
            {
                bool isCu = string.Equals(root, "HKCU", StringComparison.OrdinalIgnoreCase);
                RegistryKey baseKey;
                string effectivePrefix = string.Empty;

                if (isCu && IsRunningAsSystem())
                {
                    var sids = GetInteractiveUserSids();
                    if (sids.Count == 0)
                    {
                        errorCode = "0x80070005";
                        return false;
                    }
                    baseKey = RegistryKey.OpenBaseKey(RegistryHive.Users, preferredView);
                    effectivePrefix = sids[0];
                }
                else
                {
                    baseKey = RegistryKey.OpenBaseKey(
                        isCu ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
                        preferredView);
                }

                using (baseKey)
                {
                    string probe = string.IsNullOrEmpty(effectivePrefix) ? subKey : $"{effectivePrefix}\\{subKey}";
                    while (!string.IsNullOrWhiteSpace(probe))
                    {
                        if (!string.IsNullOrEmpty(effectivePrefix) &&
                            string.Equals(probe, effectivePrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        try
                        {
                            using var writableKey = baseKey.OpenSubKey(probe, writable: true);
                            if (writableKey != null)
                            {
                                return true;
                            }
                        }
                        catch (UnauthorizedAccessException)
                        {
                            errorCode = "0x80070005";
                            return false;
                        }
                        catch (System.Security.SecurityException)
                        {
                            errorCode = "0x80070005";
                            return false;
                        }

                        int sep = probe.LastIndexOf('\\');
                        if (sep <= 0)
                            break;
                        probe = probe.Substring(0, sep);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                errorCode = "0x80070005";
                return false;
            }
            catch (System.Security.SecurityException)
            {
                errorCode = "0x80070005";
                return false;
            }
            catch
            {
                return true;
            }

            return true;
        }

        private static DateTime GetSystemBootTimeUtc()
        {
            try
            {
                return DateTime.UtcNow - TimeSpan.FromMilliseconds((double)Environment.TickCount64);
            }
            catch
            {
                return DateTime.UtcNow;
            }
        }

        private static object ParseTargetValue(string targetStr, RegistryValueKind kind)
        {
            if (kind == RegistryValueKind.DWord)
            {
                string trimmed = targetStr.Trim();
                if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed.Substring(2);

                if (uint.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint uHex) &&
                    (targetStr.Contains("f", StringComparison.OrdinalIgnoreCase) || targetStr.Contains("x", StringComparison.OrdinalIgnoreCase)))
                {
                    return (int)uHex;
                }
                if (uint.TryParse(targetStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out uint uDec))
                {
                    return (int)uDec;
                }
                if (int.TryParse(targetStr, out int iDec))
                {
                    return iDec;
                }
                return 0;
            }
            else if (kind == RegistryValueKind.QWord)
            {
                if (long.TryParse(targetStr, out long qVal)) return qVal;
                if (ulong.TryParse(targetStr, out ulong uqVal)) return (long)uqVal;
                return 0L;
            }
            else if (kind == RegistryValueKind.String)
            {
                string s = targetStr.Trim();
                if (s.StartsWith("\"") && s.EndsWith("\"") && s.Length >= 2)
                {
                    s = s.Substring(1, s.Length - 2);
                }
                return s;
            }
            return targetStr;
        }

        private (bool Matches, string DisplayVal) EvaluateValue(RegistryTweakDefinition def, object? val, string? expectedTargetOverride = null)
        {
            if (val == null) return (false, "NOT CONFIGURED");

            string expected = expectedTargetOverride ?? def.TargetValueStr;
            string sVal = val.ToString() ?? "";
            bool isMatch = StateNormalizer.IsSatisfied(sVal, expected);

            string display;
            if (sVal == "4294967295" || sVal == "-1" || (expected.Equals("ffffffff", StringComparison.OrdinalIgnoreCase) && isMatch))
            {
                display = "0xFFFFFFFF (Disabled)";
            }
            else if (def.ValueKind == RegistryValueKind.String)
            {
                display = $"\"{sVal}\"";
            }
            else
            {
                display = sVal;
            }

            return (isMatch, display);
        }

        #endregion

        private static bool HklmSubKeyExists(string subKey)
        {
            try
            {
                using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = lm.OpenSubKey(subKey, false);
                return k != null;
            }
            catch { return false; }
        }

        private static List<RegistryTweakDefinition> BuildAdaptiveCatalog(AdaptiveDeviceProfile profile, DeviceOsContextSnapshot devCtx)
        {
            int build = profile.Hardware.OperatingSystem.Build.IsDetected
                ? profile.Hardware.OperatingSystem.Build.Value
                : (devCtx.BuildNumber > 0 ? devCtx.BuildNumber : Environment.OSVersion.Version.Build);
            int physicalCores = profile.Hardware.Cpu.PhysicalCores.IsDetected ? profile.Hardware.Cpu.PhysicalCores.Value : Math.Max(2, Environment.ProcessorCount / 2);
            int logicalCores = profile.Hardware.Cpu.LogicalProcessors.IsDetected ? profile.Hardware.Cpu.LogicalProcessors.Value : Environment.ProcessorCount;
            bool isLaptop = (profile.Hardware.Platform.IsLaptop.IsDetected && profile.Hardware.Platform.IsLaptop.Value) || !devCtx.IsOnAcPower;
            bool hasNvme = profile.Hardware.Storage.Any(s =>
                s.Technology.IsDetected && s.Technology.Value == StorageTechnologyKind.Nvme);

            int rssCpus = Math.Clamp(physicalCores, 2, 16);

            var defs = new List<RegistryTweakDefinition>
            {
                new()
                {
                    Id = "tweak.network.lanman_bw",
                    Name = "Disable SMB Network Bandwidth Throttling",
                    Description = "Disables LanmanWorkstation bandwidth throttling timer across SMB file transfers.",
                    Category = "Network",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters",
                    ValueName = "DisableBandwidthThrottling",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Unthrottled SMB)",
                    RiskLevel = "Low",
                    RequiresAdmin = true,
                    HardwarePrerequisites = "LanmanWorkstation Service",
                    CustomApplicability = () => HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters")
                        ? (true, "LanmanWorkstation parameters key present.")
                        : (false, "LanmanWorkstation parameters key unavailable.")
                },
                new()
                {
                    Id = "tweak.network.lanman_mtu",
                    Name = "Preserve Large MTU Windows File Sharing Transfers",
                    Description = "Ensures SMB Large MTU (>64KB) transfers remain active for sustained LAN throughput.",
                    Category = "Network",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters",
                    ValueName = "DisableLargeMtu",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Large MTU Enabled)",
                    RiskLevel = "Low",
                    RequiresAdmin = true,
                    HardwarePrerequisites = "LanmanWorkstation Service",
                    CustomApplicability = () => HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters")
                        ? (true, "LanmanWorkstation parameters key present.")
                        : (false, "LanmanWorkstation parameters key unavailable.")
                },
                new()
                {
                    Id = "tweak.network.sackopts",
                    Name = "Enable TCP Selective Acknowledgments (SACK)",
                    Description = "Ensures RFC 2018 Selective Acknowledgments are enabled on Tcpip stack for packet-loss recovery.",
                    Category = "Network",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters",
                    ValueName = "SackOpts",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Enabled)",
                    RiskLevel = "Low",
                    RequiresAdmin = true,
                    CustomApplicability = () => HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters")
                        ? (true, "TCP/IP parameters key verified.")
                        : (false, "TCP/IP parameters key missing.")
                },
                new()
                {
                    Id = "tweak.network.rss_hash_toeplitz",
                    Name = $"Scale NDIS Receive-Side Scaling Queues ({rssCpus} CPUs)",
                    Description = $"Dynamically sizes NDIS MaxNumRssCpus to detected physical cores ({physicalCores}) up to 16.",
                    Category = "Network",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Services\NDIS\Parameters",
                    ValueName = "MaxNumRssCpus",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "16",
                    TargetValueStr = rssCpus.ToString(),
                    DisplayTargetStr = $"{rssCpus} Physical Cores",
                    RiskLevel = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    HardwarePrerequisites = "Multi-core CPU (>= 4 logical processors) + NDIS",
                    CustomApplicability = () => logicalCores >= 4 && HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Services\NDIS\Parameters")
                        ? (true, $"Multi-core CPU ({physicalCores}C/{logicalCores}T) and NDIS parameters verified.")
                        : (false, $"Requires >=4 logical cores and NDIS\\Parameters (detected {logicalCores} threads).")
                },
                new()
                {
                    Id = "tweak.storage.nvme_storport_idle",
                    Name = "Minimize NVMe StorPort Idle Wake Latency (AC)",
                    Description = "Sets stornvme IdlePowerMode=0 on AC-powered NVMe systems to prevent NVMe D3 wakeup spikes.",
                    Category = "Storage",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device",
                    ValueName = "IdlePowerMode",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Low Latency AC)",
                    RiskLevel = "Medium",
                    RequiresRestart = true,
                    RequiresAdmin = true,
                    HardwarePrerequisites = "NVMe Drive + AC Power (Non-Modern-Standby)",
                    CustomApplicability = () => hasNvme && devCtx.IsOnAcPower && !devCtx.IsModernStandby && HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device")
                        ? (true, "NVMe storage active on AC power (non-S0ix).")
                        : (false, !hasNvme ? "No NVMe storage detected." : "Suppressed on Battery or Modern Standby (S0ix) platforms.")
                },
                new()
                {
                    Id = "tweak.power.faststartup",
                    Name = "Disable Fast Startup (Hiberboot) on Desktop AC",
                    Description = "Prevents stale hybrid-hibernation kernel session caching on Desktop PCs so drivers reinitialize cleanly.",
                    Category = "Power",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Power",
                    ValueName = "HiberbootEnabled",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Clean Boot)",
                    RiskLevel = "Low",
                    RequiresAdmin = true,
                    HardwarePrerequisites = "Desktop / Workstation (non-battery)",
                    CustomApplicability = () => !isLaptop && devCtx.IsOnAcPower && HklmSubKeyExists(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power")
                        ? (true, "Desktop/Workstation host on AC power eligible for clean kernel initialization.")
                        : (false, "Laptop/Battery host preserves Fast Startup preference (NO_CHANGE).")
                },
                new()
                {
                    Id = "tweak.system.long_paths",
                    Name = "Enable Win32 Long File Paths (>260 chars)",
                    Description = "Removes legacy 260-character MAX_PATH truncation for modern compilers, assets, and project trees.",
                    Category = "System",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem",
                    ValueName = "LongPathsEnabled",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Enabled)",
                    RiskLevel = "Safe",
                    RequiresRestart = true,
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.system.wpbt_disable",
                    Name = "Block OEM ACPI WPBT Boot Bloat Injection",
                    Description = "Sets DisableWpbtExecution=1 (Sophia Script verified) to prevent firmware tables from silently installing vendor bloat binaries.",
                    Category = "System",
                    RootKey = "HKLM",
                    SubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager",
                    ValueName = "DisableWpbtExecution",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Protected)",
                    RiskLevel = "Low",
                    RequiresRestart = true,
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.system.wer_dont_show_ui",
                    Name = "Suppress Blocking Windows Error Reporting Modal",
                    Description = "Sets DontShowUI=1 so background crash dumps never stall fullscreen applications.",
                    Category = "System",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting",
                    ValueName = "DontShowUI",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Silent)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.privacy.publish_activities",
                    Name = "Disable Timeline Activity Publishing",
                    Description = "Stops Windows System policy from logging local Activity History timeline feeds.",
                    Category = "Privacy",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                    ValueName = "PublishUserActivities",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.privacy.upload_activities",
                    Name = "Disable Cloud Timeline Activity Sync",
                    Description = "Blocks cloud upload of Timeline activity records.",
                    Category = "Privacy",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                    ValueName = "UploadUserActivities",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.privacy.activity_feed",
                    Name = "Disable Windows Activity Feed History",
                    Description = "Sets EnableActivityFeed policy to 0. Note: Timeline sync was deprecated in newer Windows 11 builds; policy does not disable all OS telemetry.",
                    Category = "Privacy",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\System",
                    ValueName = "EnableActivityFeed",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.privacy.web_search_policy",
                    Name = "Disable Bing Web Results in Windows Search",
                    Description = "Keeps Start Menu / Windows Search local to avoid remote web query latency per keystroke.",
                    Category = "Privacy",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search",
                    ValueName = "DisableWebSearch",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Local Search Only)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true
                },
                new()
                {
                    Id = "tweak.ai.copilot_button",
                    Name = "Hide Taskbar Copilot Button (Win11 22H2+)",
                    Description = "Hides the taskbar Copilot flyout button on supported Windows 11 builds.",
                    Category = "AI Bloat",
                    RootKey = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    ValueName = "ShowCopilotButton",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Hidden)",
                    RiskLevel = "Safe",
                    RequiresAdmin = false,
                    SupportedOS = "Windows 11 Build 22621+",
                    CustomApplicability = () => build >= 22621
                        ? (true, $"Windows Build {build} supports Taskbar Copilot control.")
                        : (false, $"Requires Windows 11 Build 22621+ (detected {build}).")
                },
                new()
                {
                    Id = "tweak.ai.recall_enablement_policy",
                    Name = "Disable Windows Recall AI Snapshots (24H2+)",
                    Description = "Applies AllowRecallEnablement=0 policy on Windows 11 24H2+ (Build 26100+) to eliminate background AI indexing.",
                    Category = "AI Bloat",
                    RootKey = "HKLM",
                    SubKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI",
                    ValueName = "AllowRecallEnablement",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = true,
                    SupportedOS = "Windows 11 Build 26100+",
                    CustomApplicability = () => build >= 26100
                        ? (true, $"Windows 11 24H2+ (Build {build}) Recall AI policy applicable.")
                        : (false, $"Windows Recall policy requires Build 26100+ (detected {build}).")
                },
                new()
                {
                    Id = "tweak.explorer.launch_to_this_pc",
                    Name = "Open File Explorer to This PC",
                    Description = "Avoids cloud/Recent Home lag by opening File Explorer directly to This PC.",
                    Category = "Explorer",
                    RootKey = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    ValueName = "LaunchTo",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "2",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (This PC)",
                    RiskLevel = "Safe",
                    RequiresAdmin = false
                },
                new()
                {
                    Id = "tweak.explorer.disable_autoplay_handlers",
                    Name = "Disable USB/Removable AutoPlay Popup Handlers",
                    Description = "Prevents AutoPlay scanning popups when USB peripherals or storage mount.",
                    Category = "Explorer",
                    RootKey = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers",
                    ValueName = "DisableAutoplay",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "0",
                    TargetValueStr = "1",
                    DisplayTargetStr = "1 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = false
                },
                new()
                {
                    Id = "tweak.network.disable_wpad_proxy_autodetect",
                    Name = "Disable Automatic WPAD HTTP Proxy Detection Delay",
                    Description = "Eliminates WinHTTP WPAD broadcast discovery waits on startup and network calls.",
                    Category = "Network",
                    RootKey = "HKCU",
                    SubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                    ValueName = "AutoDetect",
                    ValueKind = RegistryValueKind.DWord,
                    DefaultValueStr = "1",
                    TargetValueStr = "0",
                    DisplayTargetStr = "0 (Disabled)",
                    RiskLevel = "Safe",
                    RequiresAdmin = false
                }
            };

            return defs;
        }

        public Task<RegistryTweakResponse> ReconcileStartupAsync()
            => Task.Run(() => PlanRegistryTweakInternal(reconcilePending: true));

        public Task<RegistryTweakResponse> PlanRegistryTweakAsync()
            => Task.Run(() => PlanRegistryTweakInternal(reconcilePending: false));

        private RegistryTweakResponse PlanRegistryTweakInternal(bool reconcilePending)
        {
            var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
            var catalog = BuildAdaptiveCatalog(profile, devCtx);
            var journalList = _journal.LoadEntries();
            var journalMap = journalList
                .GroupBy(j => j.OptimizationId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First(), StringComparer.OrdinalIgnoreCase);

            var bootUtc = GetSystemBootTimeUtc();
            var response = new RegistryTweakResponse { Success = true };

            var scannerInputs = new List<AdaptiveCandidateInput>(catalog.Count);
            var curDisplayById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var matchedById = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var appById = new Dictionary<string, (bool Ok, string Reason)>(StringComparer.OrdinalIgnoreCase);

            foreach (var def in catalog)
            {
                var (isApp, appReason) = def.CustomApplicability?.Invoke() ?? (true, "Supported on active Windows configuration.");
                appById[def.Id] = (isApp, appReason);

                var (liveVal, resolvedView, errCode) = ReadTargetValue(def.RootKey, def.SubKey, def.ValueName, def.PreferredView);
                var (matches, displayVal) = EvaluateValue(def, liveVal);
                curDisplayById[def.Id] = liveVal == null && errCode == "0x80070005" ? "Access Denied" : displayVal;
                matchedById[def.Id] = matches;

                if (reconcilePending && journalMap.TryGetValue(def.Id, out var jEntry) &&
                    jEntry.RequiresReboot && (jEntry.ApplyState == "APPLIED_PENDING_REBOOT" || jEntry.VerificationState == "PENDING_REBOOT") &&
                    bootUtc > jEntry.Timestamp)
                {
                    jEntry.CurrentValue = displayVal;
                    jEntry.VerificationState = matches ? "VERIFIED" : "VERIFICATION_FAILED";
                    jEntry.ApplyState = matches ? "APPLIED" : "FAILED";
                    if (matches) jEntry.RebootVerifiedTimestamp = DateTime.UtcNow;
                    _journal.SaveEntry(jEntry);
                }

                scannerInputs.Add(new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                    CandidateId = def.Id,
                    DisplayName = def.Name,
                    ActionType = "SetRegistryValue",
                    RawTarget = $@"{def.RootKey}\{def.SubKey}\{def.ValueName}",
                    ProposedValue = def.TargetValueStr,
                    CurrentValue = liveVal?.ToString() ?? string.Empty,
                    RequiresAdmin = def.RequiresAdmin,
                    HardwareOsCompatible = isApp,
                    TargetAvailable = errCode != "0x80070005",
                    Applicable = isApp,
                    CompatibilityReason = appReason
                });
            }

            var scanReport = AdaptiveOptimizationScanner.Instance.RunFreshPreExecutionScan(AdaptiveScanEngineKind.RegistryIntelligence, scannerInputs);
            var scannedById = scanReport.Candidates.ToDictionary(c => c.CandidateId, StringComparer.OrdinalIgnoreCase);

            foreach (var def in catalog)
            {
                var (isApp, appReason) = appById[def.Id];
                bool matches = matchedById[def.Id];
                scannedById.TryGetValue(def.Id, out var sc);
                journalMap.TryGetValue(def.Id, out var jEntry);

                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{def.RootKey}\{def.SubKey}\{def.ValueName}");
                bool ownerOk = GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "RegistryIntelligence") &&
                               GlobalSystemSettingRegistry.Instance.ValidateExecution("RegistryIntelligence", canTarget, def.TargetValueStr, out string ownRej);
                var (defenderBlocked, defenderReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
                bool safetyBlocked = BiosOptimizer.Core.V4.Safety.SafetyKernel.Instance.IsProtected("SetRegistryValue", $@"{def.RootKey}\{def.SubKey}\{def.ValueName}", def.Name) || defenderBlocked;
                bool hardBlocked = HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, def.TargetValueStr, out string hardReason);
                bool readDenied = string.Equals(curDisplayById[def.Id], "Access Denied", StringComparison.Ordinal);
                bool writeDenied = !readDenied &&
                                   (!def.RequiresAdmin || devCtx.IsElevated) &&
                                   !CanProbeWriteAccess(def.RootKey, def.SubKey, def.PreferredView, out _);
                bool permOk = (!def.RequiresAdmin || devCtx.IsElevated) && !readDenied && !writeDenied;
                bool isPending = jEntry != null && jEntry.RequiresReboot && jEntry.VerificationState == "PENDING_REBOOT";

                string status;
                string applicability;
                string reason;

                if (!ownerOk || hardBlocked || safetyBlocked)
                {
                    status = "NOT APPLICABLE";
                    applicability = (hardBlocked || safetyBlocked) ? "BLOCKED" : "INELIGIBLE";
                    reason = hardBlocked
                        ? hardReason
                        : (defenderBlocked && !string.IsNullOrWhiteSpace(defenderReason)
                            ? defenderReason
                            : (safetyBlocked
                                ? $"SafetyKernel blocked protected target '{def.SubKey}\\{def.ValueName}'."
                                : $"Target owned by '{GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canTarget)}'."));
                }
                else if (!isApp)
                {
                    status = "NOT APPLICABLE";
                    applicability = "NOT_APPLICABLE";
                    reason = appReason;
                }
                else if (sc != null && !sc.AdaptiveValue.IsValidForExecution)
                {
                    status = "UNSUPPORTED";
                    applicability = "UNSUPPORTED";
                    reason = sc.AdaptiveValue.Rationale;
                    response.UnsupportedCount++;
                }
                else if (isPending)
                {
                    status = "RESTART REQUIRED";
                    applicability = "APPLIED_PENDING_REBOOT";
                    reason = "Applied; awaiting Windows restart verification.";
                    response.PendingCount++;
                    response.RestartRequiredCount++;
                }
                else if (matches)
                {
                    status = "ALREADY OPTIMIZED";
                    applicability = "ALREADY_OPTIMAL";
                    reason = "Already at adaptive optimal configuration (NO_CHANGE).";
                    response.AlreadyOptimizedCount++;
                }
                else if (!permOk)
                {
                    status = "ATTENTION REQUIRED";
                    applicability = "REQUIRES_ADMIN";
                    reason = writeDenied
                        ? "Registry key write access is denied on this system (ACL or elevated permissions required)."
                        : "Administrator privileges required.";
                    response.AttentionCount++;
                }
                else if (sc != null && !sc.IsExecutable)
                {
                    status = "UNSUPPORTED";
                    applicability = "UNSUPPORTED";
                    reason = string.IsNullOrWhiteSpace(sc.BlockingReason) ? "Blocked by adaptive safety preflight." : sc.BlockingReason;
                    response.UnsupportedCount++;
                }
                else
                {
                    status = "RECOMMENDED";
                    applicability = "APPLICABLE";
                    reason = appReason;
                    response.RecommendedCount++;
                    response.ApplicableCount++;
                }

                if (!isApp && ownerOk) response.NotApplicableCount++;

                response.Tweaks.Add(new RegistryTweakDto
                {
                    Id = def.Id,
                    Name = def.Name,
                    Description = def.Description,
                    Category = def.Category,
                    CurrentValue = curDisplayById[def.Id],
                    TargetValue = def.DisplayTargetStr,
                    RawTargetValue = sc?.AdaptiveValue.IsValidForExecution == true ? sc.AdaptiveValue.SelectedValue : def.TargetValueStr,
                    BeforeValue = jEntry?.BeforeValue ?? curDisplayById[def.Id],
                    DefaultValue = def.DefaultValueStr,
                    Status = status,
                    Applicability = applicability,
                    VerificationState = matches ? "VERIFIED" : (isPending ? "PENDING_REBOOT" : "UNVERIFIED"),
                    RiskLevel = def.RiskLevel,
                    RootKey = def.RootKey,
                    SubKey = def.SubKey,
                    ValueName = def.ValueName,
                    ValueType = def.ValueKind == RegistryValueKind.String ? "REG_SZ" : "REG_DWORD",
                    SupportedOS = def.SupportedOS,
                    HardwarePrerequisites = def.HardwarePrerequisites,
                    RequiresAdmin = def.RequiresAdmin,
                    RequiresReboot = def.RequiresRestart,
                    RollbackSupported = true,
                    ApplicabilityReason = reason
                });
            }

            response.TotalCount = response.Tweaks.Count;
            response.Message = response.ApplicableCount > 0
                ? $"{response.ApplicableCount} adaptive registry optimization(s) eligible."
                : "All eligible adaptive registry tweaks are already optimal (NO_CHANGE).";
            return response;
        }

        private List<RegistryTweakDefinition> GetUniqueOwnedTweaks()
        {
            var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: false);
            var catalogMap = BuildAdaptiveCatalog(profile, devCtx).ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
            var list = new List<RegistryTweakDefinition>();
            foreach (var entry in _journal.LoadEntries())
            {
                if (string.Equals(entry.ApplyState, "ROLLED_BACK", StringComparison.OrdinalIgnoreCase)) continue;
                if (catalogMap.TryGetValue(entry.OptimizationId, out var cDef))
                {
                    list.Add(cDef);
                }
                else
                {
                    list.Add(new RegistryTweakDefinition
                    {
                        Id = entry.OptimizationId,
                        Name = entry.OptimizationId,
                        RootKey = entry.Hive,
                        SubKey = entry.Path,
                        ValueName = entry.ValueName,
                        ValueKind = string.Equals(entry.ValueType, "REG_SZ", StringComparison.OrdinalIgnoreCase) ? RegistryValueKind.String : RegistryValueKind.DWord,
                        DefaultValueStr = entry.BeforeValue,
                        PreferredView = string.Equals(entry.RegistryView, "Registry32", StringComparison.OrdinalIgnoreCase) ? RegistryView.Registry32 : RegistryView.Registry64
                    });
                }
            }
            return list;
        }

        public async Task<(bool Success, string Message, string Status, int AppliedCount, int VerifiedCount, int RestartRequiredCount, int FailedCount)> ApplyRegistryTweaksAsync(List<string> tweakIds)
        {
            var res = await ExecuteRegistryTweaksAsync(tweakIds).ConfigureAwait(false);
            return (res.Success, res.Message, res.Status, res.AppliedCount, res.VerifiedCount, res.RestartRequiredCount, res.FailedCount);
        }

        public Task<RegistryTweakExecutionResponse> ExecuteRegistryTweaksAsync(List<string> tweakIds)
            => ExecuteRegistryTweaksAsync(tweakIds, acquireCoordinatorLocks: true, dryRun: false);

        public async Task<RegistryTweakExecutionResponse> ExecuteRegistryTweaksAsync(
            List<string> tweakIds,
            bool acquireCoordinatorLocks,
            bool dryRun = false)
        {
            return await Task.Run(() =>
            {
                var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
                var catalog = BuildAdaptiveCatalog(profile, devCtx);
                var requested = tweakIds != null && tweakIds.Count > 0
                    ? catalog.Where(d => tweakIds.Contains(d.Id, StringComparer.OrdinalIgnoreCase)).ToList()
                    : catalog;

                var response = new RegistryTweakExecutionResponse
                {
                    RequestedCount = requested.Count,
                    TransactionId = dryRun ? null : Guid.NewGuid().ToString("N")
                };

                bool hasExplicitSelection = tweakIds != null && tweakIds.Count > 0;
                var preflightInputs = requested.Select(def =>
                {
                    var (isApp, appReason) = def.CustomApplicability?.Invoke() ?? (true, string.Empty);
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{def.RootKey}\{def.SubKey}\{def.ValueName}");
                    object? oldRaw = null;
                    if (isApp)
                    {
                        (oldRaw, _, _) = ReadTargetValue(def.RootKey, def.SubKey, def.ValueName, def.PreferredView);
                    }
                    var (_, oldDisplay) = EvaluateValue(def, oldRaw);
                    var preSel = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                        profile,
                        devCtx,
                        new AdaptiveCandidateInput
                        {
                            Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                            CandidateId = def.Id,
                            DisplayName = def.Name,
                            ActionType = "SetRegistryValue",
                            RawTarget = $@"{def.RootKey}\{def.SubKey}\{def.ValueName}",
                            CurrentValue = oldDisplay,
                            ProposedValue = def.TargetValueStr,
                            RequiresAdmin = def.RequiresAdmin,
                            HardwareOsCompatible = isApp,
                            Applicable = isApp,
                            CompatibilityReason = appReason
                        },
                        canTarget);
                    bool effectiveValid = preSel.IsValidForExecution;
                    string effectiveProposed = effectiveValid ? preSel.SelectedValue : def.TargetValueStr;
                    var (alreadyMatch, _) = isApp ? EvaluateValue(def, oldRaw, effectiveProposed) : (false, oldDisplay);

                    return new PreflightCandidateRequest
                    {
                        CandidateId = def.Id,
                        DisplayName = def.Name,
                        ActionType = "SetRegistryValue",
                        RawTarget = $@"{def.RootKey}\{def.SubKey}\{def.ValueName}",
                        ProposedValue = effectiveProposed,
                        IsSelected = hasExplicitSelection || isApp,
                        IsApplicable = isApp,
                        IsAlreadyOptimal = isApp && alreadyMatch,
                        RequiresAdmin = def.RequiresAdmin,
                        DependenciesMet = isApp,
                        HasExecutionHandler = true,
                        SupportsBackup = true,
                        SupportsReadback = true,
                        IneligibleReason = !isApp ? appReason : (effectiveValid ? string.Empty : preSel.Rationale)
                    };
                }).ToList();

                var (qualifiedIds, blockedDetails) = EnginePreflightValidator.PartitionQualified("RegistryIntelligence", preflightInputs, devCtx.IsElevated, enforceOwnership: true);
                var blockedMap = blockedDetails
                    .GroupBy(b => b.CandidateId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                bool hasNonOptimalRequested = preflightInputs.Any(p => p.IsSelected && !p.IsAlreadyOptimal);
                if (qualifiedIds.Count == 0 && blockedDetails.Count > 0 && hasNonOptimalRequested)
                {
                    foreach (var def in requested.Where(d => blockedMap.ContainsKey(d.Id)))
                    {
                        var bd = blockedMap[def.Id];
                        response.SkippedCount++;
                        response.Operations.Add(new RegistryTweakOperationResult
                        {
                            Id = def.Id,
                            Title = def.Name,
                            Hive = def.RootKey,
                            KeyPath = def.SubKey,
                            ValueName = def.ValueName,
                            RequestedValue = def.TargetValueStr,
                            TargetValue = def.DisplayTargetStr,
                            Skipped = true,
                            Status = "skipped",
                            State = string.Equals(bd.Gate, "Elevation", StringComparison.OrdinalIgnoreCase) ? "REQUIRES_ADMIN" : "BLOCKED",
                            Reason = bd.Reason,
                            FailureReason = bd.Reason
                        });
                    }
                    response.Success = false;
                    response.Status = "PREFLIGHT_BLOCKED";
                    response.Message = $"Preflight blocked {blockedDetails.Count} candidate(s): {blockedDetails[0].Reason}";
                    return response;
                }

                foreach (var def in requested)
                {
                    var op = new RegistryTweakOperationResult
                    {
                        Id = def.Id,
                        Title = def.Name,
                        Hive = def.RootKey,
                        KeyPath = def.SubKey,
                        ValueName = def.ValueName,
                        RequestedValue = def.TargetValueStr,
                        TargetValue = def.DisplayTargetStr
                    };

                    if (blockedMap.TryGetValue(def.Id, out var blockedDetail))
                    {
                        response.SkippedCount++;
                        op.Skipped = true;
                        op.Status = "skipped";
                        op.State = string.Equals(blockedDetail.Gate, "Elevation", StringComparison.OrdinalIgnoreCase) ? "REQUIRES_ADMIN" : "BLOCKED";
                        op.Reason = blockedDetail.Reason;
                        op.FailureReason = blockedDetail.Reason;
                        response.Operations.Add(op);
                        continue;
                    }

                    try
                    {
                        var (isApp, appReason) = def.CustomApplicability?.Invoke() ?? (true, string.Empty);
                        if (!isApp)
                        {
                            response.SkippedCount++;
                            op.Skipped = true;
                            op.Status = "skipped";
                            op.State = "NOT_APPLICABLE";
                            op.Reason = appReason;
                            op.FailureReason = appReason;
                            response.Operations.Add(op);
                            continue;
                        }

                        string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{def.RootKey}\{def.SubKey}\{def.ValueName}");
                        if (!GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "RegistryIntelligence") ||
                            HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, def.TargetValueStr, out _))
                        {
                            response.SkippedCount++;
                            op.Skipped = true;
                            op.Status = "skipped";
                            op.State = "BLOCKED";
                            op.Reason = "Blocked by ownership or SafetyKernel HardProtect policy.";
                            response.Operations.Add(op);
                            continue;
                        }

                        if (def.RequiresAdmin && !devCtx.IsElevated)
                        {
                            response.FailedCount++;
                            op.Failed = true;
                            op.Status = "failed";
                            op.State = "REQUIRES_ADMIN";
                            op.FailureReason = "Administrator privileges required.";
                            response.Operations.Add(op);
                            continue;
                        }

                        var (oldRaw, _, errRead) = ReadTargetValue(def.RootKey, def.SubKey, def.ValueName, def.PreferredView);
                        var (_, oldDisplay) = EvaluateValue(def, oldRaw);

                        var sel = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                            profile,
                            devCtx,
                            new AdaptiveCandidateInput
                            {
                                Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                                CandidateId = def.Id,
                                DisplayName = def.Name,
                                ActionType = "SetRegistryValue",
                                RawTarget = $@"{def.RootKey}\{def.SubKey}\{def.ValueName}",
                                CurrentValue = oldDisplay,
                                ProposedValue = def.TargetValueStr,
                                RequiresAdmin = def.RequiresAdmin,
                                HardwareOsCompatible = isApp,
                                Applicable = isApp,
                                CompatibilityReason = appReason
                            },
                            canTarget);
                        if (!sel.IsValidForExecution)
                        {
                            response.SkippedCount++;
                            op.Skipped = true;
                            op.Status = "skipped";
                            op.State = "NOT_APPLICABLE";
                            op.OriginalValue = oldDisplay;
                            op.CurrentValue = oldDisplay;
                            op.Reason = sel.Rationale;
                            op.FailureReason = sel.Rationale;
                            response.Operations.Add(op);
                            continue;
                        }

                        string effectiveTarget = sel.SelectedValue;
                        op.RequestedValue = effectiveTarget;
                        if (!string.Equals(effectiveTarget, def.TargetValueStr, StringComparison.OrdinalIgnoreCase))
                        {
                            op.TargetValue = effectiveTarget;
                        }

                        var (alreadyMatch, _) = EvaluateValue(def, oldRaw, effectiveTarget);
                        op.OriginalValue = oldDisplay;
                        op.CurrentValue = oldDisplay;

                        if (alreadyMatch)
                        {
                            response.AlreadyDesiredCount++;
                            op.AlreadyDesired = true;
                            op.Status = "succeeded";
                            op.State = "ALREADY_OPTIMAL";
                            op.ReadbackVerified = true;
                            op.ReadbackValue = oldDisplay;
                            op.VerificationResult = "ALREADY_OPTIMAL";
                            op.Reason = "Already at adaptive optimal configuration (NO_CHANGE).";
                            if (!dryRun)
                            {
                                GlobalAppliedStateManager.Instance.RecordObservedOptimal(canTarget, def.Id, "RegistryIntelligence", "RegistryIntelligence", oldDisplay, effectiveTarget, "SetRegistryValue");
                            }
                            response.Operations.Add(op);
                            continue;
                        }

                        if (dryRun)
                        {
                            response.AttemptedCount++;
                            response.AppliedCount++;
                            response.VerifiedCount++;
                            if (def.RequiresRestart) response.RestartRequiredCount++;
                            op.WriteAttempted = false;
                            op.WriteSucceeded = true;
                            op.Applied = true;
                            op.ReadbackVerified = true;
                            op.RollbackAvailable = false;
                            op.ReadbackValue = effectiveTarget;
                            op.Status = "succeeded";
                            op.State = def.RequiresRestart ? "PENDING_REBOOT" : "APPLIED";
                            op.VerificationResult = "DRY_RUN_VALIDATED";
                            op.Verification = $"Dry-run validated target value {effectiveTarget} (read-only).";
                            response.Operations.Add(op);
                            continue;
                        }

                        using var targetLease = acquireCoordinatorLocks
                            ? TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(5))
                            : null;
                        if (acquireCoordinatorLocks && targetLease == null)
                        {
                            response.FailedCount++;
                            op.Failed = true;
                            op.Status = "failed";
                            op.State = "FAILED";
                            op.FailureReason = "Concurrent execution lock timeout.";
                            response.Operations.Add(op);
                            continue;
                        }

                        try
                        {
                            _backupManager.CaptureRegistryTweak(
                                $"AntiGravity.RegistryTweak.{def.Id}",
                                def.Name,
                                def.RootKey,
                                def.SubKey,
                                def.ValueName,
                                oldRaw,
                                def.ValueKind.ToString(),
                                effectiveTarget,
                                def.RiskLevel);
                        }
                        catch (Exception bkEx)
                        {
                            response.FailedCount++;
                            op.Failed = true;
                            op.Status = "failed";
                            op.State = "BACKUP_FAILED";
                            op.FailureReason = $"Pre-execution backup failed: {bkEx.Message}";
                            response.Operations.Add(op);
                            continue;
                        }

                        RegistryView resolvedView = def.PreferredView;
                        if (RegistryWriteHookForTests != null)
                        {
                            object parsed = ParseTargetValue(effectiveTarget, def.ValueKind);
                            var (handled, writeOk, writeCode, writeErr) = RegistryWriteHookForTests(def.RootKey, def.SubKey, def.ValueName, parsed, def.ValueKind);
                            if (handled)
                            {
                                response.AttemptedCount++;
                                op.WriteAttempted = true;
                                if (!writeOk)
                                {
                                    response.FailedCount++;
                                    op.Failed = true;
                                    op.Status = "failed";
                                    op.State = "FAILED";
                                    op.FailureReason = $"{writeCode}: {writeErr}";
                                    response.Operations.Add(op);
                                    continue;
                                }
                            }
                            else
                            {
                                var (rkWrite, openedView, openCode, openErr) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                                resolvedView = openedView;
                                if (rkWrite == null)
                                {
                                    response.AttemptedCount++;
                                    response.FailedCount++;
                                    op.WriteAttempted = true;
                                    op.Failed = true;
                                    op.Status = "failed";
                                    op.State = "FAILED";
                                    op.FailureReason = $"{openCode}: {openErr}";
                                    response.Operations.Add(op);
                                    continue;
                                }

                                response.AttemptedCount++;
                                op.WriteAttempted = true;
                                using (rkWrite)
                                {
                                    rkWrite.SetValue(def.ValueName, parsed, def.ValueKind);
                                    rkWrite.Flush();
                                }
                            }
                        }
                        else
                        {
                            var (rkWrite, openedView, writeCode, writeErr) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                            resolvedView = openedView;
                            if (rkWrite == null)
                            {
                                response.AttemptedCount++;
                                response.FailedCount++;
                                op.WriteAttempted = true;
                                op.Failed = true;
                                op.Status = "failed";
                                op.State = "FAILED";
                                op.FailureReason = $"{writeCode}: {writeErr}";
                                response.Operations.Add(op);
                                continue;
                            }

                            response.AttemptedCount++;
                            op.WriteAttempted = true;
                            using (rkWrite)
                            {
                                object parsed = ParseTargetValue(effectiveTarget, def.ValueKind);
                                rkWrite.SetValue(def.ValueName, parsed, def.ValueKind);
                                rkWrite.Flush();
                            }
                        }

                        var (afterRaw, _, _) = ReadTargetValue(def.RootKey, def.SubKey, def.ValueName, resolvedView);
                        var (verifiedMatch, afterDisplay) = EvaluateValue(def, afterRaw, effectiveTarget);

                        var jEntry = new RegistryTransactionEntry
                        {
                            TransactionId = response.TransactionId!,
                            OptimizationId = def.Id,
                            Hive = def.RootKey,
                            Path = def.SubKey,
                            ValueName = def.ValueName,
                            ValueType = def.ValueKind == RegistryValueKind.String ? "REG_SZ" : "REG_DWORD",
                            BeforeValue = oldRaw?.ToString() ?? "VALUE DID NOT EXIST",
                            TargetValue = effectiveTarget,
                            CurrentValue = afterDisplay,
                            RequiresReboot = def.RequiresRestart,
                            RegistryView = resolvedView.ToString(),
                            ApplyState = verifiedMatch ? (def.RequiresRestart ? "APPLIED_PENDING_REBOOT" : "APPLIED") : "FAILED",
                            VerificationState = verifiedMatch ? (def.RequiresRestart ? "PENDING_REBOOT" : "VERIFIED") : "VERIFICATION_FAILED",
                            ErrorCode = verifiedMatch ? "0x00000000" : "0x80004005",
                            ErrorMessage = verifiedMatch ? string.Empty : $"Readback mismatch ({afterDisplay} != {effectiveTarget})"
                        };
                        _journal.SaveEntry(jEntry);

                        if (verifiedMatch)
                        {
                            response.AppliedCount++;
                            response.VerifiedCount++;
                            if (def.RequiresRestart) response.RestartRequiredCount++;
                            op.WriteSucceeded = true;
                            op.Applied = true;
                            op.ReadbackVerified = true;
                            op.RollbackAvailable = true;
                            op.ReadbackValue = afterDisplay;
                            op.CurrentValue = afterDisplay;
                            op.Status = "succeeded";
                            op.State = def.RequiresRestart ? "PENDING_REBOOT" : "APPLIED";
                            op.VerificationResult = def.RequiresRestart ? "PENDING_REBOOT" : "VERIFIED";
                            op.Verification = $"Confirmed via readback: {afterDisplay}";
                            GlobalAppliedStateManager.Instance.RecordApplied(canTarget, def.Id, "RegistryIntelligence", "RegistryIntelligence", oldDisplay, effectiveTarget, verified: true, rollbackAvailable: true, transactionId: response.TransactionId ?? def.Id, operation: "SetRegistryValue");
                        }
                        else
                        {
                            response.FailedCount++;
                            op.Failed = true;
                            op.Status = "failed";
                            op.State = "FAILED";
                            op.ReadbackValue = afterDisplay;
                            op.VerificationResult = "VERIFICATION_FAILED";
                            op.FailureReason = jEntry.ErrorMessage;
                            GlobalAppliedStateManager.Instance.RecordPartialFailure(canTarget, def.Id, "RegistryIntelligence", oldDisplay, effectiveTarget, jEntry.ErrorMessage, "SetRegistryValue");
                        }
                        response.Operations.Add(op);
                    }
                    catch (Exception ex)
                    {
                        response.AttemptedCount++;
                        response.FailedCount++;
                        op.Failed = true;
                        op.Status = "failed";
                        op.State = "FAILED";
                        op.FailureReason = ex.Message;
                        response.Operations.Add(op);
                    }
                }

                if (!dryRun)
                {
                    try
                    {
                        AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(
                            AdaptiveScanEngineKind.RegistryIntelligence,
                            requested.Select(def => new AdaptiveCandidateInput
                            {
                                Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                                CandidateId = def.Id,
                                DisplayName = def.Name,
                                ActionType = "SetRegistryValue",
                                RawTarget = $@"{def.RootKey}\{def.SubKey}\{def.ValueName}",
                                ProposedValue = def.TargetValueStr,
                                RequiresAdmin = def.RequiresAdmin,
                                HardwareOsCompatible = true,
                                Applicable = true
                            }));
                    }
                    catch { }
                }

                if (response.Operations.Count == 0 || (response.AppliedCount == 0 && response.AlreadyDesiredCount == 0 && response.FailedCount == 0))
                {
                    response.Success = false;
                    response.Status = "NO_ELIGIBLE_OPERATIONS";
                    response.Message = "NO ELIGIBLE ADAPTIVE REGISTRY OPTIMIZATIONS";
                }
                else
                {
                    response.Success = response.FailedCount == 0;
                    response.Status = response.FailedCount > 0
                        ? (response.AppliedCount > 0 ? "PARTIAL_SUCCESS" : "FAILED")
                        : (response.AppliedCount == 0 ? "ALREADY_OPTIMAL" : (response.RestartRequiredCount > 0 ? "RESTART_REQUIRED" : "SUCCESS"));
                    response.Message = response.Success
                        ? (response.AppliedCount == 0
                            ? $"{response.AlreadyDesiredCount} ALREADY OPTIMAL • NO_CHANGE"
                            : $"{response.AppliedCount} APPLIED & VERIFIED • {response.AlreadyDesiredCount} ALREADY OPTIMAL")
                        : $"{response.AppliedCount} APPLIED • {response.FailedCount} FAILED";
                }

                return response;
            });
        }

        public async Task<(bool Success, string Message, string Status, int RestoredCount, int FailedCount)> RestoreRegistryTweaksAsync(List<string> tweakIds)
        {
            return await Task.Run(() =>
            {
                var ownedTweaks = GetUniqueOwnedTweaks();
                var tweaksToRestore = (tweakIds == null || tweakIds.Count == 0)
                    ? ownedTweaks
                    : ownedTweaks.Where(t => tweakIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList();

                int restoredCount = 0;
                int failedCount = 0;
                var journalMap = _journal.LoadEntries().ToDictionary(x => x.OptimizationId, x => x, StringComparer.OrdinalIgnoreCase);

                foreach (var def in tweaksToRestore)
                {
                    try
                    {
                        string ownerTag = $"AntiGravity.RegistryTweak.{def.Id}";
                        var backupRes = _backupManager.RestoreProfileAsync(ownerTag).GetAwaiter().GetResult();
                        bool backupRestored = backupRes.Success && backupRes.RestoredCount > 0;

                        journalMap.TryGetValue(def.Id, out var entry);
                        if (!backupRestored && entry != null)
                        {
                            var (key, _, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, true, def.PreferredView);
                            if (key != null)
                            {
                                using (key)
                                {
                                    if (IsAbsentBeforeValue(entry.BeforeValue))
                                    {
                                        try { key.DeleteValue(def.ValueName, false); } catch { }
                                    }
                                    else if (def.ValueKind == RegistryValueKind.DWord && TryParseJournalDword(entry.BeforeValue, out int iVal))
                                    {
                                        key.SetValue(def.ValueName, iVal, RegistryValueKind.DWord);
                                    }
                                    else
                                    {
                                        key.SetValue(def.ValueName, entry.BeforeValue, def.ValueKind);
                                    }
                                    key.Flush();
                                    backupRestored = true;
                                }
                            }
                        }

                        if (backupRestored)
                        {
                            bool verifiedReadback = VerifyRestoredRegistryReadback(def, entry);
                            if (!verifiedReadback)
                            {
                                failedCount++;
                                continue;
                            }

                            restoredCount++;
                            string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{def.RootKey}\\{def.SubKey}\\{def.ValueName}");
                            string restoredDisplay = entry != null ? entry.BeforeValue : def.DefaultValueStr;
                            GlobalAppliedStateManager.Instance.RecordRollback(canTarget, restoredDisplay);
                            if (entry != null)
                            {
                                entry.ApplyState = "ROLLED_BACK";
                                entry.VerificationState = "VERIFIED";
                                _journal.SaveEntry(entry);
                            }
                        }
                    }
                    catch
                    {
                        failedCount++;
                    }
                }

                bool restoreOk = failedCount == 0 && restoredCount > 0;
                return (restoreOk,
                    restoreOk
                        ? $"Restored and verified {restoredCount} registry tweaks to original state."
                        : $"Rollback incomplete: {restoredCount} restored, {failedCount} failed.",
                    restoreOk ? "SUCCESS" : (restoredCount > 0 ? "PARTIAL" : "FAILED"),
                    restoredCount,
                    failedCount);
            });
        }

        private static bool IsAbsentBeforeValue(string? val) =>
            string.IsNullOrEmpty(val) ||
            string.Equals(val, "VALUE DID NOT EXIST", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(val, "NOT CONFIGURED", StringComparison.OrdinalIgnoreCase);

        private static bool TryParseJournalDword(string? raw, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (int.TryParse(s, out value)) return true;
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                int spaceIdx = s.IndexOf(' ');
                string hexPart = (spaceIdx > 2 ? s.Substring(2, spaceIdx - 2) : s.Substring(2)).Trim();
                if (int.TryParse(hexPart, System.Globalization.NumberStyles.HexNumber, null, out value))
                    return true;
            }
            return false;
        }

        private bool VerifyRestoredRegistryReadback(RegistryTweakDefinition def, RegistryTransactionEntry? entry)
        {
            var (rk, _, _, _) = OpenTargetKeyWithPreflight(def.RootKey, def.SubKey, false, def.PreferredView);
            object? currentVal = null;
            if (rk != null)
            {
                using (rk)
                {
                    currentVal = rk.GetValue(def.ValueName);
                }
            }

            if (entry == null)
                return true;

            if (IsAbsentBeforeValue(entry.BeforeValue))
                return currentVal == null;

            if (def.ValueKind == RegistryValueKind.DWord && TryParseJournalDword(entry.BeforeValue, out int expectedDw))
            {
                if (currentVal is int ci) return ci == expectedDw;
                if (currentVal is uint cu) return unchecked((int)cu) == expectedDw;
                return currentVal != null && int.TryParse(currentVal.ToString(), out int cp) && cp == expectedDw;
            }

            return string.Equals(currentVal?.ToString() ?? string.Empty, entry.BeforeValue, StringComparison.OrdinalIgnoreCase);
        }
    }
}

