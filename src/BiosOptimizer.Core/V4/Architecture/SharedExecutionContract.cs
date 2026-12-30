#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Canonical aggregate terminal states across Debloater, Input Optimizer, and Core Optimization.
    /// </summary>
    public static class SharedAggregateStates
    {
        public const string Completed = "COMPLETED";
        public const string PartiallyCompleted = "PARTIALLY_COMPLETED";
        public const string Failed = "FAILED";
        public const string NoEligibleOperations = "NO_ELIGIBLE_OPERATIONS";
        public const string PendingReboot = "PENDING_REBOOT";
        public const string AdaptiveEnginePending = "ADAPTIVE_ENGINE_PENDING";
        public const string AdaptiveEnginePendingMessage =
            "ADAPTIVE_ENGINE_PENDING: Legacy optimization engine removed; awaiting Adaptive Optimization Engine.";

        public static string ComputeAggregateState(
            int verifiedCount,
            int alreadyOptimalCount,
            int failedCount,
            int requiresRebootCount,
            int rejectedCount,
            int unverifiedCount)
        {
            int totalFailures = failedCount + rejectedCount + unverifiedCount;
            int totalSuccesses = verifiedCount + alreadyOptimalCount;

            if (totalFailures > 0 && totalSuccesses > 0)
                return PartiallyCompleted;

            if (totalFailures > 0)
                return Failed;

            if (requiresRebootCount > 0)
                return PendingReboot;

            if (totalSuccesses == 0)
                return NoEligibleOperations;

            return Completed;
        }
    }

    /// <summary>
    /// Shared canonical operation contract enforced across Debloater, Input Optimizer, and Core Optimization.
    /// </summary>
    public sealed class CanonicalOperationExecutionRecord
    {
        public string OperationId { get; set; } = string.Empty;
        public string Engine { get; set; } = string.Empty;
        public int PassNumber { get; set; } = 1;
        public string AuthoritativeOwner { get; set; } = string.Empty;
        public string CanonicalTarget { get; set; } = string.Empty;
        public string ExactResource { get; set; } = string.Empty;
        public string RequiredPermissions { get; set; } = string.Empty;
        public string EligibilityState { get; set; } = string.Empty;
        public string EligibilityReason { get; set; } = string.Empty;
        public string PreExecutionState { get; set; } = string.Empty;
        public string ExecutionMethod { get; set; } = string.Empty;
        public string NativeErrorCode { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
        public string PostExecutionState { get; set; } = string.Empty;
        public bool ReadbackVerified { get; set; }
        public string ReadbackDetail { get; set; } = string.Empty;
        public bool RequiresReboot { get; set; }
        public bool RuntimeBehaviorActive { get; set; }
        public bool RollbackAttempted { get; set; }
        public bool RollbackVerified { get; set; }
        public string RollbackMessage { get; set; } = string.Empty;
        public string ExecutionIdentity { get; set; } = string.Empty;
        public string TargetSid { get; set; } = string.Empty;
        public string OsBuild { get; set; } = string.Empty;
        public string HardwareContext { get; set; } = string.Empty;
        public long DurationMs { get; set; }
        public string FinalState { get; set; } = "NOT_STARTED";
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Coordinates exclusive per-target locks across all optimization engines so concurrent runs
    /// cannot mutate or roll back the exact same Windows resource simultaneously.
    /// </summary>
    public sealed class TargetExecutionCoordinator
    {
        private static readonly Lazy<TargetExecutionCoordinator> _instance = new(() => new TargetExecutionCoordinator());
        public static TargetExecutionCoordinator Instance => _instance.Value;

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _targetLocks = new(StringComparer.OrdinalIgnoreCase);

        public TargetExecutionLease? TryAcquire(string canonicalTarget, TimeSpan timeout)
        {
            string key = string.IsNullOrWhiteSpace(canonicalTarget)
                ? "__GLOBAL_FALLBACK__"
                : canonicalTarget.Trim().ToUpperInvariant();

            var sem = _targetLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!sem.Wait(timeout))
                return null;

            return new TargetExecutionLease(sem);
        }

        /// <summary>
        /// Acquires coordinated in-process and cross-process mutual exclusion for Windows power-scheme/ASPM mutations
        /// so PowerSettingOptimizationHandler, BackupManager rollbacks, and ReconcileGovernorTickAsync cannot race.
        /// Note: Callers like UniversalEligibilityEngine.ExecutePlanAsync may already hold the per-target lease for
        /// canonicalTarget, so this method locks the dedicated scheme-mutation domain + cross-process named semaphore.
        /// </summary>
        public IDisposable? TryAcquirePowerMutationLock(string canonicalTarget, TimeSpan timeout)
        {
            const string schemeKey = "PWR:SCHEME_MUTATION";
            var schemeLease = TryAcquire(schemeKey, timeout);
            if (schemeLease == null)
                return null;

            Semaphore? crossProcessSem = null;
            bool semOwned = false;
            try
            {
                // Named Semaphore has no thread-affinity, making it safe across async continuations.
                crossProcessSem = new Semaphore(1, 1, @"Local\ErrorOptimizer_PowerCfg_Mutation");
                semOwned = crossProcessSem.WaitOne(timeout);
                if (!semOwned)
                {
                    crossProcessSem.Dispose();
                    schemeLease.Dispose();
                    return null;
                }
            }
            catch
            {
                crossProcessSem?.Dispose();
                crossProcessSem = null;
            }

            return new PowerMutationCompositeLease(schemeLease, null, crossProcessSem);
        }

        private sealed class PowerMutationCompositeLease : IDisposable
        {
            private readonly TargetExecutionLease _schemeLease;
            private readonly TargetExecutionLease? _targetLease;
            private Semaphore? _sem;

            internal PowerMutationCompositeLease(
                TargetExecutionLease schemeLease,
                TargetExecutionLease? targetLease,
                Semaphore? sem)
            {
                _schemeLease = schemeLease;
                _targetLease = targetLease;
                _sem = sem;
            }

            public void Dispose()
            {
                var sem = Interlocked.Exchange(ref _sem, null);
                if (sem != null)
                {
                    try { sem.Release(); } catch { }
                    try { sem.Dispose(); } catch { }
                }
                _targetLease?.Dispose();
                _schemeLease.Dispose();
            }
        }

        public sealed class TargetExecutionLease : IDisposable
        {
            private SemaphoreSlim? _sem;

            internal TargetExecutionLease(SemaphoreSlim sem) => _sem = sem;

            public void Dispose()
            {
                var sem = Interlocked.Exchange(ref _sem, null);
                if (sem != null)
                {
                    try { sem.Release(); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Single Session-0-aware HKCU registry helper shared across engines and verification/rollback paths.
    /// Never falls back to HKU\.DEFAULT when running as LocalSystem.
    /// </summary>
    public static class Session0RegistryHelper
    {
        /// <summary>
        /// Session-0-aware create/open of an interactive-user HKCU subkey (HKU\&lt;active SID&gt; when running as SYSTEM).
        /// Fails closed (returns null) when no interactive user is available instead of writing to the SYSTEM profile.
        /// </summary>
        public static RegistryKey? CreateCurrentUserSubKey(string subKeyPath, out string failureReason)
        {
            failureReason = string.Empty;
            var probe = UniversalDeviceEligibilityProbe.Current;
            try
            {
                if (probe.IsRunningAsSystem())
                {
                    string? activeSid = probe.ResolveActiveUserSid(out string unavailReason);
                    if (string.IsNullOrWhiteSpace(activeSid))
                    {
                        failureReason = string.IsNullOrWhiteSpace(unavailReason)
                            ? "No active interactive user session SID available in Session 0 for HKCU access."
                            : unavailReason;
                        return null;
                    }
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    return usersBase.CreateSubKey($"{activeSid}\\{subKeyPath}", true);
                }

                using var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                return cuBase.CreateSubKey(subKeyPath, true);
            }
            catch (Exception ex)
            {
                failureReason = $"Failed creating HKCU\\{subKeyPath} (0x{ex.HResult:X8}): {ex.Message}";
                return null;
            }
        }

        public static RegistryKey? OpenCurrentUserSubKey(string subKeyPath, bool writable, out string resolvedSid, out string failureReason)
        {
            resolvedSid = string.Empty;
            failureReason = string.Empty;
            var probe = UniversalDeviceEligibilityProbe.Current;

            if (probe.IsRunningAsSystem())
            {
                string? activeSid = probe.ResolveActiveUserSid(out string unavailReason);
                if (string.IsNullOrWhiteSpace(activeSid))
                {
                    failureReason = string.IsNullOrWhiteSpace(unavailReason)
                        ? "No active interactive user session SID available in Session 0 for HKCU access."
                        : unavailReason;
                    return null;
                }

                resolvedSid = activeSid;
                try
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    return usersBase.OpenSubKey($"{activeSid}\\{subKeyPath}", writable);
                }
                catch (Exception ex)
                {
                    failureReason = $"Failed opening HKU\\{activeSid}\\{subKeyPath} (0x{ex.HResult:X8}): {ex.Message}";
                    return null;
                }
            }

            try
            {
                resolvedSid = probe.ResolveActiveUserSid(out _) ?? string.Empty;
                using var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                return cuBase.OpenSubKey(subKeyPath, writable);
            }
            catch (Exception ex)
            {
                failureReason = $"Failed opening HKCU\\{subKeyPath} (0x{ex.HResult:X8}): {ex.Message}";
                return null;
            }
        }

        public static RegistryKey? CreateCurrentUserSubKey(string subKeyPath, out string resolvedSid, out string failureReason)
        {
            resolvedSid = string.Empty;
            failureReason = string.Empty;
            var probe = UniversalDeviceEligibilityProbe.Current;

            if (probe.IsRunningAsSystem())
            {
                string? activeSid = probe.ResolveActiveUserSid(out string unavailReason);
                if (string.IsNullOrWhiteSpace(activeSid))
                {
                    failureReason = string.IsNullOrWhiteSpace(unavailReason)
                        ? "No active interactive user session SID available in Session 0 for HKCU write."
                        : unavailReason;
                    return null;
                }

                resolvedSid = activeSid;
                try
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    return usersBase.CreateSubKey($"{activeSid}\\{subKeyPath}", true);
                }
                catch (Exception ex)
                {
                    failureReason = $"Failed creating HKU\\{activeSid}\\{subKeyPath} (0x{ex.HResult:X8}): {ex.Message}";
                    return null;
                }
            }

            try
            {
                resolvedSid = probe.ResolveActiveUserSid(out _) ?? string.Empty;
                using var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                return cuBase.CreateSubKey(subKeyPath, true);
            }
            catch (Exception ex)
            {
                failureReason = $"Failed creating HKCU\\{subKeyPath} (0x{ex.HResult:X8}): {ex.Message}";
                return null;
            }
        }

        public static string CaptureExecutionIdentity()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using var id = WindowsIdentity.GetCurrent();
                    if (!string.IsNullOrWhiteSpace(id.Name)) return id.Name;
                }
            }
            catch { }

            var ctx = UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext();
            return ctx.IsRunningAsSystem ? @"NT AUTHORITY\SYSTEM" : Environment.UserName;
        }
    }

    public static class ExecutionDiagnosticFormatter
    {
        public static string ExtractNativeErrorCode(string? text, Exception? ex = null)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                var match = System.Text.RegularExpressions.Regex.Match(text, @"0x[0-9A-Fa-f]{8}");
                if (match.Success) return "0x" + match.Value.Substring(2).ToUpperInvariant();
            }
            if (ex != null && ex.HResult != 0)
            {
                return $"0x{ex.HResult:X8}";
            }
            return string.Empty;
        }

        public static CanonicalOperationExecutionRecord BuildRecord(
            string operationId,
            string engine,
            int passNumber,
            string canonicalTarget,
            string exactResource,
            string requiredPermissions,
            string eligibilityState,
            string eligibilityReason,
            string preState,
            string executionMethod,
            string postState,
            bool readbackVerified,
            string readbackDetail,
            string nativeErrorCode,
            string errorMessage,
            string finalState,
            long durationMs,
            bool requiresReboot = false,
            bool runtimeBehaviorActive = false,
            bool rollbackAttempted = false,
            bool rollbackVerified = false,
            string rollbackMessage = "")
        {
            var probe = UniversalDeviceEligibilityProbe.Current;
            var dev = probe.CaptureDeviceContext();
            string authOwner = GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canonicalTarget);
            if (string.IsNullOrWhiteSpace(authOwner)) authOwner = engine;

            return new CanonicalOperationExecutionRecord
            {
                OperationId = operationId,
                Engine = engine,
                PassNumber = passNumber,
                AuthoritativeOwner = authOwner,
                CanonicalTarget = canonicalTarget,
                ExactResource = exactResource,
                RequiredPermissions = requiredPermissions,
                EligibilityState = eligibilityState,
                EligibilityReason = eligibilityReason,
                PreExecutionState = preState,
                ExecutionMethod = executionMethod,
                NativeErrorCode = !string.IsNullOrWhiteSpace(nativeErrorCode)
                    ? nativeErrorCode
                    : ExtractNativeErrorCode(errorMessage),
                ErrorMessage = errorMessage,
                PostExecutionState = postState,
                ReadbackVerified = readbackVerified,
                ReadbackDetail = readbackDetail,
                RequiresReboot = requiresReboot,
                RuntimeBehaviorActive = runtimeBehaviorActive,
                RollbackAttempted = rollbackAttempted,
                RollbackVerified = rollbackVerified,
                RollbackMessage = rollbackMessage,
                ExecutionIdentity = Session0RegistryHelper.CaptureExecutionIdentity(),
                TargetSid = probe.ResolveActiveUserSid(out _) ?? string.Empty,
                OsBuild = dev.BuildNumber > 0 ? $"{dev.OsName} (Build {dev.BuildNumber})" : Environment.OSVersion.VersionString,
                HardwareContext = $"{Environment.ProcessorCount} LPs · {dev.Architecture}",
                DurationMs = durationMs,
                FinalState = finalState,
                TimestampUtc = DateTime.UtcNow
            };
        }
    }
}
