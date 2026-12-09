#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BiosOptimizer.Core.Implementations.Automation;

public static class AutoOptimizeTaskIds
{
    public const string TempWindows = "temp-windows";
    public const string TempUser = "temp-user";
    public const string TempCrash = "temp-crash";
    public const string MemStandby = "mem-standby";
    public const string BrowserChrome = "browser-chrome";
    public const string BrowserEdge = "browser-edge";
    public const string BrowserFirefox = "browser-firefox";
    public const string RecycleBin = "recycle-bin";
    public const string SysShader = "sys-shader";
    public const string SysDns = "sys-dns";

    public static readonly IReadOnlyList<string> All = new[]
    {
        TempWindows, TempUser, TempCrash, MemStandby,
        BrowserChrome, BrowserEdge, BrowserFirefox,
        RecycleBin, SysShader, SysDns
    };

    public static readonly IReadOnlyList<string> Recommended = new[]
    {
        TempWindows, TempUser, TempCrash, MemStandby,
        BrowserChrome, BrowserEdge, BrowserFirefox,
        SysShader, SysDns
    };
}

public sealed class AutoOptimizeConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("tasks")]
    public List<string> Tasks { get; set; } = new(AutoOptimizeTaskIds.Recommended);

    [JsonPropertyName("intervalMin")]
    public int IntervalMin { get; set; } = 30;

    [JsonPropertyName("runOnLaunch")]
    public bool RunOnLaunch { get; set; }

    [JsonPropertyName("closeBehavior")]
    public string CloseBehavior { get; set; } = "stop"; // stop | exit-run | background

    [JsonPropertyName("runOnWindowsStartup")]
    public bool RunOnWindowsStartup { get; set; }

    [JsonPropertyName("startupPolicy")]
    public string StartupPolicy { get; set; } = "after-delay"; // after-delay | next-interval

    [JsonPropertyName("overlap")]
    public string Overlap { get; set; } = "skip"; // skip | queue

    [JsonPropertyName("safeOnly")]
    public bool SafeOnly { get; set; } = true;

    [JsonPropertyName("skipRecentTemp")]
    public bool SkipRecentTemp { get; set; } = true;

    [JsonPropertyName("recycleConfirm")]
    public bool RecycleConfirm { get; set; } = true;

    [JsonPropertyName("profile")]
    public string Profile { get; set; } = "Balanced"; // Balanced | Light | Thorough
}

public sealed class AutoTaskScanInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("estimatedBytes")]
    public long EstimatedBytes { get; set; }

    [JsonPropertyName("fileCount")]
    public int FileCount { get; set; }

    [JsonPropertyName("browserRunning")]
    public bool BrowserRunning { get; set; }

    [JsonPropertyName("installed")]
    public bool Installed { get; set; } = true;

    [JsonPropertyName("statusNote")]
    public string StatusNote { get; set; } = string.Empty;
}

public sealed class AutoTaskExecutionDetail
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("outcome")]
    public string Outcome { get; set; } = "Completed"; // Completed | Skipped | Cancelled | Failed

    [JsonPropertyName("status")]
    public string Status { get; set; } = "OPTIMIZED"; // OPTIMIZED | ALREADY_OPTIMAL | NO_CHANGE_REQUIRED | SKIPPED | FAILED | REQUIRES_ADMIN | UNAVAILABLE

    [JsonPropertyName("discovered")]
    public bool Discovered { get; set; }

    [JsonPropertyName("eligible")]
    public bool Eligible { get; set; }

    [JsonPropertyName("started")]
    public bool Started { get; set; }

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }

    [JsonPropertyName("changesApplied")]
    public bool ChangesApplied { get; set; }

    [JsonPropertyName("reclaimedBytes")]
    public long ReclaimedBytes { get; set; }

    [JsonPropertyName("bytesReclaimed")]
    public long BytesReclaimed => ReclaimedBytes;

    [JsonPropertyName("filesDeleted")]
    public int FilesDeleted { get; set; }

    [JsonPropertyName("itemsProcessed")]
    public int ItemsProcessed { get; set; }

    [JsonPropertyName("itemsSkipped")]
    public int ItemsSkipped { get; set; }

    [JsonPropertyName("beforeState")]
    public string BeforeState { get; set; } = string.Empty;

    [JsonPropertyName("afterState")]
    public string AfterState { get; set; } = string.Empty;

    [JsonPropertyName("readbackVerified")]
    public bool ReadbackVerified { get; set; }

    [JsonPropertyName("result")]
    public string Result { get; set; } = string.Empty;

    [JsonPropertyName("failureReason")]
    public string? FailureReason { get; set; }

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("verified")]
    public bool Verified { get; set; } = true;

    [JsonPropertyName("alreadyOptimized")]
    public bool AlreadyOptimized { get; set; }

    [JsonPropertyName("blocked")]
    public bool Blocked { get; set; }
}

public sealed class AutoOptimizeHistoryEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("timestampUtc")]
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "Manual"; // Schedule | Manual | App launch | App exit | Windows startup

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Completed"; // Completed | Partial | Skipped | Cancelled

    [JsonPropertyName("planned")]
    public int Planned { get; set; }

    [JsonPropertyName("executed")]
    public int Executed { get; set; }

    [JsonPropertyName("verified")]
    public int Verified { get; set; }

    [JsonPropertyName("alreadyOptimized")]
    public int AlreadyOptimized { get; set; }

    [JsonPropertyName("completed")]
    public int Completed { get; set; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; set; }

    [JsonPropertyName("blocked")]
    public int Blocked { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("cancelled")]
    public int Cancelled { get; set; }

    [JsonPropertyName("totalReclaimedBytes")]
    public long TotalReclaimedBytes { get; set; }

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("tasks")]
    public List<AutoTaskExecutionDetail> Tasks { get; set; } = new();
}

public sealed class AutoOptimizeActiveRunItem
{
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = "Pending"; // Pending | Running | Completed | Skipped | Failed | Cancelled

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("reclaimedBytes")]
    public long ReclaimedBytes { get; set; }

    [JsonPropertyName("filesDeleted")]
    public int FilesDeleted { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

public sealed class AutoOptimizeActiveRunState
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "Manual";

    [JsonPropertyName("startedAtUtc")]
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("completedTasks")]
    public int CompletedTasks { get; set; }

    [JsonPropertyName("totalTasks")]
    public int TotalTasks { get; set; }

    [JsonPropertyName("currentTaskId")]
    public string? CurrentTaskId { get; set; }

    [JsonPropertyName("currentTaskName")]
    public string? CurrentTaskName { get; set; }

    [JsonPropertyName("items")]
    public List<AutoOptimizeActiveRunItem> Items { get; set; } = new();
}

public sealed class AutoOptimizeRuntimeState
{
    [JsonPropertyName("nextRunUtc")]
    public DateTime? NextRunUtc { get; set; }

    [JsonPropertyName("suspendedByClose")]
    public bool SuspendedByClose { get; set; }

    [JsonPropertyName("appOpen")]
    public bool AppOpen { get; set; }

    [JsonPropertyName("lastBootUtc")]
    public DateTime? LastBootUtc { get; set; }

    [JsonPropertyName("lastStartupRunBootUtc")]
    public DateTime? LastStartupRunBootUtc { get; set; }

    [JsonPropertyName("schedulerOwner")]
    public string SchedulerOwner { get; set; } = "Stopped";

    [JsonPropertyName("schedulerActive")]
    public bool SchedulerActive { get; set; }

    [JsonPropertyName("schedulerHeartbeatUtc")]
    public DateTime? SchedulerHeartbeatUtc { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("configVersion")]
    public long ConfigVersion { get; set; }
}

public sealed class AutoOptimizeStateSnapshot
{
    [JsonPropertyName("config")]
    public AutoOptimizeConfig Config { get; set; } = new();

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Disabled"; // Running | Enabled | Paused | Disabled | Suspended

    [JsonPropertyName("isRunning")]
    public bool IsRunning { get; set; }

    [JsonPropertyName("queued")]
    public bool Queued { get; set; }

    [JsonPropertyName("schedulerActive")]
    public bool SchedulerActive { get; set; }

    [JsonPropertyName("schedulerOwner")]
    public string SchedulerOwner { get; set; } = "Stopped";

    [JsonPropertyName("schedulerHeartbeatUtc")]
    public DateTime? SchedulerHeartbeatUtc { get; set; }

    [JsonPropertyName("suspendedByClose")]
    public bool SuspendedByClose { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("configVersion")]
    public long ConfigVersion { get; set; }

    [JsonPropertyName("nextRunUtc")]
    public DateTime? NextRunUtc { get; set; }

    [JsonPropertyName("lastRunUtc")]
    public DateTime? LastRunUtc { get; set; }

    [JsonPropertyName("lastScheduledRun")]
    public AutoOptimizeHistoryEntry? LastScheduledRun { get; set; }

    [JsonPropertyName("lastManualRun")]
    public AutoOptimizeHistoryEntry? LastManualRun { get; set; }

    [JsonPropertyName("activeRun")]
    public AutoOptimizeActiveRunState? ActiveRun { get; set; }

    [JsonPropertyName("history")]
    public List<AutoOptimizeHistoryEntry> History { get; set; } = new();

    [JsonPropertyName("unavailableFeatures")]
    public List<string> UnavailableFeatures { get; set; } = new();
}
