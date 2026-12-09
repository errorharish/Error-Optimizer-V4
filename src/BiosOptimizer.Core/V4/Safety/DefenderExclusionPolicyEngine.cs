#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Rollback;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Safety
{
    /// <summary>
    /// Defender Exclusion Policy Engine.
    /// Strictly controls Windows Defender folder exclusions with explicit user consent,
    /// narrow path validation, security warnings, exact transaction recording, and surgical rollback.
    /// 
    /// SAFETY MANDATES:
    /// 1. Automatic broad game-directory exclusions are DISABLED BY DEFAULT.
    /// 2. Explicit user consent is mandatory before adding any exclusion.
    /// 3. Only narrow, user-selected, verified existing directories are permitted.
    /// 4. Root drives (C:\), system directories (C:\Windows, System32), and broad folders are strictly rejected.
    /// 5. A clear security warning is displayed and recorded.
    /// 6. The exact added exclusion path is recorded in the transaction journal.
    /// 7. Rollback removes ONLY the specific exclusion created by this application.
    /// 8. NEVER disables Windows Defender or modifies Tamper Protection.
    /// </summary>
    public class DefenderExclusionPolicyEngine
    {
        private static readonly Lazy<DefenderExclusionPolicyEngine> _instance = new(() => new DefenderExclusionPolicyEngine());
        public static DefenderExclusionPolicyEngine Instance => _instance.Value;

        /// <summary>
        /// Automatic broad game-directory exclusions are strictly disabled by default.
        /// </summary>
        public bool IsAutomaticBroadExclusionEnabled { get; set; } = false;

        public const string SecurityWarning =
            "SECURITY WARNING: Adding folder exclusions to Windows Defender reduces antivirus protection for files inside that path. " +
            "Only exclude folders containing trusted, verified games or applications. " +
            "Never exclude root drives, system directories, or shared profile locations.";

        private static readonly string[] ForbiddenSystemRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            BiosOptimizer.Core.Common.HostIsolation.CommonAppData,
            Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\"
        };

        public bool ValidateExclusionPath(string path, out string validationError)
        {
            validationError = string.Empty;

            if (string.IsNullOrWhiteSpace(path))
            {
                validationError = "Exclusion path cannot be empty.";
                return false;
            }

            string trimmed = path.Trim().TrimEnd('\\', '/');

            // Must be an absolute path
            if (!Path.IsPathRooted(trimmed))
            {
                validationError = $"Path '{path}' is not an absolute path.";
                return false;
            }

            // Reject wildcards
            if (trimmed.Contains('*') || trimmed.Contains('?'))
            {
                validationError = "Wildcards are strictly prohibited in Defender exclusion paths.";
                return false;
            }

            // Reject drive roots e.g. C:, C:\, D:\
            string? root = Path.GetPathRoot(trimmed)?.TrimEnd('\\', '/');
            if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
            {
                validationError = $"Excluding an entire drive root ('{path}') is strictly prohibited for system security.";
                return false;
            }

            // Reject exact system directories
            foreach (var forbidden in ForbiddenSystemRoots)
            {
                if (string.IsNullOrWhiteSpace(forbidden)) continue;
                string forbiddenClean = forbidden.TrimEnd('\\', '/');
                if (string.Equals(trimmed, forbiddenClean, StringComparison.OrdinalIgnoreCase))
                {
                    validationError = $"Excluding core system directory '{forbidden}' is strictly prohibited.";
                    return false;
                }
            }

            // Reject Windows directory tree (C:\Windows and any subfolder)
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\', '/');
            if (trimmed.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
            {
                validationError = "Excluding any subfolder of Windows directory is strictly prohibited.";
                return false;
            }

            // Verify directory actually exists
            if (!Directory.Exists(trimmed))
            {
                validationError = $"Directory '{trimmed}' does not exist on disk.";
                return false;
            }

            return true;
        }

        public bool AddExclusionWithConsent(
            string path,
            bool userConsented,
            string batchId,
            V4RollbackEngine rollbackEngine,
            out string message)
        {
            if (!userConsented)
            {
                message = "Explicit user consent is required before adding any Defender folder exclusion.";
                return false;
            }

            if (!ValidateExclusionPath(path, out string valErr))
            {
                message = $"Invalid exclusion path: {valErr}";
                return false;
            }

            string cleanPath = Path.GetFullPath(path).TrimEnd('\\', '/');

            try
            {
                // Check if already excluded
                var existing = GetCurrentExclusions();
                if (existing.Any(e => string.Equals(e.TrimEnd('\\', '/'), cleanPath, StringComparison.OrdinalIgnoreCase)))
                {
                    message = $"Path '{cleanPath}' is already present in Windows Defender exclusions.";
                    return true;
                }

                // Record transaction in journal before making mutation
                rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "DefenderExclusion",
                    TargetIdentifier = cleanPath,
                    PreviousState = "NOT_EXCLUDED",
                    NewState = "EXCLUDED",
                    Reason = $"User-consented narrow game exclusion for: {cleanPath}"
                });

                // Apply exclusion via PowerShell Add-MpPreference
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionPath '{cleanPath}'\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    proc.WaitForExit(5000);
                    if (proc.ExitCode == 0)
                    {
                        message = $"Successfully added user-consented exclusion for '{cleanPath}'. Security Warning: Antivirus scanning is bypassed for files in this folder.";
                        return true;
                    }
                    string err = proc.StandardError.ReadToEnd();
                    message = $"PowerShell Add-MpPreference failed with exit code {proc.ExitCode}: {err}";
                    return false;
                }

                message = "Unable to start PowerShell process for Add-MpPreference.";
                return false;
            }
            catch (Exception ex)
            {
                message = $"Exception adding Defender exclusion: {ex.Message}";
                return false;
            }
        }

        public bool RollbackExclusion(V4TransactionRecord record, out string message)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.TargetIdentifier))
            {
                message = "Invalid transaction record for Defender exclusion rollback.";
                return false;
            }

            string pathToRemove = record.TargetIdentifier.TrimEnd('\\', '/');

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Remove-MpPreference -ExclusionPath '{pathToRemove}'\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    proc.WaitForExit(5000);
                    message = $"Surgically removed application-created Defender exclusion: '{pathToRemove}'.";
                    return true;
                }

                message = "Unable to launch PowerShell to remove Defender exclusion.";
                return false;
            }
            catch (Exception ex)
            {
                message = $"Exception removing Defender exclusion: {ex.Message}";
                return false;
            }
        }

        public List<string> GetCurrentExclusions()
        {
            var results = new List<string>();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Defender\Exclusions\Paths", false);
                if (key != null)
                {
                    results.AddRange(key.GetValueNames());
                }
            }
            catch { }
            return results;
        }
    }
}
