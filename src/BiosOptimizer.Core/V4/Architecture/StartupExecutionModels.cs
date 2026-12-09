#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Detailed verification counts for an individual engine during a startup/sign-in master workflow execution.
    /// Separately reports planned, executed, verified, already-optimized, skipped, blocked, and failed operations.
    /// </summary>
    public sealed class StartupEngineExecutionSummary
    {
        [JsonPropertyName("engineId")]
        public string EngineId { get; set; } = string.Empty;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        [JsonPropertyName("participated")]
        public bool Participated { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "DISABLED"; // SUCCEEDED | ALREADY_OPTIMIZED | PARTIAL | FAILED | DISABLED

        [JsonPropertyName("planned")]
        public int Planned { get; set; }

        [JsonPropertyName("executed")]
        public int Executed { get; set; }

        [JsonPropertyName("verified")]
        public int Verified { get; set; }

        [JsonPropertyName("alreadyOptimized")]
        public int AlreadyOptimized { get; set; }

        [JsonPropertyName("skipped")]
        public int Skipped { get; set; }

        [JsonPropertyName("blocked")]
        public int Blocked { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("details")]
        public List<string> Details { get; set; } = new();

        [JsonPropertyName("errors")]
        public List<string> Errors { get; set; } = new();

        [JsonPropertyName("canonicalTargets")]
        public List<string> CanonicalTargets { get; set; } = new();
    }

    /// <summary>
    /// Master startup/sign-in execution report persisted and exposed via IPC to verify that enabled
    /// AI Optimization and Auto Optimization master controls actually executed and verified their workflows.
    /// </summary>
    public sealed class StartupMasterExecutionReport
    {
        [JsonPropertyName("cycleKey")]
        public string CycleKey { get; set; } = string.Empty;

        [JsonPropertyName("bootTimeUtc")]
        public DateTime BootTimeUtc { get; set; }

        [JsonPropertyName("triggeredUtc")]
        public DateTime TriggeredUtc { get; set; }

        [JsonPropertyName("completedUtc")]
        public DateTime CompletedUtc { get; set; }

        [JsonPropertyName("triggerSource")]
        public string TriggerSource { get; set; } = string.Empty;

        [JsonPropertyName("aiMasterEnabled")]
        public bool AiMasterEnabled { get; set; }

        [JsonPropertyName("autoOptimizeMasterEnabled")]
        public bool AutoOptimizeMasterEnabled { get; set; }

        [JsonPropertyName("aiMasterStatus")]
        public string AiMasterStatus { get; set; } = "DISABLED"; // ACTIVE | DEGRADED | DISABLED

        [JsonPropertyName("autoMasterStatus")]
        public string AutoMasterStatus { get; set; } = "DISABLED"; // ACTIVE | DEGRADED | DISABLED

        [JsonPropertyName("startupGateOpen")]
        public bool StartupGateOpen { get; set; }

        [JsonPropertyName("overallStatus")]
        public string OverallStatus { get; set; } = "StandingBy"; // Succeeded | AlreadyOptimized | Partial | Failed | StandingBy

        [JsonPropertyName("totalPlanned")]
        public int TotalPlanned { get; set; }

        [JsonPropertyName("totalExecuted")]
        public int TotalExecuted { get; set; }

        [JsonPropertyName("totalVerified")]
        public int TotalVerified { get; set; }

        [JsonPropertyName("totalAlreadyOptimized")]
        public int TotalAlreadyOptimized { get; set; }

        [JsonPropertyName("totalSkipped")]
        public int TotalSkipped { get; set; }

        [JsonPropertyName("totalBlocked")]
        public int TotalBlocked { get; set; }

        [JsonPropertyName("totalFailed")]
        public int TotalFailed { get; set; }

        [JsonPropertyName("deduplicatedTargetSkips")]
        public int DeduplicatedTargetSkips { get; set; }

        [JsonPropertyName("executedCanonicalTargets")]
        public List<string> ExecutedCanonicalTargets { get; set; } = new();

        [JsonPropertyName("engines")]
        public Dictionary<string, StartupEngineExecutionSummary> Engines { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("notes")]
        public List<string> Notes { get; set; } = new();
    }
}
