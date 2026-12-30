#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace BiosOptimizer.Service
{
    public partial class NamedPipeServer
    {
        private IpcResponse GetLicenseStatusImpl()
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                return Ok(JsonSerializer.Serialize(licensing.CurrentState));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> ActivateLicenseAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                LicenseActivationRequest? req = null;
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    req = JsonSerializer.Deserialize<LicenseActivationRequest>(payload, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }

                if (req != null && req.UseSavedKey && string.IsNullOrWhiteSpace(req.LicenseKey))
                {
                    LicenseOperationResult initResult = await licensing.InitializeAsync(ct).ConfigureAwait(false);
                    return Ok(JsonSerializer.Serialize(initResult));
                }

                if (req == null || string.IsNullOrWhiteSpace(req.LicenseKey))
                {
                    var emptyResult = await licensing.ActivateAsync(string.Empty, rememberKey: true, ct).ConfigureAwait(false);
                    return Ok(JsonSerializer.Serialize(emptyResult));
                }

                LicenseOperationResult result = await licensing.ActivateAsync(req.LicenseKey, req.RememberKey, ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (JsonException)
            {
                return Fail("Invalid license activation request payload.");
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        /// <summary>
        /// Pre-activation IPC operations permitted without an active PWF Auth session:
        /// licensing validation/activation and non-destructive bootstrap/health/update queries.
        /// All optimization scans, plans, mutations, rollbacks, cleanups, and background
        /// execution triggers fail closed until a valid active session is verified.
        /// </summary>
        public static bool IsLicensingExemptOperation(IpcMessageType type) => type is
            IpcMessageType.GetLicenseStatus or
            IpcMessageType.ActivateLicense or
            IpcMessageType.DeactivateLocalLicense or
            IpcMessageType.ResetLicenseDevice or
            IpcMessageType.RefreshPwfEcosystem or
            IpcMessageType.TrackPwfSocialClick or
            IpcMessageType.GetUpdateStatus or
            IpcMessageType.CheckForUpdates or
            IpcMessageType.DownloadUpdate or
            IpcMessageType.InstallUpdate or
            IpcMessageType.SkipUpdateVersion or
            IpcMessageType.SetUpdateChannel or
            IpcMessageType.GetVersion or
            IpcMessageType.GetDashboard or
            IpcMessageType.GetSystemInfo or
            IpcMessageType.GetHardwareInfo or
            IpcMessageType.GetCapabilities or
            IpcMessageType.GetUnifiedSettings or
            IpcMessageType.GetStartupRegistrationStatus or
            IpcMessageType.GetKernelTelemetry or
            IpcMessageType.SetTelemetrySubscriptionActive or
            IpcMessageType.ReportInteractiveSessionState;

        private static readonly IReadOnlyDictionary<IpcMessageType, string> DefaultOperationEntitlements =
            new Dictionary<IpcMessageType, string>();

        internal static string? GetRequiredEntitlementForOperation(
            IpcMessageType type,
            IReadOnlyDictionary<IpcMessageType, string>? overrides = null)
        {
            if (overrides != null && overrides.TryGetValue(type, out string? customCode) && !string.IsNullOrWhiteSpace(customCode))
                return customCode.Trim();

            return DefaultOperationEntitlements.TryGetValue(type, out string? mappedCode) && !string.IsNullOrWhiteSpace(mappedCode)
                ? mappedCode.Trim()
                : null;
        }

        private bool IsSessionActiveForMessage(IpcMessageType type, out string denyReason)
        {
            if (IsLicensingExemptOperation(type))
            {
                denyReason = string.Empty;
                return true;
            }

            var licensing = _services.GetService<ILicensingService>();
            if (licensing == null)
            {
                denyReason = "LICENSE_REQUIRED:Central licensing service is unavailable.";
                return false;
            }

            var snap = licensing.CurrentState;
            if (BiosOptimizer.Core.Implementations.Licensing.LicenseRevocationRecoveryCoordinator.Instance.IsAuthorizationLocked)
            {
                denyReason = $"LICENSE_REVOCATION_LOCKED:Authorization is locked during license revocation/recovery (blocked operation '{type}')";
                return false;
            }
            if (snap.IsLicensed && snap.Status == LicenseActivationStatus.Active)
            {
                denyReason = string.Empty;
                return true;
            }

            string baseReason = InProcessBackend.BuildLicenseDenyReason(snap);
            denyReason = $"{baseReason} (blocked operation '{type}')";
            return false;
        }

        private bool IsLicenseAuthorizedForMessage(IpcMessageType type, out string denyReason) =>
            IsLicenseAuthorizedForMessage(type, entitlementOverrides: null, out denyReason);

        internal bool IsLicenseAuthorizedForMessage(
            IpcMessageType type,
            IReadOnlyDictionary<IpcMessageType, string>? entitlementOverrides,
            out string denyReason)
        {
            if (!IsSessionActiveForMessage(type, out denyReason))
                return false;

            if (IsLicensingExemptOperation(type))
                return true;

            string? requiredEntitlement = GetRequiredEntitlementForOperation(type, entitlementOverrides);
            if (!string.IsNullOrWhiteSpace(requiredEntitlement))
                return IsEntitlementAuthorized(requiredEntitlement, out denyReason);

            denyReason = string.Empty;
            return true;
        }

        /// <summary>
        /// Server-side add-on entitlement gate for premium features configured with an explicit
        /// PWF Auth add-on code. Preserves all base V3/V4 features when <paramref name="requiredEntitlement"/> is empty.
        /// </summary>
        internal bool IsEntitlementAuthorized(string? requiredEntitlement, out string denyReason)
        {
            if (!IsSessionActiveForMessage(IpcMessageType.ExecuteOneClick, out denyReason))
                return false;

            if (string.IsNullOrWhiteSpace(requiredEntitlement))
                return true;

            var licensing = _services.GetService<ILicensingService>();
            if (licensing != null && licensing.HasEntitlement(requiredEntitlement))
                return true;

            denyReason = $"ENTITLEMENT_REQUIRED:{requiredEntitlement.Trim()}: Requires an active PWF Auth add-on entitlement.";
            return false;
        }

        private async Task<IpcResponse> DeactivateLocalLicenseAsync(CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                LicenseOperationResult result = await licensing.DeactivateLocalAsync(ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> ResetLicenseDeviceAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                LicenseDeviceResetRequest? req = null;
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    req = JsonSerializer.Deserialize<LicenseDeviceResetRequest>(payload, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }

                if (req == null)
                    return Fail("License device reset request payload is required.");

                LicenseOperationResult result = await licensing.ResetDeviceAsync(
                    req.LicenseKey,
                    req.Reason,
                    req.Confirmed,
                    ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (JsonException)
            {
                return Fail("Invalid license device reset request payload.");
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> RefreshPwfEcosystemAsync(CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                LicenseOperationResult result = await licensing.RefreshEcosystemAsync(ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> TrackPwfSocialClickAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                int linkId = 0;
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("linkId", out var idEl) && idEl.TryGetInt32(out int parsed))
                        linkId = parsed;
                }

                bool tracked = await licensing.TrackSocialClickAsync(linkId, ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(new { tracked, linkId }));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> FetchProtectedResourceMetadataAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var licensing = _services.GetService<ILicensingService>();
                if (licensing == null)
                    return Fail("Licensing service is not registered.");

                string resourceName = ReadStringPayload(payload, "resourceName") ?? string.Empty;
                PwfProtectedResourceInfo info = await licensing.FetchProtectedResourceMetadataAsync(resourceName, ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(info));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }
    }
}
