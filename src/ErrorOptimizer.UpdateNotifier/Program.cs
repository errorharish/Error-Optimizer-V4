#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Updates;
using BiosOptimizer.Core.Implementations.Updates.Notifications;
using BiosOptimizer.Safety;

namespace ErrorOptimizer.UpdateNotifier;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args == null || args.Length == 0)
                return 0;

            if (Array.Exists(args, a => string.Equals(a, "--unregister", StringComparison.OrdinalIgnoreCase)))
            {
                bool taskRemoved = UpdateCheckScheduler.Unregister();
                UpdateNotificationRegistrar.UnregisterAllLoadedUserProfiles();
                return taskRemoved ? 0 : 1;
            }

            var integrityReport = ApplicationIntegrityGuard.VerifyCurrentProcessReleaseIntegrity();
            if (!integrityReport.IsIntegrityVerified)
            {
                return 1;
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--open", StringComparison.OrdinalIgnoreCase))
                {
                    string? rawUri = i + 1 < args.Length ? args[i + 1] : null;
                    return HandleProtocolActivation(rawUri);
                }

                if (args[i].StartsWith($"{UpdateNotificationProtocol.Scheme}://", StringComparison.OrdinalIgnoreCase))
                {
                    return HandleProtocolActivation(args[i]);
                }
            }

            if (Array.Exists(args, a => string.Equals(a, "--register", StringComparison.OrdinalIgnoreCase)))
            {
                bool idOk = UpdateNotificationRegistrar.EnsureRegistered(Environment.ProcessPath, forceRefresh: true);
                bool taskOk = UpdateCheckScheduler.EnsureRegistered(Environment.ProcessPath);
                return idOk || taskOk ? 0 : 1;
            }

            if (Array.Exists(args, a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
            {
                bool force = Array.Exists(args, a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));
                return RunBackgroundCheckAsync(force).GetAwaiter().GetResult();
            }

            return 0;
        }
        catch
        {
            return 1;
        }
    }

    internal static string GetOpenUpdatesPipeName(int sessionId) => $"ErrorOptimizerV4_OpenUpdates_s{sessionId}";

    private static async Task<int> RunBackgroundCheckAsync(bool forceCheck)
    {
        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
            return 0;

        var dispatcher = new WindowsToastDispatcher(Environment.ProcessPath);
        var engine = new UpdateNotificationEngine(dispatcher, preferredExePath: Environment.ProcessPath);
        UpdateNotificationCheckResult result = await engine.CheckAndNotifyAsync(
            forceCheck: forceCheck,
            acquireCrossProcessMutex: true,
            ensureRegistration: true).ConfigureAwait(false);

        return result.Status is "OfflineOrFailed" or "DeliveryFailed" ? 1 : 0;
    }

    private static int HandleProtocolActivation(string? rawUri)
    {
        if (!UpdateNotificationProtocol.TryParseOpenUpdatesUri(rawUri, out string version, out string channel))
            return 1;

        if (TrySignalRunningHostAsync(version, channel).GetAwaiter().GetResult())
            return 0;

        var (hostExe, _) = UpdateNotificationRegistrar.ResolveExecutablePair(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(hostExe) || !File.Exists(hostExe))
            return 1;

        var argBuilder = new StringBuilder("--eo-open-updates");
        if (!string.IsNullOrWhiteSpace(version) && UpdateNotificationProtocol.IsValidVersion(version))
            argBuilder.Append(" --eo-update-version=").Append(version);
        if (UpdateVersionHelper.IsValidChannel(channel))
            argBuilder.Append(" --eo-update-channel=").Append(UpdateVersionHelper.NormalizeChannel(channel));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = argBuilder.ToString(),
                WorkingDirectory = Path.GetDirectoryName(hostExe) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            };
            Process.Start(psi);
            return 0;
        }
        catch (Win32Exception wex) when (wex.NativeErrorCode == 1223) // User canceled UAC prompt cleanly
        {
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<bool> TrySignalRunningHostAsync(string version, string channel)
    {
        try
        {
            string pipeName = GetOpenUpdatesPipeName(Process.GetCurrentProcess().SessionId);
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);

            string payload = JsonSerializer.Serialize(new
            {
                action = "open-updates",
                version = UpdateNotificationProtocol.IsValidVersion(version) ? version : string.Empty,
                channel = UpdateVersionHelper.NormalizeChannel(channel)
            });

            byte[] reqBytes = Encoding.UTF8.GetBytes(payload + "\n");
            await client.WriteAsync(reqBytes, cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);

            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 128, leaveOpen: true);
            string? ack = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return string.Equals(ack?.Trim(), "OK", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
