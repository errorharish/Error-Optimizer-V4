// Test fixture shaped like ai-process-killer:get-status (AdaptiveProcessManagerStatus).
// Used only by process-killer-live.test.ts to exercise DTO normalization.
const minsAgo = (m: number) => new Date(Date.now() - m * 60_000).toISOString();

const comp = (o: Record<string, unknown>) => ({
  DependentServices: [], ServicesDependedOn: [], IsShared: false, IsRequiredForApp: false,
  Confidence: "High", CurrentStartupType: "Manual", OriginalStartupType: "Automatic", ConditionClass: "RequiredWhenApplicationActive", ...o,
});

export function sampleStatus(): Record<string, unknown> {
  return {
    IsEnabled: true, IsBackgroundEngineRunning: true, HostMode: "Background Service", LastHeartbeatUtc: minsAgo(0),
    LastError: null, CurrentOperation: "Idle / Monitoring", IsInstallationInProgress: false, ActiveInstallerDetails: "",
    TotalManagedApps: 4, ProtectedComponentsCount: 3, OptimizedBackgroundComponentsCount: 5, NeutralizedLaunchSourcesCount: 4,
    DiscoveredLaunchSourcesCount: 11, TotalProcessInstances: 184, ProtectedProcessesCount: 121, TotalBackgroundProcessesCount: 96,
    UnknownProcessesCount: 1, ActiveSessionsCount: 1, HardwareRetainedCount: 1, UnauthorizedBackgroundCount: 0,
    ActiveSessions: [
      { SessionId: "s-brave", AppId: "brave", DisplayName: "Brave Browser", StartTimeUtc: minsAgo(22), State: "Active", RequiredServices: [], RequiredProcesses: ["brave.exe"], GracePeriodRemainingSeconds: 0 },
    ],
    ManagedApplications: [
      { Id: "brave", DisplayName: "Brave Browser", Publisher: "Brave Software, Inc.", IsRunning: true, State: "Running", Components: [
        comp({ Id: "brave-main", Name: "brave.exe", DisplayName: "Brave Browser", Type: "BackgroundProcess", Role: "RequiredRuntime", AppId: "brave", Classification: "Active", CurrentRunningState: "Running", IsRequiredForApp: true, ClassificationReason: "Main process of an active user session." }),
        comp({ Id: "brave-update", Name: "BraveUpdate", DisplayName: "Brave Update Service", Type: "WindowsService", Role: "Updater", AppId: "brave", Classification: "Inactive", CurrentRunningState: "Stopped", ConditionClass: "OptionalUpdater", ClassificationReason: "Updater kept dormant during user sessions." }),
      ] },
      { Id: "ghub", DisplayName: "Logitech G HUB", Publisher: "Logitech Inc", IsRunning: false, State: "Stopped", Components: [
        comp({ Id: "ghub-agent", Name: "lghub_agent.exe", DisplayName: "G HUB Agent", Type: "BackgroundProcess", Role: "HardwareAgent", AppId: "ghub", Classification: "HardwareDependency", CurrentRunningState: "Running", ClassificationReason: "Keeps DPI and lighting profiles active after the window closes." }),
        comp({ Id: "ghub-updater", Name: "LGHUBUpdaterService", DisplayName: "G HUB Updater", Type: "WindowsService", Role: "Updater", AppId: "ghub", Classification: "Inactive", CurrentRunningState: "Stopped", ConditionClass: "OptionalUpdater", ClassificationReason: "Optional updater; no active session." }),
      ] },
      { Id: "spotify", DisplayName: "Spotify", Publisher: "Spotify AB", IsRunning: false, State: "GracePeriod", GracePeriodRemainingSeconds: 6, Components: [
        comp({ Id: "spotify-web", Name: "SpotifyWebHelper.exe", DisplayName: "Spotify Web Helper", Type: "HelperProcess", Role: "OptionalBackground", AppId: "spotify", Classification: "OnDemand", CurrentRunningState: "Running", ConditionClass: "OptionalBackground", ClassificationReason: "Application exited; grace period running." }),
      ] },
      { Id: "unknown-tool", DisplayName: "Unidentified tool", Publisher: "", IsRunning: false, State: "Stopped", Components: [
        comp({ Id: "unk-1", Name: "svc_host_helper.exe", DisplayName: "svc_host_helper.exe", Type: 1, Role: 13, AppId: "unknown-tool", Classification: 6, CurrentRunningState: 0, Confidence: "Unknown", ExecutablePath: "C:\\Users\\Public\\svc_host_helper.exe", ClassificationReason: "Unsigned binary in a user-writable folder; identity not verified." }),
      ] },
    ],
    ProtectedComponents: [
      comp({ Id: "nvdisplay", Name: "NVDisplay.ContainerLocalSystem", DisplayName: "NVIDIA Display Container LS", Type: "WindowsService", Role: "HardwareDependency", AppId: "", Classification: "Protected", CurrentRunningState: "Running", CurrentStartupType: "Automatic", ConditionClass: "EssentialAlways", ClassificationReason: "Verified display driver service." }),
      comp({ Id: "windefend", Name: "WinDefend", DisplayName: "Microsoft Defender Antivirus", Type: "WindowsService", Role: "RequiredRuntime", AppId: "", Classification: "Protected", CurrentRunningState: "Running", CurrentStartupType: "Automatic", ConditionClass: "EssentialAlways", ClassificationReason: "Security infrastructure." }),
      comp({ Id: "audiosrv", Name: "Audiosrv", DisplayName: "Windows Audio", Type: "WindowsService", Role: "SharedDependency", AppId: "", Classification: "Protected", CurrentRunningState: "Running", CurrentStartupType: "Automatic", IsShared: true, SharedWithAppIds: ["brave", "spotify"], ConditionClass: "EssentialAlways", ClassificationReason: "Windows core service." }),
    ],
    RecentActivity: [
      { Id: "e1", Timestamp: minsAgo(1), AppName: "Spotify", ComponentName: "SpotifyWebHelper.exe", Action: "Lifecycle policy evaluated", Result: "Grace period", Message: "Application exited; transition pending.", IsSuccess: true },
      { Id: "e2", Timestamp: minsAgo(4), AppName: "Logitech G HUB", ComponentName: "lghub_agent.exe", Action: "Component retained", Result: "Retained", Message: "Hardware profile agent kept active.", IsSuccess: true },
      { Id: "e3", Timestamp: minsAgo(9), AppName: "Brave Browser", ComponentName: "BraveUpdate", Action: "Execution verified", Result: "Dormant", Message: "Service stopped and readback confirmed.", IsSuccess: true },
      { Id: "e4", Timestamp: minsAgo(15), AppName: "Unidentified tool", ComponentName: "svc_host_helper.exe", Action: "Identity validation completed", Result: "Review required", Message: "Signature missing; left untouched.", IsSuccess: true },
      { Id: "e5", Timestamp: minsAgo(31), AppName: "Logitech G HUB", ComponentName: "LGHUBUpdaterService", Action: "Unexpected restart detected", Result: "Restarted", Message: "Updater restarted by a scheduled task.", IsSuccess: false },
    ],
  };
}
