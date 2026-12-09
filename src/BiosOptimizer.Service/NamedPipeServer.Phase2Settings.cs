#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service;

public partial class NamedPipeServer
{
    private static readonly SemaphoreSlim _settingsWriteGate = new(1, 1);

    private IpcResponse GetUnifiedSettingsImpl()
    {
        try
        {
            var settings = UnifiedSettingsStore.LoadSafe();
            return Ok(JsonSerializer.Serialize(settings));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to load settings: {ex.Message}");
        }
    }

    private static (bool Installed, string StartMode, string? Error) InspectServiceStartType(string serviceName = "BiosOptimizer.Service")
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"qc \"{serviceName}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Unknown", "Failed to start sc.exe");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            if (proc.ExitCode != 0)
            {
                if (proc.ExitCode == 1060 || stdout.Contains("1060", StringComparison.OrdinalIgnoreCase))
                    return (false, "NotInstalled", null);
                return (false, "Unknown", string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
            }
            if (stdout.Contains("AUTO_START", StringComparison.OrdinalIgnoreCase))
                return (true, "Automatic", null);
            if (stdout.Contains("DEMAND_START", StringComparison.OrdinalIgnoreCase))
                return (true, "Manual", null);
            if (stdout.Contains("DISABLED", StringComparison.OrdinalIgnoreCase))
                return (true, "Disabled", null);
            return (true, "Unknown", null);
        }
        catch (Exception ex)
        {
            return (false, "Unknown", ex.Message);
        }
    }

    private static (bool Success, string StartMode, string? Error) ConfigureServiceStartType(bool autoStart, string serviceName = "BiosOptimizer.Service")
    {
        var current = InspectServiceStartType(serviceName);
        if (!current.Installed)
        {
            return (false, current.StartMode, current.Error ?? $"Windows service '{serviceName}' is not installed.");
        }

        string modeArg = autoStart ? "auto" : "demand";
        string expectedMode = autoStart ? "Automatic" : "Manual";
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"config \"{serviceName}\" start= {modeArg}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, current.StartMode, "Failed to invoke sc.exe");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            if (proc.ExitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
                return (false, current.StartMode, string.IsNullOrWhiteSpace(err) ? $"sc.exe exited with code {proc.ExitCode}" : err);
            }

            var readback = InspectServiceStartType(serviceName);
            if (!string.Equals(readback.StartMode, expectedMode, StringComparison.OrdinalIgnoreCase))
            {
                return (false, readback.StartMode, $"Service start mode verification mismatch: expected {expectedMode}, got {readback.StartMode}.");
            }

            return (true, readback.StartMode, null);
        }
        catch (Exception ex)
        {
            return (false, current.StartMode, ex.Message);
        }
    }

    private async Task<IpcResponse> SaveUnifiedSettingsAsync(string? payload, CancellationToken ct)
    {
        await _settingsWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail("Settings payload cannot be empty.");

            var prior = UnifiedSettingsStore.LoadSafe();
            using var doc = JsonDocument.Parse(payload);
            var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement);

            // Transactionally sync Windows logon startup when startup flags changed or startup is enabled
            if (saved.StartWithWindows != prior.StartWithWindows ||
                saved.StartMinimized != prior.StartMinimized ||
                saved.StartWithWindows)
            {
                var tx = WindowsStartupRegistrar.Instance.ConfigureStartupTransactional(
                    saved.StartWithWindows,
                    saved.StartMinimized,
                    saved.HostExecutablePath);
                if (!tx.Success)
                {
                    saved.StartWithWindows = prior.StartWithWindows;
                    saved.StartMinimized = prior.StartMinimized;
                    UnifiedSettingsStore.Save(saved);
                    return Fail(string.IsNullOrWhiteSpace(tx.ErrorMessage)
                        ? "Failed to verify Windows startup registration change."
                        : tx.ErrorMessage);
                }
                saved = UnifiedSettingsStore.LoadSafe();
            }

            // Configure Windows Service boot startup type (Automatic vs Manual) when requested
            if (saved.BackgroundServiceEnabled != prior.BackgroundServiceEnabled)
            {
                var svcRes = ConfigureServiceStartType(saved.BackgroundServiceEnabled);
                if (!svcRes.Success)
                {
                    saved.BackgroundServiceEnabled = prior.BackgroundServiceEnabled;
                    UnifiedSettingsStore.Save(saved);
                    return Fail(svcRes.Error ?? "Failed to update Windows background service startup type.");
                }
            }

            // Keep AutoOptimizeEngine enabled state synchronized with authoritative UnifiedSettings
            try
            {
                BiosOptimizer.Core.Implementations.Automation.AutoOptimizeEngine.Instance.SyncWithGlobalConfig(saved);
            }
            catch (Exception ex)
            {
                saved.AutoOptimizationEnabled = prior.AutoOptimizationEnabled;
                UnifiedSettingsStore.Save(saved);
                return Fail(ex.Message);
            }

            // Reconcile AI policies live immediately; revert any policy whose engine failed to activate/restore
            var reconcile = await AiPolicyReconciler
                .ReconcileAsync(saved, managePowerPlan: true, ct: ct)
                .ConfigureAwait(false);

            if (!reconcile.AllSucceeded)
            {
                if (!reconcile.PowerPlanOk)
                    saved.Policies.PowerPlan = prior.Policies.PowerPlan;
                if (!reconcile.WorkloadOk)
                    saved.Policies.Workload = prior.Policies.Workload;
                UnifiedSettingsStore.Save(saved);
                string errMsg = reconcile.Errors.Count > 0
                    ? string.Join("; ", reconcile.Errors)
                    : "One or more AI policy changes could not be applied.";
                AuditLogManager.Write("Settings", "SaveUnifiedSettings", "Failed", errMsg);
                return Fail(errMsg);
            }

            AuditLogManager.Write("Settings", "SaveUnifiedSettings", "OK",
                $"Saved unified settings (ai={saved.AiEnabled}, pk={saved.AiFeatures.ProcessKiller}, pp={saved.AiFeatures.PowerPlan}/{saved.Policies.PowerPlan}, wl={saved.AiFeatures.Workload}/{saved.Policies.Workload}, autoOpt={saved.AutoOptimizationEnabled}, startup={saved.StartWithWindows}, bgSvc={saved.BackgroundServiceEnabled}, retention={saved.LogRetentionDays}d).",
                detailedOnly: true);

            return Ok(JsonSerializer.Serialize(saved));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to save settings: {ex.Message}");
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    private async Task<IpcResponse> ResetUnifiedSettingsAsync(CancellationToken ct)
    {
        await _settingsWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var reset = UnifiedSettingsStore.ResetDefaults();
            BiosOptimizer.Core.Implementations.Automation.AutoOptimizeEngine.Instance.SyncWithGlobalConfig(reset);
            var tx = WindowsStartupRegistrar.Instance.ConfigureStartupTransactional(
                reset.StartWithWindows,
                reset.StartMinimized,
                reset.HostExecutablePath);
            if (!tx.Success)
            {
                return Fail(tx.ErrorMessage ?? "Failed to reset Windows startup registration.");
            }

            var svcCheck = InspectServiceStartType();
            if (svcCheck.Installed)
                ConfigureServiceStartType(reset.BackgroundServiceEnabled);

            var reconcile = await AiPolicyReconciler
                .ReconcileAsync(reset, managePowerPlan: true, ct: ct)
                .ConfigureAwait(false);
            if (!reconcile.AllSucceeded)
            {
                return Fail(string.Join("; ", reconcile.Errors));
            }

            var confirmed = UnifiedSettingsStore.LoadSafe();
            AuditLogManager.Write("Settings", "ResetUnifiedSettings", "OK", "Restored unified defaults and reconciled AI policies.");
            return Ok(JsonSerializer.Serialize(confirmed));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to reset settings: {ex.Message}");
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    private IpcResponse GetStartupRegistrationStatusImpl()
    {
        try
        {
            var info = WindowsStartupRegistrar.Instance.GetStartupInfo();
            string resolvedExe = WindowsStartupRegistrar.ResolveInstalledOrLocalExePath();
            var svc = InspectServiceStartType();
            return Ok(JsonSerializer.Serialize(new
            {
                entryName = info.EntryName,
                isEnabled = info.IsEnabled,
                status = info.Status.ToString(),
                displayStatus = info.DisplayStatus,
                detailMessage = info.DetailMessage,
                sourceKey = info.SourceKey,
                exePath = string.IsNullOrWhiteSpace(info.ExePath) ? resolvedExe : info.ExePath,
                arguments = info.Arguments,
                executableExists = !string.IsNullOrWhiteSpace(resolvedExe) && File.Exists(resolvedExe),
                serviceInstalled = svc.Installed,
                serviceStartMode = svc.StartMode
            }));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to inspect Windows startup status: {ex.Message}");
        }
    }

    private IpcResponse SetStartupRegistrationImpl(string? payload)
    {
        try
        {
            bool enable = ReadBoolPayload(payload, "enable", false);
            bool minimized = ReadBoolPayload(payload, "startMinimized", false);
            string? preferredExe = ReadStringPayload(payload, "exePath");

            var tx = WindowsStartupRegistrar.Instance.ConfigureStartupTransactional(enable, minimized, preferredExe);
            if (!tx.Success)
            {
                return Fail(string.IsNullOrWhiteSpace(tx.ErrorMessage)
                    ? "Failed to verify Windows startup registration change."
                    : tx.ErrorMessage);
            }

            return Ok(JsonSerializer.Serialize(new
            {
                success = tx.Success,
                isEnabled = tx.IsEnabled,
                status = tx.Info.Status.ToString(),
                displayStatus = tx.Info.DisplayStatus,
                detailMessage = tx.Info.DetailMessage,
                exePath = tx.ExePath
            }));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to configure Windows startup: {ex.Message}");
        }
    }

    private IpcResponse ExportAuditLogsImpl(string? payload)
    {
        try
        {
            int maxEntries = ReadIntPayload(payload, "maxEntries", 300);
            string? targetPath = ReadStringPayload(payload, "targetPath");
            var (text, count, exportedPath) = AuditLogManager.ExportLogs(maxEntries, targetPath);
            return Ok(JsonSerializer.Serialize(new
            {
                entryCount = count,
                exportedPath,
                text
            }));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to export audit logs: {ex.Message}");
        }
    }

    private IpcResponse PurgeExpiredLogsImpl(string? payload)
    {
        try
        {
            var settings = UnifiedSettingsStore.LoadSafe();
            int days = ReadIntPayload(payload, "retentionDays", settings.LogRetentionDays);
            int deleted = AuditLogManager.PurgeExpiredLogs(days);
            return Ok(JsonSerializer.Serialize(new
            {
                retentionDays = days,
                deletedFiles = deleted,
                backupsPreserved = true
            }));
        }
        catch (Exception ex)
        {
            return Fail($"Failed to purge expired logs: {ex.Message}");
        }
    }
}
