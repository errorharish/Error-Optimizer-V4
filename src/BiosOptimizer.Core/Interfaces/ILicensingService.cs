#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Interfaces
{
    /// <summary>
    /// Centralized licensing and session lifecycle service backed by PWF Auth.
    /// Single authoritative owner for activation, HWID binding validation, self-service HWID reset,
    /// heartbeat monitoring, add-on entitlement checks, and DPAPI key persistence.
    /// </summary>
    public interface ILicensingService : IDisposable
    {
        LicenseStateSnapshot CurrentState { get; }

        event EventHandler<LicenseStateSnapshot>? StateChanged;

        Task<LicenseOperationResult> InitializeAsync(CancellationToken ct = default);

        Task<LicenseOperationResult> ActivateAsync(string licenseKey, bool rememberKey = true, CancellationToken ct = default);

        Task<LicenseOperationResult> ResetDeviceAsync(string licenseKey, string? reason = null, bool confirmed = true, CancellationToken ct = default);

        bool HasEntitlement(string entitlementCode);

        Task<LicenseOperationResult> DeactivateLocalAsync(CancellationToken ct = default);

        Task<LicenseOperationResult> RefreshEcosystemAsync(CancellationToken ct = default);

        Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default);

        Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default);

        Task<PwfUpdateCheckOutcome> CheckForAppUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default);

        bool TryGetUpdateDownloadAuth(Uri requestUri, bool allowNonHttpsInTests, out PwfUpdateDownloadAuth? auth)
        {
            auth = null;
            return false;
        }
    }
}
