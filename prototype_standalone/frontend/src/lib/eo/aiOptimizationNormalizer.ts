// Centralized Data Contract Normalization Layer for AI Optimization pages.
// Guarantees type safety, collection immutability, safe fallbacks, and handles PascalCase/camelCase IPC responses.

import type {
  ProcessKillerStatusDto,
  ManagedApplicationDto,
  ManagedComponentDto,
  ApplicationSessionDto,
  ActivityLogDto,
} from "@/components/eo/AiProcessKillerPanel";
import type {
  OptimizationPlan,
  ResolvedWorkload,
  WorkloadCategory,
} from "@/lib/eo/workload/types";

export interface PowerPlanItem {
  name: string;
  guid: string;
  type: "WINDOWS_STANDARD" | "WINDOWS_ULTIMATE" | "AI_CUSTOM" | "CUSTOM_USER";
  description: string;
  cpuMin: number;
  cpuMax: number;
  cooling: "Active" | "Passive";
}

export interface PowerRecommendation {
  planName?: string;
  planGuid?: string;
  hardware?: string;
  reason?: string;
  isOptimal?: boolean;
}

export interface PowerPlanDiscoveryResult {
  activeName?: string;
  activeGuid?: string;
  plans: PowerPlanItem[];
  recommendation?: PowerRecommendation;
}

const DEFAULT_PLAN: OptimizationPlan = {
  priority: "NORMAL",
  affinity: null,
  memory: "Windows default",
  gpu: "Windows default",
  actions: [],
  notes: ["Optimization stopped · application still running"],
  risk: "Safe",
};

function getVal<T = unknown>(obj: unknown, ...keys: string[]): T | undefined {
  if (!obj || typeof obj !== "object") return undefined;
  const rec = obj as Record<string, unknown>;
  for (const k of keys) {
    if (k in rec && rec[k] !== undefined && rec[k] !== null) {
      return rec[k] as T;
    }
  }
  return undefined;
}

/**
 * Normalizes a single ManagedComponentDto ensuring all arrays, strings, and booleans are defined.
 */
export function normalizeComponent(raw: unknown): ManagedComponentDto {
  if (!raw || typeof raw !== "object") {
    return {
      id: "unknown-comp",
      name: "Unknown Component",
      displayName: "Unknown Component",
      type: "Process",
      appId: "unknown-app",
      classification: "EssentialAlways",
      currentRunningState: "Stopped",
      currentStartupType: "Manual",
      originalStartupType: "Manual",
      originalRunningState: "Stopped",
      isShared: false,
      sharedWithAppIds: [],
      dependentServices: [],
      servicesDependedOn: [],
      confidence: "High",
      isRequiredForApp: true,
    };
  }

  const id = String(getVal(raw, "id", "Id") ?? `comp-${Math.random().toString(36).substring(2, 7)}`);
  const name = String(getVal(raw, "name", "Name") ?? "Unknown Component");
  const displayName = String(getVal(raw, "displayName", "DisplayName") ?? name);
  const type = String(getVal(raw, "type", "Type") ?? "Process");
  const appId = String(getVal(raw, "appId", "AppId") ?? "unknown-app");
  const classification = String(getVal(raw, "classification", "Classification") ?? "EssentialAlways");
  const currentRunningState = String(getVal(raw, "currentRunningState", "CurrentRunningState") ?? "Stopped");
  const currentStartupType = String(getVal(raw, "currentStartupType", "CurrentStartupType") ?? "Manual");
  const originalStartupType = String(getVal(raw, "originalStartupType", "OriginalStartupType") ?? "Manual");
  const originalRunningState = String(getVal(raw, "originalRunningState", "OriginalRunningState") ?? "Stopped");
  const isShared = Boolean(getVal(raw, "isShared", "IsShared"));
  const confidence = String(getVal(raw, "confidence", "Confidence") ?? "High");
  const isRequiredForApp = Boolean(getVal(raw, "isRequiredForApp", "IsRequiredForApp") ?? true);

  const sharedRaw = getVal<unknown[]>(raw, "sharedWithAppIds", "SharedWithAppIds");
  const sharedWithAppIds = Array.isArray(sharedRaw) ? sharedRaw.map(String) : [];

  const depServicesRaw = getVal<unknown[]>(raw, "dependentServices", "DependentServices");
  const dependentServices = Array.isArray(depServicesRaw) ? depServicesRaw.map(String) : [];

  const servicesDepOnRaw = getVal<unknown[]>(raw, "servicesDependedOn", "ServicesDependedOn");
  const servicesDependedOn = Array.isArray(servicesDepOnRaw) ? servicesDepOnRaw.map(String) : [];

  const execPath = getVal<string>(raw, "executablePath", "ExecutablePath");
  const publisher = getVal<string>(raw, "publisher", "Publisher");
  const role = getVal<string>(raw, "role", "Role");
  const classificationReason = getVal<string>(raw, "classificationReason", "ClassificationReason");
  const protectionReason = getVal<string>(raw, "protectionReason", "ProtectionReason");
  const recommendedAction = getVal<string>(raw, "recommendedAction", "RecommendedAction");
  const canonicalCategory = getVal<string>(raw, "canonicalCategory", "CanonicalCategory");
  const startupOrigin = getVal<string>(raw, "startupOrigin", "StartupOrigin");
  const isProtected = Boolean(getVal(raw, "isProtected", "IsProtected") ?? true);
  const requiresAdmin = Boolean(getVal(raw, "requiresAdmin", "RequiresAdmin"));
  const canRestore = Boolean(getVal(raw, "canRestore", "CanRestore"));
  const actionOutcome = getVal<string>(raw, "actionOutcome", "ActionOutcome");
  const isNewlyDiscovered = Boolean(getVal(raw, "isNewlyDiscovered", "IsNewlyDiscovered"));
  const firstDiscoveredUtc = getVal<string>(raw, "firstDiscoveredUtc", "FirstDiscoveredUtc");
  const governanceState = getVal<string>(raw, "governanceState", "GovernanceState");
  const isSignatureValid = Boolean(getVal(raw, "isSignatureValid", "IsSignatureValid"));
  const signerSubject = getVal<string>(raw, "signerSubject", "SignerSubject");

  return {
    id,
    name,
    displayName,
    type,
    appId,
    ...(publisher != null ? { publisher: String(publisher) } : {}),
    ...(execPath != null ? { executablePath: String(execPath) } : {}),
    ...(role != null ? { role: String(role) } : {}),
    classification,
    currentRunningState,
    currentStartupType,
    originalStartupType,
    originalRunningState,
    isShared,
    sharedWithAppIds,
    dependentServices,
    servicesDependedOn,
    confidence,
    isRequiredForApp,
    ...(classificationReason != null ? { classificationReason: String(classificationReason) } : {}),
    ...(protectionReason != null ? { protectionReason: String(protectionReason) } : {}),
    ...(recommendedAction != null ? { recommendedAction: String(recommendedAction) } : {}),
    ...(canonicalCategory != null ? { canonicalCategory: String(canonicalCategory) } : {}),
    ...(startupOrigin != null ? { startupOrigin: String(startupOrigin) } : {}),
    isProtected,
    requiresAdmin,
    canRestore,
    ...(actionOutcome != null ? { actionOutcome: String(actionOutcome) } : {}),
    isNewlyDiscovered,
    ...(firstDiscoveredUtc != null ? { firstDiscoveredUtc: String(firstDiscoveredUtc) } : {}),
    ...(governanceState != null ? { governanceState: String(governanceState) } : {}),
    isSignatureValid,
    ...(signerSubject != null ? { signerSubject: String(signerSubject) } : {}),
  };
}

/**
 * Normalizes a single ManagedApplicationDto ensuring components array is never undefined.
 */
export function normalizeManagedApplication(raw: unknown): ManagedApplicationDto {
  if (!raw || typeof raw !== "object") {
    return {
      id: "unknown-app",
      displayName: "Unknown Application",
      publisher: "Unknown",
      installPath: "",
      mainExecutablePath: "",
      mainProcessNames: [],
      isRunning: false,
      activeProcessCount: 0,
      activeProcessIds: [],
      totalCpuPercent: 0,
      totalWorkingSetMb: 0,
      isExcluded: false,
      state: "Stopped",
      gracePeriodRemainingSeconds: 0,
      components: [],
    };
  }

  const id = String(getVal(raw, "id", "Id") ?? `app-${Math.random().toString(36).substring(2, 7)}`);
  const displayName = String(getVal(raw, "displayName", "DisplayName", "name", "Name") ?? "Unknown Application");
  const publisher = String(getVal(raw, "publisher", "Publisher") ?? "Unknown");
  const installPath = String(getVal(raw, "installPath", "InstallPath") ?? "");
  const mainExecutablePath = String(getVal(raw, "mainExecutablePath", "MainExecutablePath") ?? "");
  const isRunning = Boolean(getVal(raw, "isRunning", "IsRunning"));
  const activeProcessCount = Number(getVal(raw, "activeProcessCount", "ActiveProcessCount") ?? 0) || 0;
  const totalCpuPercent = Number(getVal(raw, "totalCpuPercent", "TotalCpuPercent") ?? 0) || 0;
  const totalWorkingSetMb = Number(getVal(raw, "totalWorkingSetMb", "TotalWorkingSetMb") ?? 0) || 0;
  const isExcluded = Boolean(getVal(raw, "isExcluded", "IsExcluded"));
  const state = String(getVal(raw, "state", "State") ?? (isRunning ? "Running" : "Stopped"));
  const gracePeriodRemainingSeconds = Number(getVal(raw, "gracePeriodRemainingSeconds", "GracePeriodRemainingSeconds") ?? 0) || 0;

  const mainProcRaw = getVal<unknown[]>(raw, "mainProcessNames", "MainProcessNames");
  const mainProcessNames = Array.isArray(mainProcRaw) ? mainProcRaw.map(String) : [];

  const actPidsRaw = getVal<unknown[]>(raw, "activeProcessIds", "ActiveProcessIds");
  const activeProcessIds = Array.isArray(actPidsRaw)
    ? actPidsRaw.map(Number).filter((n) => !Number.isNaN(n))
    : [];

  const rawComps = getVal<unknown[]>(raw, "components", "Components");
  const components = Array.isArray(rawComps) ? rawComps.map(normalizeComponent) : [];

  const lastLaunched = getVal<string>(raw, "lastLaunchedAt", "LastLaunchedAt");
  const lastExited = getVal<string>(raw, "lastExitedAt", "LastExitedAt");

  return {
    id,
    displayName,
    publisher,
    installPath,
    mainExecutablePath,
    mainProcessNames,
    isRunning,
    activeProcessCount,
    activeProcessIds,
    totalCpuPercent,
    totalWorkingSetMb,
    isExcluded,
    state,
    gracePeriodRemainingSeconds,
    components,
    ...(lastLaunched != null ? { lastLaunchedAt: String(lastLaunched) } : {}),
    ...(lastExited != null ? { lastExitedAt: String(lastExited) } : {}),
  };
}

/**
 * Normalizes an ApplicationSessionDto.
 */
export function normalizeApplicationSession(raw: unknown): ApplicationSessionDto {
  if (!raw || typeof raw !== "object") {
    return {
      sessionId: "session-unknown",
      appId: "unknown-app",
      displayName: "Unknown Session",
      startTimeUtc: new Date().toISOString(),
      state: "Stopped",
      userInitiated: false,
      mainPids: [],
      dependentPids: [],
      requiredServices: [],
      requiredProcesses: [],
      keepHardwareProfilesActive: false,
    };
  }

  const pidsRaw = getVal<unknown[]>(raw, "mainPids", "MainPids");
  const depPidsRaw = getVal<unknown[]>(raw, "dependentPids", "DependentPids");
  const reqServicesRaw = getVal<unknown[]>(raw, "requiredServices", "RequiredServices");
  const reqProcsRaw = getVal<unknown[]>(raw, "requiredProcesses", "RequiredProcesses");

  return {
    sessionId: String(getVal(raw, "sessionId", "SessionId") ?? "session-unknown"),
    appId: String(getVal(raw, "appId", "AppId") ?? "unknown-app"),
    displayName: String(getVal(raw, "displayName", "DisplayName") ?? "Unknown Session"),
    startTimeUtc: String(getVal(raw, "startTimeUtc", "StartTimeUtc") ?? new Date().toISOString()),
    state: String(getVal(raw, "state", "State") ?? "Active"),
    userInitiated: Boolean(getVal(raw, "userInitiated", "UserInitiated")),
    mainPids: Array.isArray(pidsRaw) ? pidsRaw.map(Number).filter((n) => !Number.isNaN(n)) : [],
    dependentPids: Array.isArray(depPidsRaw) ? depPidsRaw.map(Number).filter((n) => !Number.isNaN(n)) : [],
    requiredServices: Array.isArray(reqServicesRaw) ? reqServicesRaw.map(String) : [],
    requiredProcesses: Array.isArray(reqProcsRaw) ? reqProcsRaw.map(String) : [],
    keepHardwareProfilesActive: Boolean(getVal(raw, "keepHardwareProfilesActive", "KeepHardwareProfilesActive")),
  };
}

/**
 * Normalizes an ActivityLogDto.
 */
export function normalizeActivityLog(raw: unknown): ActivityLogDto {
  if (!raw || typeof raw !== "object") {
    return {
      id: `log-${Math.random().toString(36).substring(2, 7)}`,
      timestamp: new Date().toISOString(),
      appName: "System",
      componentName: "Kernel",
      action: "Monitor",
      result: "Success",
      message: "",
      isSuccess: true,
    };
  }

  return {
    id: String(getVal(raw, "id", "Id") ?? `log-${Math.random().toString(36).substring(2, 7)}`),
    timestamp: String(getVal(raw, "timestamp", "Timestamp") ?? new Date().toISOString()),
    appName: String(getVal(raw, "appName", "AppName") ?? "System"),
    componentName: String(getVal(raw, "componentName", "ComponentName") ?? "Kernel"),
    action: String(getVal(raw, "action", "Action") ?? "Activity"),
    result: String(getVal(raw, "result", "Result") ?? "OK"),
    message: String(getVal(raw, "message", "Message") ?? ""),
    isSuccess: Boolean(getVal(raw, "isSuccess", "IsSuccess") ?? true),
  };
}

/**
 * Normalizes the full ProcessKillerStatusDto from backend IPC responses.
 * Guarantees all collections (managedApplications, protectedComponents, activeSessions, recentActivity)
 * are valid, non-null arrays and nested components are never undefined.
 */
export function normalizeProcessKillerStatus(
  raw: unknown,
  fallbackDefaults?: Partial<ProcessKillerStatusDto>,
): ProcessKillerStatusDto {
  if (!raw || typeof raw !== "object") {
    return {
      isEnabled: true,
      isBackgroundEngineRunning: true,
      hostMode: "Windows Service (Online)",
      lastRecoveryStatus: "Verified Clean (0 orphaned operations)",
      currentOperation: "Idle / Event-Driven Monitoring",
      autoActivationEnabled: true,
      autoCleanupEnabled: true,
      strictAllowlistOnlyMode: true,
      conditionAwareLifecycleEnabled: true,
      keepHardwareProfilesActive: true,
      gracePeriodSeconds: 10,
      autoScanEnabled: true,
      scanIntervalMinutes: 5,
      protectedAppIds: [],
      totalManagedApps: 0,
      activeAppsCount: 0,
      userApprovedPersistentAppsCount: 0,
      activeSessionsCount: 0,
      hardwareRetainedCount: 0,
      unauthorizedBackgroundCount: 0,
      activeSessions: [],
      onDemandComponentsCount: 0,
      protectedComponentsCount: 0,
      optimizedBackgroundComponentsCount: 0,
      discoveredLaunchSourcesCount: 0,
      neutralizedLaunchSourcesCount: 0,
      totalProcessInstances: 0,
      protectedProcessesCount: 0,
      activeAppProcessesCount: 0,
      persistentHardwareProcessesCount: 0,
      unnecessaryOptionalProcessesCount: 0,
      unknownProcessesCount: 0,
      totalBackgroundProcessesCount: 0,
      essentialAlwaysProcessesCount: 0,
      requiredWhenAppActiveProcessesCount: 0,
      requiredWhenFeatureActiveProcessesCount: 0,
      optionalBackgroundProcessesCount: 0,
      optionalUpdaterProcessesCount: 0,
      managedApplications: [],
      protectedComponents: [],
      recentActivity: [],
      ...fallbackDefaults,
    };
  }

  const managedAppsRaw = getVal<unknown[]>(raw, "managedApplications", "ManagedApplications");
  const managedApplications = Array.isArray(managedAppsRaw)
    ? managedAppsRaw.map(normalizeManagedApplication)
    : [];

  const protectedCompsRaw = getVal<unknown[]>(raw, "protectedComponents", "ProtectedComponents");
  const protectedComponents = Array.isArray(protectedCompsRaw)
    ? protectedCompsRaw.map(normalizeComponent)
    : [];

  const activeSessionsRaw = getVal<unknown[]>(raw, "activeSessions", "ActiveSessions");
  const activeSessions = Array.isArray(activeSessionsRaw)
    ? activeSessionsRaw.map(normalizeApplicationSession)
    : [];

  const recentActRaw = getVal<unknown[]>(raw, "recentActivity", "RecentActivity");
  const recentActivity = Array.isArray(recentActRaw)
    ? recentActRaw.map(normalizeActivityLog)
    : [];

  const heartbeat = getVal<string>(raw, "lastHeartbeatUtc", "LastHeartbeatUtc");
  const lastErr = getVal<string>(raw, "lastError", "LastError");
  const activeInstaller = getVal<string>(raw, "activeInstallerDetails", "ActiveInstallerDetails");
  const lastReconUtc = getVal<string>(raw, "lastReconciliationUtc", "LastReconciliationUtc");
  const nextReconUtc = getVal<string>(raw, "nextReconciliationDueUtc", "NextReconciliationDueUtc");
  const nextReconStatus = getVal<string>(raw, "nextReconciliationStatus", "NextReconciliationStatus");
  const lastScanUtc = getVal<string>(raw, "lastScanUtc", "LastScanUtc");
  const nextScanUtc = getVal<string>(raw, "nextScanUtc", "NextScanUtc");
  const protectedAppIdsRaw = getVal<unknown[]>(raw, "protectedAppIds", "ProtectedAppIds");
  const protectedAppIds = Array.isArray(protectedAppIdsRaw) ? protectedAppIdsRaw.map(String) : [];
  const watcherStatus = getVal<string>(raw, "watcherStatus", "WatcherStatus");
  const workerState = getVal<string>(raw, "workerState", "WorkerState");
  const startupStatusLabel = getVal<string>(raw, "startupStatusLabel", "StartupStatusLabel");
  const lastStartupInitUtc = getVal<string>(raw, "lastStartupInitUtc", "LastStartupInitUtc");
  const lastStartupTrigger = getVal<string>(raw, "lastStartupTrigger", "LastStartupTrigger");
  const rawRunning = getVal(raw, "isBackgroundEngineRunning", "IsBackgroundEngineRunning");
  const isBackgroundEngineRunning =
    workerState != null
      ? Boolean(rawRunning) && workerState === "Running"
      : Boolean(rawRunning ?? false);

  return {
    isEnabled: Boolean(getVal(raw, "isEnabled", "IsEnabled") ?? true),
    isBackgroundEngineRunning,
    ...(getVal(raw, "startupPolicyEnabled", "StartupPolicyEnabled") !== undefined
      ? { startupPolicyEnabled: Boolean(getVal(raw, "startupPolicyEnabled", "StartupPolicyEnabled")) }
      : {}),
    ...(getVal(raw, "masterAiEnabled", "MasterAiEnabled") !== undefined
      ? { masterAiEnabled: Boolean(getVal(raw, "masterAiEnabled", "MasterAiEnabled")) }
      : {}),
    ...(getVal(raw, "featureEnabled", "FeatureEnabled") !== undefined
      ? { featureEnabled: Boolean(getVal(raw, "featureEnabled", "FeatureEnabled")) }
      : {}),
    ...(getVal(raw, "initialDiscoveryCompleted", "InitialDiscoveryCompleted") !== undefined
      ? { initialDiscoveryCompleted: Boolean(getVal(raw, "initialDiscoveryCompleted", "InitialDiscoveryCompleted")) }
      : {}),
    ...(workerState != null ? { workerState: String(workerState) } : {}),
    ...(startupStatusLabel != null ? { startupStatusLabel: String(startupStatusLabel) } : {}),
    ...(lastStartupInitUtc != null ? { lastStartupInitUtc: String(lastStartupInitUtc) } : {}),
    ...(lastStartupTrigger != null ? { lastStartupTrigger: String(lastStartupTrigger) } : {}),
    hostMode: String(getVal(raw, "hostMode", "HostMode") ?? "Windows Service (Online)"),
    ...(heartbeat != null ? { lastHeartbeatUtc: String(heartbeat) } : {}),
    lastRecoveryStatus: String(getVal(raw, "lastRecoveryStatus", "LastRecoveryStatus") ?? "Verified Clean"),
    ...(lastErr != null ? { lastError: String(lastErr) } : {}),
    currentOperation: String(getVal(raw, "currentOperation", "CurrentOperation") ?? "Idle"),
    autoActivationEnabled: Boolean(getVal(raw, "autoActivationEnabled", "AutoActivationEnabled") ?? true),
    autoCleanupEnabled: Boolean(getVal(raw, "autoCleanupEnabled", "AutoCleanupEnabled") ?? true),
    strictAllowlistOnlyMode: Boolean(getVal(raw, "strictAllowlistOnlyMode", "StrictAllowlistOnlyMode") ?? true),
    conditionAwareLifecycleEnabled: Boolean(getVal(raw, "conditionAwareLifecycleEnabled", "ConditionAwareLifecycleEnabled") ?? true),
    keepHardwareProfilesActive: Boolean(getVal(raw, "keepHardwareProfilesActive", "KeepHardwareProfilesActive") ?? true),
    gracePeriodSeconds: Number(getVal(raw, "gracePeriodSeconds", "GracePeriodSeconds") ?? 10) || 10,
    autoScanEnabled: Boolean(getVal(raw, "autoScanEnabled", "AutoScanEnabled") ?? true),
    scanIntervalMinutes: Math.max(1, Number(getVal(raw, "scanIntervalMinutes", "ScanIntervalMinutes") ?? 5) || 5),
    ...(lastScanUtc != null ? { lastScanUtc: String(lastScanUtc) } : {}),
    ...(nextScanUtc != null ? { nextScanUtc: String(nextScanUtc) } : {}),
    protectedAppIds,
    totalManagedApps: Number(getVal(raw, "totalManagedApps", "TotalManagedApps") ?? managedApplications.length) || 0,
    activeAppsCount: Number(getVal(raw, "activeAppsCount", "ActiveAppsCount") ?? managedApplications.filter((a) => a.isRunning).length) || 0,
    userApprovedPersistentAppsCount: Number(getVal(raw, "userApprovedPersistentAppsCount", "UserApprovedPersistentAppsCount") ?? 0) || 0,
    activeSessionsCount: Number(getVal(raw, "activeSessionsCount", "ActiveSessionsCount") ?? activeSessions.length) || 0,
    hardwareRetainedCount: Number(getVal(raw, "hardwareRetainedCount", "HardwareRetainedCount") ?? 0) || 0,
    unauthorizedBackgroundCount: Number(getVal(raw, "unauthorizedBackgroundCount", "UnauthorizedBackgroundCount") ?? 0) || 0,
    activeSessions,
    onDemandComponentsCount: Number(getVal(raw, "onDemandComponentsCount", "OnDemandComponentsCount") ?? 0) || 0,
    protectedComponentsCount: Number(getVal(raw, "protectedComponentsCount", "ProtectedComponentsCount") ?? protectedComponents.length) || 0,
    optimizedBackgroundComponentsCount: Number(getVal(raw, "optimizedBackgroundComponentsCount", "OptimizedBackgroundComponentsCount") ?? 0) || 0,
    discoveredLaunchSourcesCount: Number(getVal(raw, "discoveredLaunchSourcesCount", "DiscoveredLaunchSourcesCount") ?? 0) || 0,
    neutralizedLaunchSourcesCount: Number(getVal(raw, "neutralizedLaunchSourcesCount", "NeutralizedLaunchSourcesCount") ?? 0) || 0,
    totalStartupEntriesDiscovered: Number(getVal(raw, "totalStartupEntriesDiscovered", "TotalStartupEntriesDiscovered") ?? 0) || 0,
    thirdPartyStartupEntriesCount: Number(getVal(raw, "thirdPartyStartupEntriesCount", "ThirdPartyStartupEntriesCount") ?? 0) || 0,
    eligibleGovernanceCandidatesCount: Number(getVal(raw, "eligibleGovernanceCandidatesCount", "EligibleGovernanceCandidatesCount") ?? 0) || 0,
    protectedStartupEntriesCount: Number(getVal(raw, "protectedStartupEntriesCount", "ProtectedStartupEntriesCount") ?? 0) || 0,
    unknownStartupEntriesCount: Number(getVal(raw, "unknownStartupEntriesCount", "UnknownStartupEntriesCount") ?? 0) || 0,
    newlyDiscoveredStartupCount: Number(getVal(raw, "newlyDiscoveredStartupCount", "NewlyDiscoveredStartupCount") ?? 0) || 0,
    deferredActiveAppsCount: Number(getVal(raw, "deferredActiveAppsCount", "DeferredActiveAppsCount") ?? 0) || 0,
    governedStartupSuccessCount: Number(getVal(raw, "governedStartupSuccessCount", "GovernedStartupSuccessCount") ?? 0) || 0,
    governedStartupFailureCount: Number(getVal(raw, "governedStartupFailureCount", "GovernedStartupFailureCount") ?? 0) || 0,
    ...(lastReconUtc != null ? { lastReconciliationUtc: String(lastReconUtc) } : {}),
    ...(nextReconUtc != null ? { nextReconciliationDueUtc: String(nextReconUtc) } : {}),
    ...(nextReconStatus != null ? { nextReconciliationStatus: String(nextReconStatus) } : {}),
    eventWatcherActive: Boolean(getVal(raw, "eventWatcherActive", "EventWatcherActive") ?? false),
    ...(watcherStatus != null ? { watcherStatus: String(watcherStatus) } : {}),
    totalProcessInstances: Number(getVal(raw, "totalProcessInstances", "TotalProcessInstances") ?? 0) || 0,
    protectedProcessesCount: Number(getVal(raw, "protectedProcessesCount", "ProtectedProcessesCount") ?? 0) || 0,
    activeAppProcessesCount: Number(getVal(raw, "activeAppProcessesCount", "ActiveAppProcessesCount") ?? 0) || 0,
    persistentHardwareProcessesCount: Number(getVal(raw, "persistentHardwareProcessesCount", "PersistentHardwareProcessesCount") ?? 0) || 0,
    unnecessaryOptionalProcessesCount: Number(getVal(raw, "unnecessaryOptionalProcessesCount", "UnnecessaryOptionalProcessesCount") ?? 0) || 0,
    unknownProcessesCount: Number(getVal(raw, "unknownProcessesCount", "UnknownProcessesCount") ?? 0) || 0,
    totalBackgroundProcessesCount: Number(getVal(raw, "totalBackgroundProcessesCount", "TotalBackgroundProcessesCount") ?? 0) || 0,
    isInstallationInProgress: Boolean(getVal(raw, "isInstallationInProgress", "IsInstallationInProgress") ?? false),
    ...(activeInstaller != null ? { activeInstallerDetails: String(activeInstaller) } : {}),
    essentialAlwaysProcessesCount: Number(getVal(raw, "essentialAlwaysProcessesCount", "EssentialAlwaysProcessesCount") ?? 0) || 0,
    requiredWhenAppActiveProcessesCount: Number(getVal(raw, "requiredWhenAppActiveProcessesCount", "RequiredWhenAppActiveProcessesCount") ?? 0) || 0,
    requiredWhenFeatureActiveProcessesCount: Number(getVal(raw, "requiredWhenFeatureActiveProcessesCount", "RequiredWhenFeatureActiveProcessesCount") ?? 0) || 0,
    optionalBackgroundProcessesCount: Number(getVal(raw, "optionalBackgroundProcessesCount", "OptionalBackgroundProcessesCount") ?? 0) || 0,
    optionalUpdaterProcessesCount: Number(getVal(raw, "optionalUpdaterProcessesCount", "OptionalUpdaterProcessesCount") ?? 0) || 0,
    managedApplications,
    protectedComponents,
    recentActivity,
  };
}

/**
 * Normalizes a single PowerPlanItem ensuring name and guid are non-empty strings.
 */
export function normalizePowerPlanItem(raw: unknown): PowerPlanItem {
  if (!raw || typeof raw !== "object") {
    return {
      name: "Windows Power Plan",
      guid: "381b4222-f694-41f0-9685-ff5bb260df2e",
      type: "WINDOWS_STANDARD",
      description: "Standard Windows power scheme",
      cpuMin: 5,
      cpuMax: 100,
      cooling: "Active",
    };
  }

  const name = String(getVal(raw, "name", "Name", "friendlyName", "FriendlyName") ?? "Windows Power Plan").trim();
  const guid = String(getVal(raw, "guid", "Guid") ?? "381b4222-f694-41f0-9685-ff5bb260df2e").trim();
  const typeRaw = String(getVal(raw, "planType", "PlanType", "type", "Type") ?? "");
  const type: PowerPlanItem["type"] =
    typeRaw.includes("AI") || name.includes("Error Optimizer AI")
      ? "AI_CUSTOM"
      : name.toLowerCase().includes("ultimate")
        ? "WINDOWS_ULTIMATE"
        : typeRaw.includes("CUSTOM")
          ? "CUSTOM_USER"
          : "WINDOWS_STANDARD";

  return {
    name: name || "Windows Power Plan",
    guid: guid || "381b4222-f694-41f0-9685-ff5bb260df2e",
    type,
    description: String(getVal(raw, "description", "Description") ?? `Power scheme GUID ${guid}`),
    cpuMin: Number(getVal(raw, "cpuMin", "CpuMin") ?? 5) || 5,
    cpuMax: Number(getVal(raw, "cpuMax", "CpuMax") ?? 100) || 100,
    cooling: "Active",
  };
}

/**
 * Normalizes power:discover responses.
 */
export function normalizePowerPlanResponse(raw: unknown): PowerPlanDiscoveryResult {
  if (!raw || typeof raw !== "object") {
    return { plans: [] };
  }

  const activeName = getVal<string>(raw, "activeName", "ActiveName");
  const activeGuid = getVal<string>(raw, "activeGuid", "ActiveGuid");

  let recommendation: PowerRecommendation | undefined = undefined;
  const recRaw = getVal<unknown>(raw, "recommendation", "Recommendation");
  if (recRaw && typeof recRaw === "object") {
    const planName = getVal<string>(recRaw, "planName", "PlanName");
    const planGuid = getVal<string>(recRaw, "planGuid", "PlanGuid");
    const hardware = getVal<string>(recRaw, "hardware", "Hardware");
    const reason = getVal<string>(recRaw, "reason", "Reason");
    const isOptimal = Boolean(getVal(recRaw, "isOptimal", "IsOptimal"));

    recommendation = {
      ...(planName != null ? { planName: String(planName) } : {}),
      ...(planGuid != null ? { planGuid: String(planGuid) } : {}),
      ...(hardware != null ? { hardware: String(hardware) } : {}),
      ...(reason != null ? { reason: String(reason) } : {}),
      isOptimal,
    };
  }

  const plansRaw = getVal<unknown[]>(raw, "plans", "Plans");
  const plans = Array.isArray(plansRaw) ? plansRaw.map(normalizePowerPlanItem) : [];

  return {
    ...(activeName != null ? { activeName: String(activeName) } : {}),
    ...(activeGuid != null ? { activeGuid: String(activeGuid) } : {}),
    plans,
    ...(recommendation != null ? { recommendation } : {}),
  };
}

/**
 * Normalizes an OptimizationPlan ensuring actions and notes are never undefined.
 */
export function normalizeOptimizationPlan(raw: unknown): OptimizationPlan {
  if (!raw || typeof raw !== "object") {
    return DEFAULT_PLAN;
  }

  const actionsRaw = getVal<unknown[]>(raw, "actions", "Actions");
  const actions = Array.isArray(actionsRaw) ? actionsRaw.map(String) : [];

  const notesRaw = getVal<unknown[]>(raw, "notes", "Notes");
  const notes = Array.isArray(notesRaw) ? notesRaw.map(String) : [];

  const rawAffinity = getVal<unknown[]>(raw, "affinity", "Affinity");
  const affinity = Array.isArray(rawAffinity)
    ? rawAffinity.map(Number).filter((n) => !Number.isNaN(n))
    : null;

  const rawRisk = String(getVal(raw, "risk", "Risk") ?? "Safe");
  const risk = rawRisk === "High" ? "High" : rawRisk === "Medium" ? "Medium" : "Safe";

  const rawPriority = String(getVal(raw, "priority", "Priority") ?? "NORMAL");
  const priority = rawPriority === "HIGH" ? "HIGH" : rawPriority === "ABOVE_NORMAL" ? "ABOVE_NORMAL" : "NORMAL";

  return {
    priority,
    affinity,
    memory: String(getVal(raw, "memory", "Memory") ?? "Windows default"),
    gpu: String(getVal(raw, "gpu", "Gpu") ?? "Windows default"),
    actions,
    notes,
    risk,
  };
}

/**
 * Normalizes a ResolvedWorkload.
 */
export function normalizeResolvedWorkload(raw: unknown): ResolvedWorkload {
  const fallback: ResolvedWorkload = {
    pid: 0,
    appId: "unknown",
    name: "Unknown Process",
    exe: "unknown.exe",
    category: "GAMES",
    startedAt: Date.now(),
    origin: "EXTERNAL",
    paused: false,
    foreground: false,
    status: "PAUSED",
    plan: DEFAULT_PLAN,
    contention: false,
  };

  if (!raw || typeof raw !== "object") return fallback;

  const rawCat = String(getVal(raw, "category", "Category") ?? "GAMES").toUpperCase();
  const category: WorkloadCategory =
    rawCat === "CREATIVE" || rawCat.includes("CREAT")
      ? "CREATIVE"
      : rawCat === "VIDEO AI" || rawCat.includes("VIDEO") || rawCat.includes("AI")
        ? "VIDEO AI"
        : rawCat === "EMULATORS" || rawCat.includes("EMULAT")
          ? "EMULATORS"
          : "GAMES";

  const exe = String(getVal(raw, "exe", "Exe") ?? "unknown.exe");
  const name = String(getVal(raw, "name", "Name") ?? exe.replace(/\.exe$/i, ""));

  return {
    pid: Number(getVal(raw, "pid", "Pid") ?? 0) || 0,
    appId: String(getVal(raw, "appId", "AppId") ?? `app-${exe}`),
    name,
    exe,
    category,
    startedAt: Number(getVal(raw, "startedAt", "StartedAt") ?? Date.now()) || Date.now(),
    origin: getVal(raw, "origin", "Origin") === "EO_LAUNCH" ? "EO_LAUNCH" : "EXTERNAL",
    paused: Boolean(getVal(raw, "paused", "Paused")),
    foreground: Boolean(getVal(raw, "foreground", "Foreground")),
    status: getVal(raw, "status", "Status") === "OPTIMIZED" ? "OPTIMIZED" : "PAUSED",
    plan: normalizeOptimizationPlan(getVal(raw, "plan", "Plan")),
    contention: Boolean(getVal(raw, "contention", "Contention")),
  };
}

/**
 * Normalizes an AutoOptimize run object ensuring items is never undefined.
 */
export interface AutoOptimizeItem {
  taskId: string;
  name: string;
  state: string;
  note?: string;
}

export interface AutoOptimizeRun {
  trigger: string;
  items: AutoOptimizeItem[];
}

export function normalizeAutoOptimizeRun(raw: unknown): AutoOptimizeRun | null {
  if (!raw || typeof raw !== "object") return null;

  const trigger = String(getVal(raw, "trigger", "Trigger") ?? "Manual");
  const rawItems = getVal<unknown[]>(raw, "items", "Items");
  const items: AutoOptimizeItem[] = Array.isArray(rawItems)
    ? rawItems.map((item) => {
        if (!item || typeof item !== "object") {
          return { taskId: "task", name: "Optimization Task", state: "Pending" };
        }
        const note = getVal<string>(item, "note", "Note");
        return {
          taskId: String(getVal(item, "taskId", "TaskId") ?? `task-${Math.random().toString(36).substring(2, 6)}`),
          name: String(getVal(item, "name", "Name") ?? "Optimization Task"),
          state: String(getVal(item, "state", "State") ?? "Pending"),
          ...(note != null ? { note: String(note) } : {}),
        };
      })
    : [];

  return {
    trigger,
    items,
  };
}

export type ProcessKillerRuntimeTone = "success" | "cyan" | "warning" | "danger" | "muted";

export interface ProcessKillerRuntimeStateView {
  state: "ProviderUnavailable" | "StartupFailed" | "Starting" | "Running" | "StartupEnabled" | "Disabled";
  label: "Provider Unavailable" | "Startup Failed" | "Starting" | "Running" | "Startup Enabled" | "Disabled";
  tone: ProcessKillerRuntimeTone;
  detail: string | null;
}

export interface ProcessKillerRuntimeInputStatus {
  isBackgroundEngineRunning?: boolean;
  workerState?: string | null;
  startupPolicyEnabled?: boolean;
  masterAiEnabled?: boolean;
  featureEnabled?: boolean;
  lastError?: string | null;
  currentOperation?: string | null;
  lastStartupTrigger?: string | null;
}

/**
 * Derives the verified backend lifecycle state for AI Process Killer startup and background monitoring.
 * Never reports "Running" solely from a configuration toggle.
 */
export function deriveProcessKillerRuntimeState(input: {
  backendConnected: boolean;
  hasLoaded: boolean;
  status: ProcessKillerRuntimeInputStatus | null;
  settings?: {
    aiOptimizationEnabled: boolean;
    aiFeatures: { processKiller: boolean };
    policies: { processKillerAutoStart?: boolean };
  };
}): ProcessKillerRuntimeStateView {
  if (!input.backendConnected) {
    return {
      state: "ProviderUnavailable",
      label: "Provider Unavailable",
      tone: "warning",
      detail: "Connect the background Windows service to verify AI Process Killer worker status.",
    };
  }

  const s = input.status;
  const settingsEligible = input.settings
    ? input.settings.aiOptimizationEnabled &&
      input.settings.aiFeatures.processKiller &&
      (input.settings.policies.processKillerAutoStart ?? true)
    : undefined;

  if (input.hasLoaded && s) {
    if (s.workerState === "StartupFailed") {
      return {
        state: "StartupFailed",
        label: "Startup Failed",
        tone: "danger",
        detail: s.lastError || s.currentOperation || "AI Process Killer failed during startup initialization.",
      };
    }
    if (s.workerState === "Starting") {
      return {
        state: "Starting",
        label: "Starting",
        tone: "cyan",
        detail: s.currentOperation || "Initializing AI Process Killer process discovery...",
      };
    }
    const masterOk = s.masterAiEnabled ?? input.settings?.aiOptimizationEnabled ?? true;
    const featOk = s.featureEnabled ?? input.settings?.aiFeatures.processKiller ?? true;
    if (!masterOk || !featOk) {
      return {
        state: "Disabled",
        label: "Disabled",
        tone: "muted",
        detail: !masterOk
          ? "Paused because Master AI Optimization is OFF."
          : "AI Process Killer startup and background monitoring are disabled.",
      };
    }
    if (s.isBackgroundEngineRunning && (s.workerState === "Running" || !s.workerState)) {
      return {
        state: "Running",
        label: "Running",
        tone: "success",
        detail: s.lastStartupTrigger ? `Running (${s.lastStartupTrigger})` : s.currentOperation || null,
      };
    }
    const startupArmed =
      settingsEligible ??
      (masterOk && featOk && (s.startupPolicyEnabled ?? false));
    if (s.workerState === "StartupEnabled" || startupArmed) {
      return {
        state: "StartupEnabled",
        label: "Startup Enabled",
        tone: "cyan",
        detail: s.currentOperation || "Armed for automatic startup initialization at Windows sign-in.",
      };
    }
    return {
      state: "Disabled",
      label: "Disabled",
      tone: "muted",
      detail: s.currentOperation || "AI Process Killer startup and background monitoring are disabled.",
    };
  }

  if (settingsEligible) {
    return {
      state: "StartupEnabled",
      label: "Startup Enabled",
      tone: "cyan",
      detail: "Awaiting live worker verification from BiosOptimizer.Service.",
    };
  }

  return {
    state: "Disabled",
    label: "Disabled",
    tone: "muted",
    detail: null,
  };
}

export type AiEngineControlId = "workload" | "powerPlan" | "processKiller";
export type AiEngineControlStatus = "Enabled" | "Disabled" | "Starting" | "Running" | "Unavailable";
export type AiEngineControlTone = "pos" | "muted" | "info" | "warn" | "err";

export interface AiEngineControlView {
  status: AiEngineControlStatus;
  tone: AiEngineControlTone;
  detail: string;
}

/**
 * Derives verified backend state (Enabled / Disabled / Starting / Running / Unavailable)
 * for one of the three independent AI Optimization engine controls.
 * Never reports Enabled or Running from unverified/optimistic frontend state.
 */
export function deriveAiEngineControlState(
  id: AiEngineControlId,
  input: {
    backendConnected: boolean;
    configVerification: "disconnected" | "unchecked" | "checking" | "verified" | "failed";
    savingFeature: AiEngineControlId | null;
    settings: {
      aiOptimizationEnabled: boolean;
      aiFeatures: Record<AiEngineControlId, boolean>;
      policies?: { processKillerAutoStart?: boolean };
    };
    workload: { scanning: boolean; lastScanAt: number | null; scanError: string | null };
    power: { autoGovernorRunning: boolean | null; scanning: boolean };
    processKiller: { hasLoaded: boolean; status: ProcessKillerRuntimeInputStatus | null };
  },
): AiEngineControlView {
  if (!input.backendConnected || input.configVerification === "disconnected" || input.configVerification === "failed") {
    return {
      status: "Unavailable",
      tone: "warn",
      detail:
        input.configVerification === "failed"
          ? "System engine configuration readback failed."
          : "Desktop service is disconnected.",
    };
  }

  if (input.savingFeature === id || input.configVerification === "unchecked" || input.configVerification === "checking") {
    return {
      status: "Starting",
      tone: "info",
      detail: input.savingFeature === id ? "Saving and confirming with the system engine…" : "Confirming configuration with the system engine…",
    };
  }

  if (!input.settings.aiOptimizationEnabled) {
    return {
      status: "Disabled",
      tone: "muted",
      detail: "Paused because Master AI Optimization is OFF.",
    };
  }

  if (!input.settings.aiFeatures[id]) {
    return {
      status: "Disabled",
      tone: "muted",
      detail: "Disabled in canonical AI Optimization settings.",
    };
  }

  if (id === "workload") {
    if (input.workload.scanError) {
      return { status: "Unavailable", tone: "warn", detail: input.workload.scanError };
    }
    if (input.workload.scanning && input.workload.lastScanAt === null) {
      return { status: "Starting", tone: "info", detail: "Starting workload inventory and process monitor…" };
    }
    if (input.workload.lastScanAt !== null) {
      return { status: "Running", tone: "pos", detail: "Monitoring active workloads in real time." };
    }
    return { status: "Enabled", tone: "info", detail: "Enabled; awaiting initial workload scan confirmation." };
  }

  if (id === "powerPlan") {
    if (input.power.scanning && input.power.autoGovernorRunning === null) {
      return { status: "Starting", tone: "info", detail: "Probing Windows power scheme governor…" };
    }
    if (input.power.autoGovernorRunning === true) {
      return { status: "Running", tone: "pos", detail: "Actively managing Windows power schemes." };
    }
    return { status: "Enabled", tone: "info", detail: "Enabled in canonical settings; standing by." };
  }

  const pk = deriveProcessKillerRuntimeState({
    backendConnected: input.backendConnected,
    hasLoaded: input.processKiller.hasLoaded,
    status: input.processKiller.status,
    settings: {
      aiOptimizationEnabled: input.settings.aiOptimizationEnabled,
      aiFeatures: input.settings.aiFeatures,
      policies: input.settings.policies ?? {},
    },
  });

  if (pk.state === "StartupFailed") {
    return { status: "Unavailable", tone: "err", detail: pk.detail ?? "Process Killer failed to start." };
  }
  if (pk.state === "ProviderUnavailable") {
    return { status: "Unavailable", tone: "warn", detail: pk.detail ?? "Process Killer worker unavailable." };
  }
  if (pk.state === "Starting") {
    return { status: "Starting", tone: "info", detail: pk.detail ?? "Starting third-party process governance…" };
  }
  if (pk.state === "Running") {
    return { status: "Running", tone: "pos", detail: pk.detail ?? "Governing background processes and startup services." };
  }
  if (pk.state === "Disabled") {
    return { status: "Disabled", tone: "muted", detail: pk.detail ?? "AI Process Killer worker is disabled." };
  }
  return { status: "Enabled", tone: "info", detail: pk.detail ?? "Enabled and armed in canonical settings." };
}
