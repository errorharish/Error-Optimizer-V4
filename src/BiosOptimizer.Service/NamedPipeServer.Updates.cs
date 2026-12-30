#nullable enable
using System;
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
        private IpcResponse GetUpdateStatusImpl()
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                return Ok(JsonSerializer.Serialize(updater.CurrentState));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> CheckForUpdatesAsync(CancellationToken ct)
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                UpdateOperationResult result = await updater.CheckForUpdatesAsync(ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> DownloadUpdateAsync(CancellationToken ct)
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                UpdateOperationResult result = await updater.DownloadUpdateAsync(ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> InstallUpdateAsync(CancellationToken ct)
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                UpdateOperationResult result = await updater.PrepareAndLaunchInstallerAsync(ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> SkipUpdateVersionAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                string version = ReadStringPayload(payload, "version") ?? string.Empty;
                UpdateOperationResult result = await updater.SkipVersionAsync(version, ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<IpcResponse> SetUpdateChannelAsync(string? payload, CancellationToken ct)
        {
            try
            {
                var updater = _services.GetService<IUpdateService>();
                if (updater == null)
                    return Fail("Update service is not registered.");

                string channel = ReadStringPayload(payload, "channel") ?? "stable";
                UpdateOperationResult result = await updater.SetChannelAsync(channel, ct).ConfigureAwait(false);
                return Ok(JsonSerializer.Serialize(result));
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }
    }
}
