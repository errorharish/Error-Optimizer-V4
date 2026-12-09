#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace BiosOptimizer.Core.Implementations.Startup
{
    /// <summary>
    /// "Start with Windows" for the administrator-manifest desktop application. Windows blocks
    /// elevated programs launched from the Run key, so autostart uses a per-user logon task
    /// with highest privileges, which only an administrator can create.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class ElevatedLogonTask
    {
        public const string TaskName = "ERROR OPTIMIZER V4 Autostart";

        public sealed record TaskState(bool Exists, bool Enabled, string ExePath, string Arguments);

        /// <summary>Runs schtasks.exe and returns (exit code, standard output). Replaceable in tests.</summary>
        internal static Func<string, (int ExitCode, string Output)> Runner = RunSchtasks;

        /// <summary>
        /// An elevated auto-start target must not be replaceable by a non-administrator,
        /// so only executables under Program Files qualify.
        /// </summary>
        public static bool IsProtectedInstallPath(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            string full = Path.GetFullPath(exePath);
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string root = Environment.GetFolderPath(folder);
                if (!string.IsNullOrWhiteSpace(root) &&
                    full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static string BuildXml(string exePath, string arguments, string userSid) => $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Starts ERROR OPTIMIZER V4 at sign-in.</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(userSid)}</UserId></LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author""><UserId>{SecurityElement.Escape(userSid)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec><Command>{SecurityElement.Escape(exePath)}</Command><Arguments>{SecurityElement.Escape(arguments)}</Arguments></Exec>
  </Actions>
</Task>";

        public static bool Register(string exePath, string arguments)
        {
            if (!IsProtectedInstallPath(exePath)) return false;

            using var identity = WindowsIdentity.GetCurrent();
            string? sid = identity.User?.Value;
            if (sid == null) return false;

            // A random name in the caller's temp directory avoids a predictable file to swap.
            string xmlPath = Path.Combine(Path.GetTempPath(), $"eo-autostart-{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(xmlPath, BuildXml(exePath, arguments, sid), Encoding.Unicode);
                return Runner($"/create /tn \"{TaskName}\" /xml \"{xmlPath}\" /f").ExitCode == 0;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch { }
            }
        }

        public static bool Unregister()
        {
            if (!Query().Exists) return true;
            Runner($"/delete /tn \"{TaskName}\" /f");
            return !Query().Exists;
        }

        public static TaskState Query()
        {
            var (exitCode, output) = Runner($"/query /tn \"{TaskName}\" /xml");
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                return new TaskState(false, false, "", "");

            try
            {
                var root = XDocument.Parse(output.Trim()).Root!;
                XNamespace ns = root.Name.Namespace;
                var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
                bool enabled = !string.Equals(
                    root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value, "false", StringComparison.OrdinalIgnoreCase);
                return new TaskState(true, enabled,
                    exec?.Element(ns + "Command")?.Value ?? "",
                    exec?.Element(ns + "Arguments")?.Value ?? "");
            }
            catch
            {
                return new TaskState(true, false, "", "");
            }
        }

        private static (int, string) RunSchtasks(string arguments)
        {
            if (!arguments.StartsWith("/query", StringComparison.OrdinalIgnoreCase))
                BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("autostart logon task");

            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true
                });
                if (p == null) return (-1, "");
                string output = p.StandardOutput.ReadToEnd();
                return p.WaitForExit(15000) ? (p.ExitCode, output) : (-1, "");
            }
            catch
            {
                return (-1, "");
            }
        }
    }
}
