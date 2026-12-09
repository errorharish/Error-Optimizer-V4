#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed record AdbCommandResult(
        bool Started,
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut,
        string ExecutablePath,
        string Arguments)
    {
        public bool Succeeded => Started && !TimedOut && ExitCode == 0;
        public string CombinedOutput => string.IsNullOrWhiteSpace(StdErr) ? StdOut : $"{StdOut}\n{StdErr}".Trim();
    }

    public interface IAdbCommandExecutor
    {
        Task<AdbCommandResult> RunAsync(
            string adbExecutablePath,
            string arguments,
            TimeSpan? timeout = null,
            CancellationToken ct = default);
    }

    /// <summary>
    /// Single authoritative ADB command runner with binary existence check, timeout enforcement,
    /// per-binary serialization (prevents ADB 1.0.36 `error: closed` socket storms),
    /// and strict stdout/stderr/exitCode capture.
    /// </summary>
    public sealed class AdbCommandExecutor : IAdbCommandExecutor
    {
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> BinaryLocks = new(StringComparer.OrdinalIgnoreCase);

        public async Task<AdbCommandResult> RunAsync(
            string adbExecutablePath,
            string arguments,
            TimeSpan? timeout = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbExecutablePath) || !File.Exists(adbExecutablePath))
            {
                return new AdbCommandResult(false, -1, string.Empty, "ADB executable not found on disk.", false, adbExecutablePath ?? string.Empty, arguments);
            }

            TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
            var gate = BinaryLocks.GetOrAdd(adbExecutablePath.Trim(), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = adbExecutablePath,
                        Arguments = arguments,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    }
                };

                if (!proc.Start())
                {
                    return new AdbCommandResult(false, -1, string.Empty, "Failed to start ADB process.", false, adbExecutablePath, arguments);
                }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(effectiveTimeout);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    string outPartial = stdoutTask.IsCompletedSuccessfully ? await stdoutTask.ConfigureAwait(false) : string.Empty;
                    string errPartial = stderrTask.IsCompletedSuccessfully ? await stderrTask.ConfigureAwait(false) : "ADB command timed out.";
                    return new AdbCommandResult(true, -1, outPartial, errPartial, TimedOut: true, adbExecutablePath, arguments);
                }

                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                return new AdbCommandResult(true, proc.ExitCode, stdout.Trim(), stderr.Trim(), false, adbExecutablePath, arguments);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new AdbCommandResult(false, -1, string.Empty, ex.Message, false, adbExecutablePath, arguments);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
