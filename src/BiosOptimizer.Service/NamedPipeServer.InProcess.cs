using System;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service
{
    public partial class NamedPipeServer
    {
        /// <summary>
        /// In-process entry point to the request router. Applies the same payload limit,
        /// authorization policy and error contract as the former pipe client handler,
        /// using the application's own Windows token as the caller identity.
        /// </summary>
        internal async Task<IpcResponse> DispatchInProcessAsync(IpcMessage msg, Action<IpcResponse> progress, CancellationToken ct)
        {
            if (msg == null)
                return Fail("Malformed or null IPC message.");
            if (msg.Payload != null && msg.Payload.Length > 1048576)
                return Fail("Message rejected: payload exceeds 1MB limit.");

            bool authenticated = false;
            bool isAdmin = false;
            string caller = "UnauthenticatedCaller";
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                if (id.IsAuthenticated && !id.IsAnonymous && !id.IsGuest)
                {
                    caller = id.Name;
                    authenticated = true;
                    isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Caller identity evaluation failed; denying privileged operations fail-closed.");
            }

            if (!BiosOptimizer.IPC.Security.IpcAuthorizationPolicy.IsAuthorized(msg.Type, authenticated, isAdmin, out string denyReason))
            {
                _logger.LogWarning("Access Denied: Caller '{Client}' attempted action '{Type}': {Reason}", caller, msg.Type, denyReason);
                return Fail(denyReason);
            }

            try
            {
                return await RouteAsync(msg, progress, ct, isAdmin, authenticated).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Request '{Type}' failed.", msg.Type);
                return Fail("Internal error: " + ex.Message);
            }
        }
    }
}
