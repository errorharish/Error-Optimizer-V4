#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.IPC.Contracts
{
    public sealed class WindowsSecurityComponentStatusDto
    {
        public string Id { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string OriginalState { get; set; } = string.Empty;
        public string CurrentState { get; set; } = string.Empty;
        public string TargetState { get; set; } = "Disabled";
        /// <summary>DISABLED, ALREADY_DISABLED, BLOCKED, UNSUPPORTED, FAILED, ACTIVE</summary>
        public string Status { get; set; } = "ACTIVE";
        public bool Verified { get; set; }
        public bool Supported { get; set; } = true;
        public bool BlockedByProtection { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string Mechanism { get; set; } = string.Empty;
    }

    public sealed class WindowsSecurityControlStatusDto
    {
        public bool IsSupported { get; set; } = true;
        public bool TamperProtectionActive { get; set; }
        public string TamperProtectionSource { get; set; } = string.Empty;
        public bool SecurityCenterUiPresent { get; set; }
        /// <summary>ACTIVE, PARTIAL, DISABLED, ALREADY_DISABLED, BLOCKED, RESTORED, UNSUPPORTED</summary>
        public string LiveStatus { get; set; } = "ACTIVE";
        public string State { get; set; } = "Active";
        public bool AllComponentsDisabled { get; set; }
        public int DisabledOrAlreadyCount { get; set; }
        public int BlockedCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int ActiveCount { get; set; }
        public string SummaryMessage { get; set; } = string.Empty;
        public string LastBatchId { get; set; } = string.Empty;
        public bool HasBackup { get; set; }
        public WindowsOsCompatibilityDto? OsCompatibility { get; set; }
        public List<WindowsSecurityComponentStatusDto> Components { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
    }

    public sealed class WindowsSecurityControlRequestDto
    {
        public bool Confirmed { get; set; }
        public bool WarningAcknowledged { get; set; }
        public bool CallerIsElevated { get; set; } = true;
        public string BatchId { get; set; } = string.Empty;
    }

    public sealed class WindowsSecurityControlResultDto
    {
        public bool Success { get; set; }
        /// <summary>VERIFIED, ALREADY_OPTIMIZED, PARTIAL, BLOCKED, FAILED, REQUIRES_CONFIRMATION, REQUIRES_ADMIN, RESTORED, UNSUPPORTED</summary>
        public string Outcome { get; set; } = "FAILED";
        public string BatchId { get; set; } = string.Empty;
        public bool Verified { get; set; }
        public bool RequiresRestart { get; set; }
        public string Message { get; set; } = string.Empty;
        public string ExecutionIdentity { get; set; } = string.Empty;
        public int DisabledCount { get; set; }
        public int AlreadyDisabledCount { get; set; }
        public int BlockedCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int FailedCount { get; set; }
        public List<WindowsSecurityComponentStatusDto> Components { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public WindowsSecurityControlStatusDto? UpdatedStatus { get; set; }
    }
}
