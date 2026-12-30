#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace BiosOptimizer.Core.Implementations.Updates.Notifications;

/// <summary>
/// Manages the independent, unelevated Windows Scheduled Task (<c>ERROR OPTIMIZER V4 Update Check</c>)
/// targeting <c>ErrorOptimizerUpdateNotifier.exe --check</c> in logged-in interactive user sessions.
/// Replaces the fragile old NLA-gated task with Logon + periodic TimeTrigger execution and
/// automatic recovery of missing, disabled, corrupted, or moved-EXE tasks.
/// </summary>
[SupportedOSPlatform("windows")]
public static class UpdateCheckScheduler
{
    public const string TaskName = "ERROR OPTIMIZER V4 Update Check";
    public const string NotifierExeName = "ErrorOptimizerUpdateNotifier.exe";
    public const string CheckArgument = "--check";
    private const string BuiltinUsersSid = "S-1-5-32-545";

    private static readonly string[] ObsoleteTaskNames =
    {
        "ErrorOptimizerUpdateCheck",
        "Error Optimizer Update Check",
        "ERROR OPTIMIZER V4 Notifier",
        @"\ErrorOptimizer\UpdateCheck"
    };

    public sealed record ScheduledTaskSnapshot(
        bool Exists,
        bool Enabled,
        string ExePath,
        string Arguments,
        bool MultiUserInteractive,
        string RunLevel = "",
        bool HasLogonTrigger = false,
        bool HasTimeTrigger = false,
        bool RequiresNetworkCondition = false);

    internal static Func<string, (int ExitCode, string Output)>? RunnerOverride;

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        if (RunnerOverride != null)
            return RunnerOverride(arguments);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return (-1, "Failed to start schtasks.exe.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-1, "schtasks.exe timed out.");
            }
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}".Trim();
            return (proc.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public static bool IsProtectedInstallPath(string exePath)
    {
        try
        {
            string full = Path.GetFullPath(exePath);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrWhiteSpace(pf) && full.StartsWith(Path.GetFullPath(pf), StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrWhiteSpace(pf86) && full.StartsWith(Path.GetFullPath(pf86), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveNotifierExePath(string? preferredExePath = null)
    {
        var (_, notifierExe) = UpdateNotificationRegistrar.ResolveExecutablePair(preferredExePath);
        return notifierExe;
    }

    public static string BuildTaskXml(string notifierExePath, string? targetUserSid = null)
    {
        string principalIdentity = !string.IsNullOrWhiteSpace(targetUserSid)
            ? $"<UserId>{SecurityElement.Escape(targetUserSid)}</UserId>"
            : $"<GroupId>{BuiltinUsersSid}</GroupId>";

        string triggerIdentity = !string.IsNullOrWhiteSpace(targetUserSid)
            ? $"<UserId>{SecurityElement.Escape(targetUserSid)}</UserId>"
            : string.Empty;

        // First TimeTrigger fires ~1 minute after registration/update so updates work immediately
        // without requiring sign-out or reboot, repeating every 4 hours thereafter.
        string startBoundaryUtc = DateTimeOffset.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ");

        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Checks PWF Auth official releases for ERROR OPTIMIZER V4 and delivers native Windows Toast notifications to signed-in interactive users without elevation prompts.</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT45S</Delay>
      {triggerIdentity}
      <Repetition>
        <Interval>PT4H</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </LogonTrigger>
    <TimeTrigger>
      <Enabled>true</Enabled>
      <StartBoundary>{startBoundaryUtc}</StartBoundary>
      <Repetition>
        <Interval>PT4H</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">{principalIdentity}<LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>true</Hidden>
    <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
    <Priority>6</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec><Command>{SecurityElement.Escape(notifierExePath)}</Command><Arguments>{CheckArgument}</Arguments></Exec>
  </Actions>
</Task>";
    }

    public static bool EnsureRegistered(string? preferredExePath = null, bool forceRepair = false)
    {
        CleanupObsoleteTasks();

        string notifierExePath = ResolveNotifierExePath(preferredExePath);
        if (string.IsNullOrWhiteSpace(notifierExePath) || !File.Exists(notifierExePath))
            return false;

        if (!forceRepair)
        {
            var existing = Query();
            if (IsHealthyTask(existing, notifierExePath))
                return true;
        }

        // For Program Files installs (Setup.exe / elevated), register multi-user interactive logon task (Builtin\Users).
        if (IsProtectedInstallPath(notifierExePath) && CreateFromXml(BuildTaskXml(notifierExePath, targetUserSid: null)))
            return true;

        // Per-user fallback (Standalone EXE in user folders or unelevated Standard User recovery).
        using var identity = WindowsIdentity.GetCurrent();
        string? sid = identity.User?.Value;
        return !string.IsNullOrWhiteSpace(sid) && CreateFromXml(BuildTaskXml(notifierExePath, sid));
    }

    public static bool IsHealthyTask(ScheduledTaskSnapshot existing, string expectedNotifierExe) =>
        existing.Exists &&
        existing.Enabled &&
        existing.HasLogonTrigger &&
        existing.HasTimeTrigger &&
        !existing.RequiresNetworkCondition &&
        string.Equals(existing.ExePath, expectedNotifierExe, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(existing.Arguments, CheckArgument, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrWhiteSpace(existing.RunLevel) ||
         string.Equals(existing.RunLevel, "LeastPrivilege", StringComparison.OrdinalIgnoreCase)) &&
        (!IsProtectedInstallPath(expectedNotifierExe) || existing.MultiUserInteractive);

    public static bool Unregister()
    {
        CleanupObsoleteTasks();
        if (!Query().Exists)
            return true;

        RunSchtasks($"/delete /tn \"{TaskName}\" /f");
        return !Query().Exists;
    }

    public static void CleanupObsoleteTasks()
    {
        foreach (string oldTask in ObsoleteTaskNames)
        {
            try
            {
                var (exit, _) = RunSchtasks($"/query /tn \"{oldTask}\"");
                if (exit == 0)
                    RunSchtasks($"/delete /tn \"{oldTask}\" /f");
            }
            catch { }
        }
    }

    public static ScheduledTaskSnapshot Query()
    {
        var (exitCode, output) = RunSchtasks($"/query /tn \"{TaskName}\" /xml");
        if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
            return new ScheduledTaskSnapshot(false, false, "", "", false);

        try
        {
            var root = XDocument.Parse(output.Trim()).Root!;
            XNamespace ns = root.Name.Namespace;
            var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
            var settings = root.Element(ns + "Settings");
            bool enabled = !string.Equals(settings?.Element(ns + "Enabled")?.Value, "false", StringComparison.OrdinalIgnoreCase);
            bool reqNet = string.Equals(settings?.Element(ns + "RunOnlyIfNetworkAvailable")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            var principal = root.Element(ns + "Principals")?.Element(ns + "Principal");
            string groupId = principal?.Element(ns + "GroupId")?.Value ?? "";
            string runLevel = principal?.Element(ns + "RunLevel")?.Value ?? "";
            var triggers = root.Element(ns + "Triggers");
            bool hasLogon = triggers?.Element(ns + "LogonTrigger") != null;
            bool hasTime = triggers?.Element(ns + "TimeTrigger") != null;

            return new ScheduledTaskSnapshot(
                true,
                enabled,
                exec?.Element(ns + "Command")?.Value ?? "",
                exec?.Element(ns + "Arguments")?.Value ?? "",
                string.Equals(groupId, BuiltinUsersSid, StringComparison.OrdinalIgnoreCase),
                runLevel,
                hasLogon,
                hasTime,
                reqNet);
        }
        catch
        {
            return new ScheduledTaskSnapshot(true, false, "", "", false);
        }
    }

    private static bool CreateFromXml(string xml)
    {
        string xmlPath = Path.Combine(Path.GetTempPath(), $"eo-updcheck-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            return RunSchtasks($"/create /tn \"{TaskName}\" /xml \"{xmlPath}\" /f").ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }
}
