#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;

namespace BiosOptimizer.Core.Implementations.Debloat
{
    public enum DebloatPackageCategory
    {
        Bloatware,
        OemTelemetry,
        ConsumerStoreApp,
        ProtectedSystemCore
    }

    public class DebloatPackageItem
    {
        public string PackageName { get; set; } = string.Empty;
        public string FullPackageName { get; set; } = string.Empty;
        public string PackageFamilyName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public DebloatPackageCategory Category { get; set; }
        public bool IsInstalled { get; set; }
        public bool IsProvisioned { get; set; }
        public bool IsProtectedByPolicy { get; set; }
        public bool IsEligible { get; set; }
        public bool RequiresAdminForProvisioned { get; set; }
        public string EligibilityStatus { get; set; } = string.Empty;
        public string TargetScope { get; set; } = string.Empty;
        public string ProtectionReason { get; set; } = string.Empty;
        public IReadOnlyList<string> RegisteredUserSids { get; set; } = Array.Empty<string>();
        public bool CanUninstallSafely => IsEligible && !IsProtectedByPolicy && Category != DebloatPackageCategory.ProtectedSystemCore;
        public string TargetState => IsInstalled ? (CanUninstallSafely ? "Removed" : "Protected") : "Removed";
    }

    public class DebloatExecutionResult
    {
        public bool Success { get; set; }
        public bool AlreadyOptimized { get; set; }
        public bool PendingReboot { get; set; }
        public string OperationId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int PackagesRemoved { get; set; }
        public int PackagesPendingReboot { get; set; }
        public int PackagesAlreadyAbsent { get; set; }
        public int PackagesExcluded { get; set; }
        public int PackagesFailed { get; set; }
        public bool PreservedUserDataVerified { get; set; } = true;
        public List<string> Details { get; set; } = new();
    }

    /// <summary>
    /// Legacy Debloater optimization executor removed pending the Adaptive Optimization Engine.
    /// Package status inspection for OneDrive remains read-only.
    /// </summary>
    public sealed class DebloatEngine
    {
        private static readonly Lazy<DebloatEngine> _instance = new(() => new DebloatEngine());
        public static DebloatEngine Instance => _instance.Value;

        private readonly DebloatPackageCoordinator _coordinator;

        public DebloatEngine(IBackupManager? backupManager = null)
            : this(backupManager, WindowsDebloatRuntimeHost.Instance)
        {
        }

        internal DebloatEngine(IBackupManager? backupManager, IDebloatRuntimeHost runtimeHost)
        {
            _coordinator = new DebloatPackageCoordinator(runtimeHost, backupManager ?? BackupManager.Instance);
        }

        public Task<List<DebloatPackageItem>> DiscoverInstalledPackagesAsync(CancellationToken ct = default) =>
            DiscoverInstalledPackagesAsync(explicitScope: null, ct);

        public Task<List<DebloatPackageItem>> DiscoverInstalledPackagesAsync(AppxRemovalScope? explicitScope, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var discovered = _coordinator.DiscoverPackages(explicitScope, ct);
                ApplyBlocklistAndWorkloadProtection(discovered);
                return discovered;
            }, ct);

        public (bool IsInstalled, string ExecutablePath, bool IsRunning, bool LocalFilesExist) QueryOneDriveStatus() =>
            _coordinator.QueryOneDriveStatus();

        public Task<DebloatExecutionResult> ExecuteSafeOneDriveRemovalAsync(CancellationToken ct = default) =>
            _coordinator.ExecuteSafeOneDriveRemovalAsync(ct);

        public Task<DebloatExecutionResult> ExecuteSafeXboxGameBarRemovalAsync(CancellationToken ct = default) =>
            _coordinator.ExecuteSafeXboxGameBarRemovalAsync(ct);

        public Task<DebloatExecutionResult> RemoveSelectedPackagesAsync(IEnumerable<string> packageNames, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var filtered = FilterAgainstBlocklist(packageNames, out int blockedCount);
                if (filtered.Count == 0 && blockedCount > 0)
                {
                    return new DebloatExecutionResult
                    {
                        Success = false,
                        OperationId = "debloat.selected",
                        PackagesExcluded = blockedCount,
                        Message = "All selected packages are protected by user blocklist.",
                        Details = new List<string> { "Blocked by user debloat-blocklist." }
                    };
                }
                var res = _coordinator.RemovePackages(filtered, ct);
                res.PackagesExcluded += blockedCount;
                return res;
            }, ct);

        public Task<DebloatExecutionResult> RemoveSelectedPackagesAsync(
            IEnumerable<string> packageNames,
            AppxRemovalScope explicitScope,
            CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var filtered = FilterAgainstBlocklist(packageNames, out int blockedCount);
                if (filtered.Count == 0 && blockedCount > 0)
                {
                    return new DebloatExecutionResult
                    {
                        Success = false,
                        OperationId = "debloat.selected",
                        PackagesExcluded = blockedCount,
                        Message = "All selected packages are protected by user blocklist.",
                        Details = new List<string> { "Blocked by user debloat-blocklist." }
                    };
                }
                var res = _coordinator.RemovePackages(filtered, explicitScope, ct);
                res.PackagesExcluded += blockedCount;
                return res;
            }, ct);

        private static void ApplyBlocklistAndWorkloadProtection(List<DebloatPackageItem> packages)
        {
            var blocked = new HashSet<string>(DebloatBlocklistStore.LoadBlockedIds(), StringComparer.OrdinalIgnoreCase);
            if (blocked.Count == 0) return;

            foreach (var p in packages)
            {
                if (blocked.Contains(p.PackageName) ||
                    blocked.Contains(p.FullPackageName) ||
                    blocked.Contains(p.PackageFamilyName))
                {
                    p.IsProtectedByPolicy = true;
                    p.IsEligible = false;
                    p.EligibilityStatus = "PROTECTED_BY_USER_BLOCKLIST";
                    p.ProtectionReason = "Protected by user exclusion blocklist.";
                }
            }
        }

        private static List<string> FilterAgainstBlocklist(IEnumerable<string>? packageNames, out int blockedCount)
        {
            var blocked = new HashSet<string>(DebloatBlocklistStore.LoadBlockedIds(), StringComparer.OrdinalIgnoreCase);
            var allowed = new List<string>();
            blockedCount = 0;
            foreach (string raw in packageNames ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (blocked.Contains(trimmed))
                {
                    blockedCount++;
                    continue;
                }
                allowed.Add(trimmed);
            }
            return allowed;
        }
    }
}
