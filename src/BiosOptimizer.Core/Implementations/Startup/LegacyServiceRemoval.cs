#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Startup
{
    /// <summary>SCM operations used to retire the obsolete background service.</summary>
    public interface ILegacyServiceControl
    {
        /// <summary>Registered binary path, or null when the service is not registered.</summary>
        string? GetImagePath(string serviceName);
        bool IsStopped(string serviceName);
        void RunSc(string arguments);
    }

    /// <summary>
    /// Stops and deletes the Windows Service registration shipped by earlier releases.
    /// Only touches registrations whose binary is this product's service executable.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class LegacyServiceRemoval
    {
        public static readonly string[] ServiceNames = { "BiosOptimizer.Service", "BiosOptimizerService" };
        private const string ServiceBinaryName = "BiosOptimizer.Service";

        public sealed record Result(
            bool SafeToHostBackend,
            IReadOnlyList<string> Removed,
            IReadOnlyList<string> Remaining,
            string Detail);

        public static Result EnsureRemoved(ILegacyServiceControl? control = null, int stopTimeoutMs = 15000)
        {
            control ??= new ScmControl();
            var removed = new List<string>();
            var remaining = new List<string>();
            bool safe = true;

            foreach (string name in ServiceNames)
            {
                string? image = control.GetImagePath(name);
                if (image == null || image.IndexOf(ServiceBinaryName, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                // Disarm restart-on-failure first so SCM cannot revive it mid-removal.
                control.RunSc($"failure \"{name}\" reset= 0 actions= \"\"");
                control.RunSc($"config \"{name}\" start= disabled");
                if (!control.IsStopped(name))
                    control.RunSc($"stop \"{name}\"");

                var wait = Stopwatch.StartNew();
                while (!control.IsStopped(name) && wait.ElapsedMilliseconds < stopTimeoutMs)
                    Thread.Sleep(200);

                if (!control.IsStopped(name))
                {
                    safe = false;
                    remaining.Add(name);
                    continue;
                }

                control.RunSc($"delete \"{name}\"");
                if (control.GetImagePath(name) == null) removed.Add(name);
                else remaining.Add(name); // stopped and disabled; SCM finishes deletion on reboot
            }

            string detail = removed.Count == 0 && remaining.Count == 0
                ? "No legacy service registration found."
                : $"removed=[{string.Join(",", removed)}] remaining=[{string.Join(",", remaining)}]" +
                  (safe ? "" : " The legacy background service is still running; restart Windows to finish migration.");
            return new Result(safe, removed, remaining, detail);
        }

        private sealed class ScmControl : ILegacyServiceControl
        {
            private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services\";

            public string? GetImagePath(string serviceName)
            {
                using var key = Registry.LocalMachine.OpenSubKey(ServicesKey + serviceName, false);
                if (key == null) return null;
                // A key already marked for deletion no longer represents a startable service.
                if (key.GetValue("DeleteFlag") is int flag && flag == 1) return null;
                return key.GetValue("ImagePath") as string;
            }

            public bool IsStopped(string serviceName)
            {
                string output = Run($"query \"{serviceName}\"", out int exitCode);
                return exitCode == 1060 || output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase);
            }

            public void RunSc(string arguments) => Run(arguments, out _);

            private static string Run(string arguments, out int exitCode)
            {
                exitCode = -1;
                try
                {
                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = System.IO.Path.Combine(Environment.SystemDirectory, "sc.exe"),
                        Arguments = arguments,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true
                    });
                    if (p == null) return "";
                    string output = p.StandardOutput.ReadToEnd();
                    if (p.WaitForExit(10000)) exitCode = p.ExitCode;
                    return output;
                }
                catch
                {
                    return "";
                }
            }
        }
    }
}
