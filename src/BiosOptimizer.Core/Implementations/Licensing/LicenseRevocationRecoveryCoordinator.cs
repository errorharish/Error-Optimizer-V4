#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.V4.AIProcessKiller;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Licensing;

public sealed class LicenseRevocationRecoveryReport
{
    [JsonPropertyName("state")]
    public string State { get; set; } = "Idle"; // Idle | InProgress | Completed | Partial | Failed

    [JsonPropertyName("authorizationLocked")]
    public bool AuthorizationLocked { get; set; }

    [JsonPropertyName("revocationEventId")]
    public string? RevocationEventId { get; set; }

    [JsonPropertyName("triggerStatus")]
    public string? TriggerStatus { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTime? StartedAtUtc { get; set; }

    [JsonPropertyName("completedAtUtc")]
    public DateTime? CompletedAtUtc { get; set; }

    [JsonPropertyName("enginesStopped")]
    public List<string> EnginesStopped { get; set; } = new();

    [JsonPropertyName("restoredItems")]
    public List<string> RestoredItems { get; set; } = new();

    [JsonPropertyName("skippedItems")]
    public List<string> SkippedItems { get; set; } = new();

    [JsonPropertyName("failedItems")]
    public List<string> FailedItems { get; set; } = new();

    [JsonPropertyName("nonReversibleItems")]
    public List<string> NonReversibleItems { get; set; } = new();

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }
}

public sealed class RevocationRollbackOutcome
{
    public List<string> RestoredItems { get; init; } = new();
    public List<string> SkippedItems { get; init; } = new();
    public List<string> FailedItems { get; init; } = new();
    public List<string> NonReversibleItems { get; init; } = new();
}

/// <summary>
/// Coordinates backend-authoritative license expiry/revocation enforcement:
/// locks optimization authorization, safely stops Auto Optimize and AI engines,
/// executes idempotent original-state rollback via existing backup/recovery systems,
/// persists recovery state for crash/reboot resumption, and unlocks cleanly on renewal.
/// </summary>
public sealed class LicenseRevocationRecoveryCoordinator
{
    private static readonly Lazy<LicenseRevocationRecoveryCoordinator> _instance = new(() => new LicenseRevocationRecoveryCoordinator());
    public static LicenseRevocationRecoveryCoordinator Instance => _instance.Value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _fileLock = new();
    private readonly string _statePath;
    private readonly Func<CancellationToken, Task<List<string>>> _stopEnginesAsync;
    private readonly Func<CancellationToken, Task<RevocationRollbackOutcome>> _restoreBackupsAsync;
    private volatile bool _authorizationLocked;

    public bool IsAuthorizationLocked => _authorizationLocked;
    public string StateFilePath => _statePath;

    private LicenseRevocationRecoveryCoordinator()
        : this(
            ResolveDefaultStatePath(),
            DefaultStopEnginesAsync,
            DefaultRestoreBackupsAsync)
    {
    }

    internal LicenseRevocationRecoveryCoordinator(
        string statePath,
        Func<CancellationToken, Task<List<string>>> stopEnginesAsync,
        Func<CancellationToken, Task<RevocationRollbackOutcome>> restoreBackupsAsync)
    {
        _statePath = statePath ?? throw new ArgumentNullException(nameof(statePath));
        _stopEnginesAsync = stopEnginesAsync ?? throw new ArgumentNullException(nameof(stopEnginesAsync));
        _restoreBackupsAsync = restoreBackupsAsync ?? throw new ArgumentNullException(nameof(restoreBackupsAsync));
        _authorizationLocked = LoadReport().AuthorizationLocked;
    }

    public static string ResolveDefaultStatePath()
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
            programData = Path.Combine(AppContext.BaseDirectory, "data");
        return Path.Combine(programData, "ErrorOptimizer", "license-revocation-recovery.json");
    }

    /// <summary>
    /// Returns true ONLY for authoritative license expiration/revocation/invalidity states.
    /// Transient network errors, unactivated boot states, and maintenance windows never trigger rollback.
    /// </summary>
    public static bool IsRevocationOrExpiryStatus(LicenseActivationStatus status) => status is
        LicenseActivationStatus.Expired or
        LicenseActivationStatus.InvalidKey or
        LicenseActivationStatus.Banned or
        LicenseActivationStatus.Paused or
        LicenseActivationStatus.HwidMismatch or
        LicenseActivationStatus.SessionTerminated or
        LicenseActivationStatus.SecurityVerificationFailed or
        LicenseActivationStatus.AccessRestricted;

    public LicenseRevocationRecoveryReport LoadReport()
    {
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(_statePath))
                    return new LicenseRevocationRecoveryReport();
                string json = File.ReadAllText(_statePath);
                if (string.IsNullOrWhiteSpace(json))
                    return new LicenseRevocationRecoveryReport();
                return JsonSerializer.Deserialize<LicenseRevocationRecoveryReport>(json, JsonOptions)
                       ?? new LicenseRevocationRecoveryReport();
            }
            catch
            {
                return new LicenseRevocationRecoveryReport();
            }
        }
    }

    private void SaveReport(LicenseRevocationRecoveryReport report)
    {
        lock (_fileLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                string tmp = _statePath + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(report, JsonOptions));
                File.Move(tmp, _statePath, overwrite: true);
            }
            catch { }
        }
    }

    /// <summary>
    /// Handles any backend license state transition idempotently and transactionally.
    /// </summary>
    public async Task<LicenseRevocationRecoveryReport> HandleLicenseStateChangedAsync(
        LicenseStateSnapshot? snapshot,
        CancellationToken ct = default)
    {
        if (snapshot == null)
            return LoadReport();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = LoadReport();

            // Renewal / Reactivation: clear authorization lock without blindly reapplying optimizations.
            if (snapshot.IsLicensed && snapshot.Status == LicenseActivationStatus.Active)
            {
                if (current.AuthorizationLocked || !string.Equals(current.State, "Idle", StringComparison.OrdinalIgnoreCase))
                {
                    current.AuthorizationLocked = false;
                    current.State = "Idle";
                    current.Reason = "License renewed/reactivated. Saved configuration preserved; no optimizations automatically reapplied.";
                    current.LastError = null;
                    SaveReport(current);
                    AuditLogManager.Write("Licensing", "RevocationUnlocked", "OK", current.Reason);
                }
                _authorizationLocked = false;
                return current;
            }

            // Never trigger destructive rollback on transient connectivity failure, validating, or unactivated boot.
            if (!IsRevocationOrExpiryStatus(snapshot.Status))
            {
                // If an earlier revocation rollback was interrupted (InProgress), keep authorization locked.
                _authorizationLocked = current.AuthorizationLocked;
                return current;
            }

            string triggerName = snapshot.Status.ToString();

            // Idempotency: do not duplicate rollback for the same completed/partial revocation state.
            if (current.AuthorizationLocked &&
                string.Equals(current.TriggerStatus, triggerName, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(current.State, "Completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(current.State, "Partial", StringComparison.OrdinalIgnoreCase)))
            {
                _authorizationLocked = true;
                return current;
            }

            // Lock immediately and persist InProgress before touching any engines or backups (crash-resumable).
            var report = new LicenseRevocationRecoveryReport
            {
                State = "InProgress",
                AuthorizationLocked = true,
                RevocationEventId = string.Equals(current.State, "InProgress", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(current.RevocationEventId)
                    ? current.RevocationEventId
                    : Guid.NewGuid().ToString("N"),
                TriggerStatus = triggerName,
                Reason = snapshot.FailureReason ?? $"License state transitioned to {triggerName}.",
                StartedAtUtc = string.Equals(current.State, "InProgress", StringComparison.OrdinalIgnoreCase) && current.StartedAtUtc.HasValue
                    ? current.StartedAtUtc
                    : DateTime.UtcNow
            };

            _authorizationLocked = true;
            SaveReport(report);
            AuditLogManager.Write("Licensing", "RevocationStarted", triggerName,
                $"Event={report.RevocationEventId}; Reason={report.Reason}");

            // Step 1: Safely stop Auto Optimization and AI optimization engines.
            try
            {
                var stopped = await _stopEnginesAsync(ct).ConfigureAwait(false);
                if (stopped != null)
                    report.EnginesStopped.AddRange(stopped);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report.FailedItems.Add($"EngineShutdown:{ex.Message}");
            }

            // Step 2: Safely restore ERROR OPTIMIZER-owned reversible changes from verified backups.
            try
            {
                var outcome = await _restoreBackupsAsync(ct).ConfigureAwait(false);
                if (outcome != null)
                {
                    report.RestoredItems.AddRange(outcome.RestoredItems);
                    report.SkippedItems.AddRange(outcome.SkippedItems);
                    report.FailedItems.AddRange(outcome.FailedItems);
                    report.NonReversibleItems.AddRange(outcome.NonReversibleItems);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report.FailedItems.Add($"Rollback:{ex.Message}");
                report.LastError = ex.Message;
            }

            report.CompletedAtUtc = DateTime.UtcNow;
            report.State = report.FailedItems.Count == 0 && report.NonReversibleItems.Count == 0
                ? "Completed"
                : (report.RestoredItems.Count > 0 || report.EnginesStopped.Count > 0)
                    ? "Partial"
                    : "Failed";

            SaveReport(report);
            AuditLogManager.Write("Licensing", "RevocationFinalized", report.State,
                $"Event={report.RevocationEventId}, EnginesStopped={report.EnginesStopped.Count}, Restored={report.RestoredItems.Count}, Skipped={report.SkippedItems.Count}, Failed={report.FailedItems.Count}, NonReversible={report.NonReversibleItems.Count}");

            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<List<string>> DefaultStopEnginesAsync(CancellationToken ct)
    {
        var stopped = new List<string>();

        try
        {
            AutoOptimizeEngine.Instance.CancelActiveRun();
            AutoOptimizeEngine.Instance.SetNextRunUtc(null);
            stopped.Add("AutoOptimize");
        }
        catch { }

        try
        {
            AIProcessKillerEngine.Instance.SetMasterPaused(true);
            AIProcessKillerEngine.Instance.StopMonitoring();
            stopped.Add("AI.ProcessKiller");
        }
        catch { }

        try
        {
            WorkloadOptimizationEngine.Instance.Stop();
            WorkloadOptimizationEngine.Instance.RollbackAllWorkloadSessions();
            stopped.Add("AI.Workload");
        }
        catch { }

        try
        {
            PowerPlanEngine.Instance.StopBackgroundEnforcement();
            if (await PowerPlanEngine.Instance.IsCurrentSchemeAiManagedAsync(ct).ConfigureAwait(false))
            {
                await PowerPlanEngine.Instance.RestorePreviousPowerPlanAsync(ct).ConfigureAwait(false);
            }
            stopped.Add("AI.PowerPlan");
        }
        catch { }

        return stopped;
    }

    private static async Task<RevocationRollbackOutcome> DefaultRestoreBackupsAsync(CancellationToken ct)
    {
        var outcome = new RevocationRollbackOutcome();
        try
        {
            var manager = new BackupManager();
            var res = await manager.RestoreFullSystemSnapshotAsync().ConfigureAwait(false);
            if (res.Success)
            {
                outcome.RestoredItems.Add(string.IsNullOrWhiteSpace(res.Message) ? "SystemSnapshotRestored" : res.Message);
            }
            else if (!string.IsNullOrWhiteSpace(res.Message) &&
                     (res.Message.Contains("No ", StringComparison.OrdinalIgnoreCase) ||
                      res.Message.Contains("none", StringComparison.OrdinalIgnoreCase) ||
                      res.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            {
                outcome.SkippedItems.Add(res.Message);
            }
            else
            {
                outcome.FailedItems.Add(string.IsNullOrWhiteSpace(res.Message) ? "SystemSnapshotRestoreFailed" : res.Message);
            }
        }
        catch (Exception ex)
        {
            outcome.FailedItems.Add(ex.Message);
        }

        return outcome;
    }
}
