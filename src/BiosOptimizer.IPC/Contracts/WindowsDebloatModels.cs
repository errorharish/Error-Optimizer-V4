#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.IPC.Contracts
{
    public sealed class WindowsOsInfoDto
    {
        public string OsName { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public int BuildNumber { get; set; }
        public string DisplayVersion { get; set; } = string.Empty;
        public string Edition { get; set; } = string.Empty;
        public string Architecture { get; set; } = string.Empty;
        public bool IsWindows10 { get; set; }
        public bool IsWindows11 { get; set; }
        public bool IsSupportedOs { get; set; }
    }

    public sealed class InstalledAppDto
    {
        public string AppKey { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string InstallDate { get; set; } = string.Empty;
        public long EstimatedSizeKb { get; set; }
        public string InstallLocation { get; set; } = string.Empty;
        public string InstallSourceType { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
        public string Category { get; set; } = "Application";
        public string UninstallMechanism { get; set; } = "None"; // MsiExec, ExeUninstaller, AppxRemoval, None
        public bool HasValidUninstallMechanism { get; set; }
        public string UninstallCommandDisplay { get; set; } = string.Empty;
        public bool QuietUninstallSupported { get; set; }
        public string ProductCode { get; set; } = string.Empty;
        public string PackageFullName { get; set; } = string.Empty;
        public bool IsSystemComponent { get; set; }
        public bool NoRemove { get; set; }
        public bool IsRunning { get; set; }
        public List<string> RunningProcessNames { get; set; } = new();
        public List<string> InstalledUsers { get; set; } = new();
        public bool IsProvisioned { get; set; }
        public bool RequiresElevation { get; set; }
        public bool HasSafeguardWarning { get; set; }
        public string SafeguardWarningMessage { get; set; } = string.Empty;
        public string Classification { get; set; } = "UNSUPPORTED"; // INSTALLED, UNINSTALLABLE, UNINSTALL_IN_PROGRESS, RESTART_REQUIRED, UNINSTALL_FAILED, UNSUPPORTED
        public bool CanUninstall => Classification == "UNINSTALLABLE" || EligibilityState == "ELIGIBLE" || EligibilityState == "UNINSTALLABLE";
        public string EligibilityState { get; set; } = "UNSUPPORTED"; // UNINSTALLABLE, PROTECTED, UNSUPPORTED, RESTART_REQUIRED, UNINSTALL_IN_PROGRESS, UNINSTALL_FAILED
        public string EligibilityReason { get; set; } = string.Empty;
        public string ProtectionRuleCode { get; set; } = string.Empty;
        public string? IconBase64 { get; set; }
    }

    public sealed class InstalledAppsScanResponse
    {
        public bool Success { get; set; } = true;
        public string Message { get; set; } = string.Empty;
        public WindowsOsInfoDto OsInfo { get; set; } = new();
        public List<InstalledAppDto> Apps { get; set; } = new();
        public int TotalCount { get; set; }
        public int EligibleCount { get; set; }
        public int ProtectedCount { get; set; }
        public int UnsupportedCount { get; set; }
        public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class UninstallAppsRequest
    {
        public List<string> AppKeys { get; set; } = new();
        public bool Confirmed { get; set; }
        public bool CallerIsElevated { get; set; } = true;
    }

    public sealed class UninstallAppResultDto
    {
        public string AppKey { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string Mechanism { get; set; } = string.Empty;
        public string PreviousState { get; set; } = "Installed";
        public string ResultingState { get; set; } = "Installed";
        public string Outcome { get; set; } = "UNINSTALL_FAILED"; // UNINSTALL_SUCCESS, UNINSTALL_FAILED, RESTART_REQUIRED, USER_CANCELLED, ALREADY_UNINSTALLED, UNSUPPORTED_UNINSTALLER, BLOCKED_BY_POLICY
        public int ExitCode { get; set; }
        public bool Verified { get; set; }
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UninstallAppsBatchResponse
    {
        public bool Success { get; set; }
        public string BatchId { get; set; } = Guid.NewGuid().ToString("N");
        public string Message { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int RemovedCount { get; set; }
        public int VerifiedCount { get; set; }
        public int AlreadyUninstalledCount { get; set; }
        public int UserCancelledCount { get; set; }
        public int ProtectedSkippedCount { get; set; }
        public int UnsupportedSkippedCount { get; set; }
        public int RunningBlockedCount { get; set; }
        public int PendingRebootCount { get; set; }
        public int FailedCount { get; set; }
        public List<UninstallAppResultDto> Results { get; set; } = new();
        public InstalledAppsScanResponse? UpdatedAppsScan { get; set; }
    }

    public sealed class UnifiedDebloatItemDto
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string ToolboxGroup { get; set; } = string.Empty; // Empty or e.g. BLOATWARE / FEATURES / PRIVACY / REGISTRY / WINDOWS UI / ADVANCED
        public string Description { get; set; } = string.Empty;
        public string Risk { get; set; } = "Low";
        public string Target { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string ExecutionType { get; set; } = "WINDOWS_AUTOMATIC";
        public string EligibilityState { get; set; } = "ELIGIBLE"; // ELIGIBLE, ALREADY_OPTIMIZED, UNSUPPORTED, INELIGIBLE, NOT_APPLICABLE, PROTECTED, BLOCKED, PENDING_REBOOT, EXECUTION_FAILED
        public string Reason { get; set; } = string.Empty;
        public bool RequiresRestart { get; set; }
        public bool IsToolboxItem { get; set; }
        public string DesiredState { get; set; } = string.Empty;
        public string OriginalState { get; set; } = string.Empty;
        public string CurrentLiveState { get; set; } = string.Empty;
        public string LastVerifiedState { get; set; } = string.Empty;
        public string TransactionId { get; set; } = string.Empty;
        public string LastExecutionResult { get; set; } = string.Empty;
        public bool RollbackAvailable { get; set; }
        public bool RequiresAdmin { get; set; }
    }

    public sealed class UnifiedDebloatCatalogResponse
    {
        public bool Success { get; set; } = true;
        public string Message { get; set; } = string.Empty;
        public WindowsOsInfoDto OsInfo { get; set; } = new();
        public List<UnifiedDebloatItemDto> Items { get; set; } = new();
        public int TotalCatalogCount { get; set; }
        public int EligibleCount { get; set; }
        public int AlreadyOptimizedCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int IneligibleCount { get; set; }
        public int PendingRebootCount { get; set; }
        public int BlockedCount { get; set; }
        public int FailedLastRunCount { get; set; }
        public List<string> FailedLastRunIds { get; set; } = new();
        public int DeduplicatedCount { get; set; }
        public bool PartialFailure { get; set; }
        public int FailedScanCount { get; set; }
        public List<string> UnavailableCategories { get; set; } = new();
        public List<string> ProviderErrors { get; set; } = new();
        public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
        public WindowsUpdateControlStatusDto? WindowsUpdateStatus { get; set; }
    }

    public sealed class UnifiedDebloatExecuteRequest
    {
        public List<string> SelectedItemIds { get; set; } = new();
        public bool CallerIsElevated { get; set; } = true;
        public bool IncludeWindowsUpdateDisable { get; set; }
        public bool WindowsUpdateConfirmed { get; set; }
        public bool RefreshFailedEligibility { get; set; }
    }

    public sealed class UnifiedDebloatOpResultDto
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Outcome { get; set; } = "FAILED"; // APPLIED_AND_VERIFIED, ALREADY_OPTIMIZED, SKIPPED, BLOCKED, FAILED, REQUIRES_RESTART
        public bool Succeeded { get; set; }
        public bool Verified { get; set; }
        public bool AlreadyOptimized { get; set; }
        public bool Skipped { get; set; }
        public bool Blocked { get; set; }
        public bool Unsupported { get; set; }
        public bool RequiresRestart { get; set; }
        public string PreviousValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string TargetPath { get; set; } = string.Empty;
        public string EligibilityReason { get; set; } = string.Empty;
        public string ExecutionIdentity { get; set; } = string.Empty;
        public string TargetSid { get; set; } = string.Empty;
        public string NativeErrorCode { get; set; } = string.Empty;
        public string ExecutionMethod { get; set; } = string.Empty;
    }

    public sealed class UnifiedDebloatExecuteResponse
    {
        public bool Success { get; set; }
        public string BatchId { get; set; } = Guid.NewGuid().ToString("N");
        public string Status { get; set; } = "COMPLETED";
        public string AggregateState { get; set; } = "COMPLETED";
        public string Message { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int SelectedCount { get; set; }
        public int ExecutedCount { get; set; }
        public int AppliedCount { get; set; }
        public int VerifiedCount { get; set; }
        public int RequiresRestartCount { get; set; }
        public int AlreadyOptimizedCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int SkippedCount { get; set; }
        public int BlockedCount { get; set; }
        public int FailedCount { get; set; }
        public List<UnifiedDebloatOpResultDto> Operations { get; set; } = new();
        public UnifiedDebloatCatalogResponse? UpdatedCatalog { get; set; }
        public WindowsUpdateControlStatusDto? UpdatedWindowsUpdateStatus { get; set; }
    }

    public sealed class DebloatHistoryEntryDto
    {
        public string EntryId { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string Kind { get; set; } = string.Empty; // UnifiedOptimization, AppUninstall
        public string TargetId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Mechanism { get; set; } = string.Empty;
        public string Outcome { get; set; } = string.Empty;
        public bool Verified { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class DebloatHistoryResponse
    {
        public bool Success { get; set; } = true;
        public List<DebloatHistoryEntryDto> Entries { get; set; } = new();
    }

    public sealed class WindowsUpdateServiceStatusDto
    {
        public string ServiceName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string CurrentState { get; set; } = string.Empty;
        public string StartupType { get; set; } = string.Empty;
        public int StartupTypeCode { get; set; } = -1;
        public bool DelayedAutoStart { get; set; }
        public string ServiceAccount { get; set; } = string.Empty;
        public int Win32ExitCode { get; set; }
        public int ServiceExitCode { get; set; }
        public string LastControlOperation { get; set; } = string.Empty;
        public string LastControlResult { get; set; } = string.Empty;
        public int? LastControlExitCode { get; set; }
        public string AccessPermissions { get; set; } = string.Empty;
        public string Sddl { get; set; } = string.Empty;
        public string ProtectionStatus { get; set; } = "NONE";
        public bool IsProtectedPpl { get; set; }
        public bool IsControlled { get; set; }
        public bool IsDisabledAndStopped { get; set; }
        public string NonDisabledReason { get; set; } = string.Empty;
    }

    public sealed class WindowsUpdateTaskSummaryDto
    {
        public int TotalDiscoveredCount { get; set; }
        public int ExistingTasksCount { get; set; }
        public int EnabledTasksCount { get; set; }
        public int DisabledTasksCount { get; set; }
        public int MissingTasksCount { get; set; }
        public int AccessDeniedTasksCount { get; set; }
        public List<string> ExistingTaskPaths { get; set; } = new();
        public List<string> EnabledTaskPaths { get; set; } = new();
        public List<string> MissingTaskPaths { get; set; } = new();
        public List<string> AccessDeniedTaskPaths { get; set; } = new();
    }

    public sealed class WindowsOsCompatibilityDto
    {
        public string OsProductName { get; set; } = string.Empty;
        public string OsEdition { get; set; } = string.Empty;
        public string DisplayVersion { get; set; } = string.Empty;
        public int BuildNumber { get; set; }
        public bool IsWindows11 { get; set; }
        public bool IsHomeEdition { get; set; }
        public bool IsDomainJoined { get; set; }
        public bool IsMdmManaged { get; set; }
        public List<string> ThirdPartyAntivirusNames { get; set; } = new();
        public List<string> ThirdPartyFirewallNames { get; set; } = new();
        public bool DefenderPassiveMode { get; set; }
        public string CompatibilitySummary { get; set; } = string.Empty;
    }

    public sealed class WindowsUpdateControlStatusDto
    {
        public bool IsSupported { get; set; } = true;
        public bool IsDisabled { get; set; }
        public bool PartialDriftDetected { get; set; }
        public string State { get; set; } = "Active";
        public string LiveStatus { get; set; } = "NOT_CONFIGURED"; // NOT_CONFIGURED, AUTOMATIC_UPDATES_ENABLED, DISABLE_PENDING, DISABLE_PARTIAL, AUTOMATIC_UPDATES_SUPPRESSED, RESTORE_PENDING, RESTORED
        public string StatusReason { get; set; } = string.Empty;
        public string InitialStateSummary { get; set; } = string.Empty;
        public bool NoAutoUpdateEnabled { get; set; }
        public bool AuOptionsDisabled { get; set; }
        public bool DeliveryOptDisabled { get; set; }
        public int ControlledServicesCount { get; set; }
        public int DisabledServicesCount { get; set; }
        public int EnabledUpdateTasksCount { get; set; }
        public bool WaasMedicPplPresent { get; set; }
        public string SoftwareDistributionState { get; set; } = string.Empty;
        public bool SoftwareDistributionBackupVerified { get; set; }
        public string SoftwareDistributionBackupDir { get; set; } = string.Empty;
        public int SoftwareDistributionBackedUpFiles { get; set; }
        public string LastBatchId { get; set; } = string.Empty;
        public string AppliedBootTimeUtc { get; set; } = string.Empty;
        public string CurrentBootTimeUtc { get; set; } = string.Empty;
        public bool HasRebootedSinceApply { get; set; }
        public string PersistenceStatus { get; set; } = "NOT_APPLIED"; // NOT_APPLIED, PENDING_REBOOT_CHECK, PERSISTED_ACROSS_REBOOT, DRIFTED_POST_REBOOT, DRIFTED_RUNTIME
        public WindowsOsCompatibilityDto? OsCompatibility { get; set; }
        public List<WindowsUpdateServiceStatusDto> ServiceDetails { get; set; } = new();
        public WindowsUpdateTaskSummaryDto TaskSummary { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public string RestoreProcedureSummary { get; set; } = string.Empty;
    }

    public sealed class WindowsUpdateControlRequestDto
    {
        public bool Confirmed { get; set; }
        public bool CallerIsElevated { get; set; } = true;
        public string BatchId { get; set; } = string.Empty;
    }

    public sealed class WindowsUpdateControlResultDto
    {
        public bool Success { get; set; }
        public string Outcome { get; set; } = "FAILED"; // VERIFIED, ALREADY_OPTIMIZED, RESTORED, REQUIRES_CONFIRMATION, REQUIRES_ADMIN, FAILED
        public string BatchId { get; set; } = string.Empty;
        public bool Verified { get; set; }
        public bool RequiresRestart { get; set; }
        public string Message { get; set; } = string.Empty;
        public string ExecutionIdentity { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = new();
        public WindowsUpdateControlStatusDto? UpdatedStatus { get; set; }
    }
}
