#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.IPC.Contracts
{
    public enum EmulatorSafetyTier
    {
        SafeToDisable = 0,
        ReviewRequired = 1,
        Protected = 2
    }

    public enum EmulatorPackageOperation
    {
        DisableUser0 = 0,
        EnablePackage = 1,
        UninstallUser0 = 2,
        RestoreInstallExisting = 3
    }

    public sealed class EmulatorInstanceDto
    {
        public string EmulatorKind { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string InstallDir { get; set; } = string.Empty;
        public string UserDataDir { get; set; } = string.Empty;
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string AdbEndpoint { get; set; } = string.Empty;
        public bool AdbEnabledInConfig { get; set; }
        public bool IsRunning { get; set; }
        public int ProcessId { get; set; }
        public EmulatorConnectionState ConnectionState { get; set; } = EmulatorConnectionState.EmulatorNotInstalled;
        public string DeviceSerial { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string DeviceManufacturer { get; set; } = string.Empty;
        public string AndroidVersion { get; set; } = string.Empty;
        public bool IdentityVerified { get; set; }
        public string StatusMessage { get; set; } = string.Empty;
    }

    public sealed class EmulatorPackageDto
    {
        public string PackageId { get; set; } = string.Empty;
        public string ApplicationName { get; set; } = string.Empty;
        public EmulatorSafetyTier SafetyTier { get; set; } = EmulatorSafetyTier.ReviewRequired;
        public string SafetyTierLabel => SafetyTier switch
        {
            EmulatorSafetyTier.SafeToDisable => "SAFE TO DISABLE",
            EmulatorSafetyTier.Protected => "PROTECTED",
            _ => "REVIEW REQUIRED"
        };
        public string ClassificationReason { get; set; } = string.Empty;
        public string Category { get; set; } = "Other";
        public bool IsEnabled { get; set; }
        public bool IsSystemApp { get; set; }
        public bool IsInstalledForUser0 { get; set; }
        public string OriginalState { get; set; } = "ENABLED";
        public string CurrentState { get; set; } = "ENABLED";
        public bool RestorationSupported { get; set; }
        public string RestorationNote { get; set; } = string.Empty;
        public DateTime LastVerifiedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class EmulatorDebloatScanResponse
    {
        public bool Success { get; set; } = true;
        public EmulatorConnectionState ConnectionState { get; set; } = EmulatorConnectionState.EmulatorNotInstalled;
        public string ConnectionStateName => ConnectionState.ToString();
        public string ConnectionMessage { get; set; } = string.Empty;
        public bool EmulatorInstalled { get; set; }
        public bool EmulatorRunning { get; set; }
        public bool AdbServerRunning { get; set; }
        public bool DeviceConnected { get; set; }
        public bool AndroidGuestReady { get; set; }
        public string AdbResolvedPath { get; set; } = string.Empty;
        public string AdbResolutionSource { get; set; } = string.Empty;
        public List<EmulatorInstanceDto> DetectedEmulators { get; set; } = new();
        public EmulatorInstanceDto? ActiveInstance { get; set; }
        public List<EmulatorConnectedDeviceDto> ConnectedDevices { get; set; } = new();
        public List<EmulatorPackageDto> Packages { get; set; } = new();
        public int TotalCount { get; set; }
        public int SafeToDisableCount { get; set; }
        public int ReviewRequiredCount { get; set; }
        public int ProtectedCount { get; set; }
        public int DisabledCount { get; set; }
        public int UninstalledCount { get; set; }
        public int UserInstalledCount { get; set; }
        public int SystemAppsCount { get; set; }
        public EmulatorGuestCapabilityDto GuestCapability { get; set; } = new();
        public DateTime LastScannedUtc { get; set; } = DateTime.UtcNow;
    }

    public enum EmulatorEligibilityCategory
    {
        ELIGIBLE = 0,
        ALREADY_OPTIMAL = 1,
        INELIGIBLE_ROOT_REQUIRED = 2,
        INELIGIBLE_UNSUPPORTED_ANDROID_VERSION = 3,
        INELIGIBLE_SETTING_MISSING = 4,
        INELIGIBLE_PERMISSION_DENIED = 5,
        INELIGIBLE_DEVICE_UNSUPPORTED = 6,
        FAILED = 7,
        OPTIMIZED = 8,
        RESTORED = 9
    }

    public sealed class EmulatorGuestCapabilityDto
    {
        public bool Probed { get; set; }
        public string ShellIdentity { get; set; } = string.Empty;
        public bool IsShellRoot { get; set; }
        public bool AdbRootSupported { get; set; }
        public string AdbRootResponse { get; set; } = string.Empty;
        public bool SuAvailable { get; set; }
        public bool SuRootGranted { get; set; }
        public string SuResponse { get; set; } = string.Empty;
        public bool RootAvailable { get; set; }
        public string RootMethod { get; set; } = "None";
        public string RootStatusLabel { get; set; } = "Root Unavailable";
        public string BuildType { get; set; } = string.Empty;
        public bool IsDebuggable { get; set; }
        public string AndroidVersion { get; set; } = string.Empty;
        public int AndroidSdkLevel { get; set; }
        public string DeviceManufacturer { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public bool EmulatorRootConfigSupported { get; set; }
        public bool EmulatorRootConfigEnabled { get; set; }
        public string OptionalRootExplanation { get; set; } = string.Empty;
    }

    public sealed class EmulatorDisconnectRequest
    {
        public string? InstanceId { get; set; }
        public string? DeviceSerial { get; set; }
    }

    public sealed class EmulatorPackageInspectRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public string? ExpectedDeviceSerial { get; set; }
        public string PackageId { get; set; } = string.Empty;
    }

    public sealed class EmulatorPackageInspectResponse
    {
        public bool Success { get; set; }
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string PackageId { get; set; } = string.Empty;
        public string DumpsysOutput { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class EmulatorConnectRequest
    {
        public string? InstanceId { get; set; }
        public string? AdbEndpoint { get; set; }
    }

    public sealed class EmulatorOperationRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public string? ExpectedDeviceSerial { get; set; }
        public List<string> PackageIds { get; set; } = new();
        public List<string> UserProtectedPackages { get; set; } = new();
        public EmulatorPackageOperation Operation { get; set; } = EmulatorPackageOperation.DisableUser0;
        public bool Confirmed { get; set; }
    }

    public sealed class EmulatorRestoreRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public List<string> TransactionIds { get; set; } = new();
        public bool RestoreAllSupported { get; set; }
    }

    public sealed class EmulatorTransactionEntryDto
    {
        public string TransactionId { get; set; } = Guid.NewGuid().ToString("N");
        public string BatchId { get; set; } = string.Empty;
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string EmulatorKind { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string PackageId { get; set; } = string.Empty;
        public string ApplicationName { get; set; } = string.Empty;
        public EmulatorPackageOperation Operation { get; set; }
        public EmulatorSafetyTier SafetyTier { get; set; }
        public string? CommandResult { get; set; }
        public string? VerificationResult { get; set; }
        public string BeforeState { get; set; } = string.Empty;
        public string AfterState { get; set; } = string.Empty;
        public string PreviousState { get; set; } = string.Empty;
        public string ResultingState { get; set; } = string.Empty;
        public EmulatorEligibilityCategory EligibilityCategory { get; set; } = EmulatorEligibilityCategory.ELIGIBLE;
        public bool Verified { get; set; }
        public bool Restorable { get; set; }
        public string RestoreAction { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool Restored { get; set; }
        public DateTime? RestoredAtUtc { get; set; }
    }

    public sealed class EmulatorOperationBatchResponse
    {
        public bool Success { get; set; }
        public string BatchId { get; set; } = Guid.NewGuid().ToString("N");
        public string Message { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int SucceededCount { get; set; }
        public int RejectedProtectedCount { get; set; }
        public int FailedCount { get; set; }
        public bool AbortedDueToSafety { get; set; }
        public string? AbortReason { get; set; }
        public string BackupExportJson { get; set; } = string.Empty;
        public string RecoveryGuideText { get; set; } = string.Empty;
        public List<EmulatorTransactionEntryDto> Results { get; set; } = new();
        public EmulatorDebloatScanResponse? UpdatedScan { get; set; }
    }

    public sealed class EmulatorTransactionHistoryResponse
    {
        public bool Success { get; set; } = true;
        public List<EmulatorTransactionEntryDto> Transactions { get; set; } = new();
    }

    public sealed class EmulatorConnectedDeviceDto
    {
        public string Serial { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Product { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string TransportId { get; set; } = string.Empty;
        public bool IsOnline { get; set; }
        public string RawLine { get; set; } = string.Empty;
    }

    public sealed class EmulatorDevicesResponse
    {
        public bool Success { get; set; }
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<EmulatorConnectedDeviceDto> Devices { get; set; } = new();
    }

    public sealed class EmulatorRestartAdbResponse
    {
        public bool Success { get; set; }
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<EmulatorConnectedDeviceDto> Devices { get; set; } = new();
    }

    public sealed class EmulatorInstallApkRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public string? ExpectedDeviceSerial { get; set; }
        public string ApkPath { get; set; } = string.Empty;
        public bool ReplaceExisting { get; set; } = true;
    }

    public sealed class EmulatorInstallApkResponse
    {
        public bool Success { get; set; }
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string ApkPath { get; set; } = string.Empty;
        public string ApkFileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public bool Verified { get; set; }
        public string Message { get; set; } = string.Empty;
        public string RawOutput { get; set; } = string.Empty;
    }

    public enum EmulatorTweakMechanism
    {
        AndroidSettingsSystem = 0,
        AndroidSettingsSecure = 1,
        AndroidSettingsGlobal = 2,
        SystemProperty = 3,
        ReadOnlyProperty = 4
    }

    public enum EmulatorTweakStatus
    {
        NotApplied = 0,
        Applied = 1,
        Unsupported = 2,
        Failed = 3,
        RolledBack = 4,
        AlreadyOptimal = 5,
        RequiresPermission = 6
    }

    public sealed class EmulatorPerformanceTweakDto
    {
        public string TweakId { get; set; } = string.Empty;
        public int OriginalOrder { get; set; }
        public string Key { get; set; } = string.Empty;
        public string RecommendedValue { get; set; } = string.Empty;
        public EmulatorTweakMechanism Mechanism { get; set; }
        public string Namespace { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool RequiresRestart { get; set; }
        public bool Reversible { get; set; }
        public bool CompatibleWithGuest { get; set; } = true;
        public string CompatibilityNote { get; set; } = string.Empty;
        public string RequiredPermission { get; set; } = string.Empty;
        public string OperationCommand { get; set; } = string.Empty;
        public string RollbackCommand { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public bool IsUnset { get; set; }
        public EmulatorTweakStatus Status { get; set; } = EmulatorTweakStatus.NotApplied;
        public EmulatorEligibilityCategory EligibilityCategory { get; set; } = EmulatorEligibilityCategory.ELIGIBLE;
        public string EligibilityCategoryName => EligibilityCategory.ToString();
        public int MinAndroidSdk { get; set; } = 17;
        public string ClassificationLabel { get; set; } = "ELIGIBLE";
        public string StatusMessage { get; set; } = string.Empty;
    }

    public sealed class EmulatorPerformanceScanResponse
    {
        public bool Success { get; set; }
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool HasRootForProperties { get; set; }
        public EmulatorGuestCapabilityDto GuestCapability { get; set; } = new();
        public int TotalCount { get; set; }
        public int AppliedCount { get; set; }
        public int AlreadyOptimalCount { get; set; }
        public int NotAppliedCount { get; set; }
        public int EligibleCount { get; set; }
        public int IneligibleCount { get; set; }
        public int RemainingCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int RequiresPermissionCount { get; set; }
        public int UnsupportedVersionCount { get; set; }
        public int SettingMissingCount { get; set; }
        public int PermissionDeniedCount { get; set; }
        public int DeviceUnsupportedCount { get; set; }
        public int CompatibleCount { get; set; }
        public List<EmulatorPerformanceTweakDto> Tweaks { get; set; } = new();
        public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class EmulatorPerformanceApplyRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public string? ExpectedDeviceSerial { get; set; }
        public List<string> TweakIds { get; set; } = new();
        public bool OnlyCompatible { get; set; } = true;
    }

    public sealed class EmulatorPerformanceTweakResultDto
    {
        public string TweakId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string BeforeState { get; set; } = string.Empty;
        public string PreviousValue { get; set; } = string.Empty;
        public string TargetValue { get; set; } = string.Empty;
        public string AfterState { get; set; } = string.Empty;
        public string VerifiedValue { get; set; } = string.Empty;
        public string CommandResult { get; set; } = string.Empty;
        public string VerificationResult { get; set; } = string.Empty;
        public EmulatorTweakMechanism Mechanism { get; set; }
        public string RequiredPermission { get; set; } = string.Empty;
        public bool Succeeded { get; set; }
        public bool Verified { get; set; }
        public bool Reversible { get; set; }
        public bool Unsupported { get; set; }
        public bool RequiresPermission { get; set; }
        public EmulatorTweakStatus Status { get; set; }
        public EmulatorEligibilityCategory EligibilityCategory { get; set; } = EmulatorEligibilityCategory.ELIGIBLE;
        public string EligibilityCategoryName => EligibilityCategory.ToString();
        public string ClassificationLabel { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class EmulatorPerformanceBatchResponse
    {
        public bool Success { get; set; }
        public string BatchId { get; set; } = Guid.NewGuid().ToString("N");
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool RestartRequired { get; set; }
        public int RequestedCount { get; set; }
        public int SucceededCount { get; set; }
        public int OptimizedCount { get; set; }
        public int VerifiedCount { get; set; }
        public int AlreadyOptimalCount { get; set; }
        public int IneligibleCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int RequiresPermissionCount { get; set; }
        public int SkippedCount { get; set; }
        public int FailedCount { get; set; }
        public int RemainingCount { get; set; }
        public bool AbortedDueToSafety { get; set; }
        public string? AbortReason { get; set; }
        public EmulatorGuestCapabilityDto? GuestCapability { get; set; }
        public List<EmulatorPerformanceTweakResultDto> Results { get; set; } = new();
        public EmulatorPerformanceScanResponse? UpdatedScan { get; set; }
    }

    public sealed class EmulatorPerformanceRollbackRequest
    {
        public string InstanceId { get; set; } = string.Empty;
        public string? ExpectedDeviceSerial { get; set; }
        public string? BatchId { get; set; }
        public List<string> TweakIds { get; set; } = new();
    }

    public sealed class EmulatorPerformanceHistoryEntryDto
    {
        public string EntryId { get; set; } = Guid.NewGuid().ToString("N");
        public string BatchId { get; set; } = string.Empty;
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string InstanceId { get; set; } = string.Empty;
        public string DeviceSerial { get; set; } = string.Empty;
        public string TweakId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public EmulatorTweakMechanism Mechanism { get; set; }
        public string Namespace { get; set; } = string.Empty;
        public string PreviousValue { get; set; } = string.Empty;
        public string AppliedValue { get; set; } = string.Empty;
        public bool WasUnset { get; set; }
        public bool Verified { get; set; }
        public bool Reversible { get; set; }
        public bool RolledBack { get; set; }
        public DateTime? RolledBackAtUtc { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class EmulatorPerformanceHistoryResponse
    {
        public bool Success { get; set; } = true;
        public List<EmulatorPerformanceHistoryEntryDto> History { get; set; } = new();
    }

    public sealed class EmulatorConfigExportRequest
    {
        public string? InstanceId { get; set; }
        public string? DestinationZipPath { get; set; }
    }

    public sealed class EmulatorConfigExportedFileDto
    {
        public string ArchivePath { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public bool Sanitized { get; set; }
    }

    public sealed class EmulatorConfigSkippedFileDto
    {
        public string SourcePath { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class EmulatorConfigExportResponse
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public bool IsCompleteBackup { get; set; }
        public string InstanceId { get; set; } = string.Empty;
        public string EmulatorKind { get; set; } = string.Empty;
        public string OutputZipPath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long ZipSizeBytes { get; set; }
        public int ExportedFilesCount { get; set; }
        public int SkippedFilesCount { get; set; }
        public int RedactedSecretsCount { get; set; }
        public List<EmulatorConfigExportedFileDto> ExportedFiles { get; set; } = new();
        public List<EmulatorConfigSkippedFileDto> SkippedFiles { get; set; } = new();
        public string Message { get; set; } = string.Empty;
    }

    public enum FpsBoostEmulatorTarget
    {
        MsiAppPlayer5 = 0,
        BlueStacks5 = 1
    }

    public sealed class FpsBoostTargetStatusDto
    {
        public FpsBoostEmulatorTarget Target { get; set; }
        public string TargetName => Target.ToString();
        public string DisplayName { get; set; } = string.Empty;
        public bool IsInstalled { get; set; }
        public bool IsRunning { get; set; }
        public string InstallDir { get; set; } = string.Empty;
        public string UserDataDir { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string AdbEndpoint { get; set; } = string.Empty;
        public bool AdbEnabledInConfig { get; set; }
        public bool AdbConnected { get; set; }
        public string ResolutionSource { get; set; } = string.Empty;
        public bool VersionDllDeployed { get; set; }
        public string VersionDllPath { get; set; } = string.Empty;
        public string VersionDllSha256 { get; set; } = string.Empty;
        public string AvailabilityMessage { get; set; } = string.Empty;
    }

    public sealed class FreeFireFpsBoostInspectResponse
    {
        public bool Success { get; set; }
        public bool ScriptAvailable { get; set; }
        public string ScriptSource { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<FpsBoostTargetStatusDto> Targets { get; set; } = new();
        public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class FreeFireFpsBoostApplyRequest
    {
        public FpsBoostEmulatorTarget Target { get; set; } = FpsBoostEmulatorTarget.MsiAppPlayer5;
        public string? TargetName { get; set; }
        public bool Confirmed { get; set; }
        public string? ExpectedInstallDir { get; set; }
    }

    public sealed class FreeFireFpsBoostApplyResponse
    {
        public bool Success { get; set; }
        public bool AlreadyRunning { get; set; }
        public bool RequiresConfirmation { get; set; }
        public bool RequiresAdminPrivileges { get; set; }
        public FpsBoostEmulatorTarget Target { get; set; }
        public string EmulatorName { get; set; } = string.Empty;
        public string InstallDir { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string AdbExecutablePath { get; set; } = string.Empty;
        public string AdbEndpoint { get; set; } = string.Empty;
        public string DeployedDllPath { get; set; } = string.Empty;
        public string DeployedDllSha256 { get; set; } = string.Empty;
        public long DeployedDllBytes { get; set; }
        public bool Verified { get; set; }
        public bool HadExistingBackup { get; set; }
        public string BackupPath { get; set; } = string.Empty;
        public string ScriptSource { get; set; } = string.Empty;
        public int ExitCode { get; set; }
        public string Output { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public FreeFireFpsBoostInspectResponse? UpdatedInspect { get; set; }
    }
}
