using System;
using System.Reflection;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.IPC.Security
{
    /// <summary>
    /// Canonical fail-closed IPC authorization policy shared by the Windows service host
    /// and integration tests. Any operation not explicitly allowlisted as read-only
    /// requires an authenticated administrative caller.
    /// </summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public static class IpcAuthorizationPolicy
    {
        public static bool IsDefinedMessageType(IpcMessageType type) =>
            Enum.IsDefined(typeof(IpcMessageType), type);

        public static bool IsReadOnlyOperation(IpcMessageType type) => type switch
        {
            IpcMessageType.GetVersion => true,
            IpcMessageType.GetDashboard => true,
            IpcMessageType.GetOptimizationScore => true,
            IpcMessageType.GetOptimizationSummary => true,
            IpcMessageType.GetCapabilities => true,
            IpcMessageType.GetSystemInfo => true,
            IpcMessageType.GetHardwareInfo => true,
            IpcMessageType.GetStartupItems => true,
            IpcMessageType.GetServices => true,
            IpcMessageType.GetNetworkStatus => true,
            IpcMessageType.GetStorageStatus => true,
            IpcMessageType.PreviewTier => true,
            IpcMessageType.ScanCleaner => true,
            IpcMessageType.GetDebloatItems => true,
            IpcMessageType.GetBiosCapabilities => true,
            IpcMessageType.GetBackups => true,
            IpcMessageType.GetMachineProfile => true,
            IpcMessageType.GetProcessCandidates => true,
            IpcMessageType.PlanInputOptimization => true,
            IpcMessageType.PlanRegistryTweak => true,
            IpcMessageType.PlanNetworkOptimization => true,
            IpcMessageType.RunNetworkDiagnostics => true,
            IpcMessageType.ScanStorageCategories => true,
            IpcMessageType.GetRecycleBinInfo => true,
            IpcMessageType.ScanLargeFiles => true,
            IpcMessageType.ScanDuplicateFiles => true,
            IpcMessageType.GetPowerPlans => true,
            IpcMessageType.GetRestorePoints => true,
            IpcMessageType.CheckSystemRestoreStatus => true,
            IpcMessageType.GetSystemProtectionStatus => true,
            IpcMessageType.GetServicingEnvironment => true,
            IpcMessageType.V4ScanProcessIntelligence => true,
            IpcMessageType.V4GetMaximumPerformancePlan => true,
            IpcMessageType.V4GetLiveMetrics => true,
            IpcMessageType.V4GetOptimizationHistory => true,
            IpcMessageType.V4GetProcessTargetBand => true,
            IpcMessageType.V4GetWorkloadGuardTelemetry => true,
            IpcMessageType.GetDebloatBlocklist => true,
            IpcMessageType.EvaluateAboutCatalog => true,
            IpcMessageType.DiscoverOneClick => true,
            IpcMessageType.EvaluateSystemHealth => true,
            IpcMessageType.GetRamRegistryValues => true,
            IpcMessageType.GetGpuRegistryValues => true,
            IpcMessageType.WorkloadDiscover => true,
            IpcMessageType.GetUnifiedSettings => true,
            IpcMessageType.GetStartupRegistrationStatus => true,
            IpcMessageType.GetAutoOptimizeState => true,
            IpcMessageType.ScanAutoOptimizeTasks => true,
            IpcMessageType.GetSystemToolsCatalog => true,
            IpcMessageType.GetSystemToolJobStatus => true,
            IpcMessageType.GetSystemToolReport => true,
            IpcMessageType.ProbePerformanceTuning => true,
            IpcMessageType.GetKernelTelemetry => true,
            IpcMessageType.ValidateBackupIntegrity => true,
            IpcMessageType.ApexScan => true,
            IpcMessageType.ApexPlan => true,
            IpcMessageType.ApexGetStatus => true,
            IpcMessageType.EmulatorDebloatDetect => true,
            IpcMessageType.EmulatorDebloatGetPackages => true,
            IpcMessageType.EmulatorDebloatGetHistory => true,
            IpcMessageType.EmulatorDebloatListDevices => true,
            IpcMessageType.EmulatorPerfInspect => true,
            IpcMessageType.EmulatorPerfGetHistory => true,
            IpcMessageType.EmulatorDebloatInspectPackage => true,
            IpcMessageType.DebloatGetUnifiedCatalog => true,
            IpcMessageType.DebloatGetInstalledApps => true,
            IpcMessageType.DebloatGetHistory => true,
            IpcMessageType.DebloatGetWindowsUpdateStatus => true,
            IpcMessageType.GetOneClickStatus => true,
            IpcMessageType.GetAdaptiveProcessStatus => true,
            IpcMessageType.ScanAdaptiveProcess => true,
            IpcMessageType.GetAdaptiveProcessSessions => true,
            IpcMessageType.GetAdaptiveProcessAuditLogs => true,
            IpcMessageType.ResolveBackupCapabilities => true,
            IpcMessageType.CaptureInputDpcAndContention => true,
            IpcMessageType.GetWindowsSecurityStatus => true,
            IpcMessageType.GetStartupExecutionStatus => true,
            IpcMessageType.GetLicenseStatus => true,
            IpcMessageType.RefreshPwfEcosystem => true,
            IpcMessageType.GetUpdateStatus => true,
            IpcMessageType.CheckForUpdates => true,
            _ => false
        };

        /// <summary>
        /// Customer-facing licensing actions allowed for any authenticated interactive user session
        /// without elevating IPC admin privileges (HWID binding / local logout / click tracking).
        /// </summary>
        public static bool IsUserLicenseOperation(IpcMessageType type) => type is
            IpcMessageType.ActivateLicense or
            IpcMessageType.DeactivateLocalLicense or
            IpcMessageType.ResetLicenseDevice or
            IpcMessageType.TrackPwfSocialClick;

        public static bool RequiresAdminPrivilege(IpcMessageType type) =>
            !IsDefinedMessageType(type) || (!IsReadOnlyOperation(type) && !IsUserLicenseOperation(type));

        public static bool IsAuthorized(
            IpcMessageType type,
            bool callerAuthenticated,
            bool isClientAdmin,
            out string denyReason)
        {
            if (!IsDefinedMessageType(type))
            {
                denyReason = $"Access Denied: Undefined IPC operation '{(int)type}'.";
                return false;
            }

            if (!callerAuthenticated)
            {
                denyReason = "Access Denied: Pipe caller identity could not be verified.";
                return false;
            }

            if (RequiresAdminPrivilege(type) && !isClientAdmin)
            {
                denyReason = $"Access Denied: Operation '{type}' requires elevated administrative privileges.";
                return false;
            }

            denyReason = string.Empty;
            return true;
        }
    }
}
