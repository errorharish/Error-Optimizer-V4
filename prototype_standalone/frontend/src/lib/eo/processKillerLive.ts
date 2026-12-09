// AI Process Killer — live backend view model (100% non-visual, no IPC).
// Normalizes the AdaptiveProcessManagerStatus / ApplicationSessionRecord / LifecycleAuditEvent DTOs
// from the AI Process Killer backend (PascalCase or camelCase keys, enums as names or indexes) and
// derives display rows. The frontend only labels backend decisions; it never decides what to stop.

/* ── Backend enums (order = C# declaration order, so numeric values map by index) ── */
export const COMPONENT_TYPES = ["WindowsService", "BackgroundProcess", "HelperProcess", "ScheduledTask", "StartupEntry"] as const;
export const COMPONENT_ROLES = [
  "RequiredRuntime", "OptionalBackground", "Updater", "Maintenance", "SharedDependency", "HardwareDependency", "HardwareAgent",
  "DeviceControlService", "ProfileService", "DpiService", "LightingService", "Telemetry", "CrashReporter", "Unknown",
] as const;
export const COMPONENT_CLASSIFICATIONS = ["Protected", "Active", "OnDemand", "Inactive", "Shared", "HardwareDependency", "Unknown", "BlockedBySafetyPolicy"] as const;
export const RUNNING_STATES = ["Running", "Stopped", "StartPending", "StopPending", "Paused", "Unavailable", "Unknown"] as const;
export const STARTUP_TYPES = ["Automatic", "AutomaticDelayedStart", "Manual", "Disabled", "Unknown"] as const;
export const CONFIDENCE = ["High", "Medium", "Low", "Unknown"] as const;
export const APP_STATES = ["Stopped", "Running", "GracePeriod"] as const;
export const SESSION_STATES = ["Active", "GracePeriod", "Ended", "UserStopped"] as const;
export const UNIVERSAL_CLASSES = [
  "WindowsCore", "DriverEssential", "SecurityEssential", "ActiveSessionDependency", "HardwareRetained",
  "InstallationProtected", "UserApprovedPersistent", "UnauthorizedBackground", "UnknownReviewRequired",
] as const;
export const CONDITION_CLASSES = ["EssentialAlways", "RequiredWhenApplicationActive", "RequiredWhenFeatureActive", "OptionalBackground", "OptionalUpdater"] as const;

export type ComponentType = (typeof COMPONENT_TYPES)[number];
export type ComponentRole = (typeof COMPONENT_ROLES)[number];
export type ComponentClassification = (typeof COMPONENT_CLASSIFICATIONS)[number];
export type RunningState = (typeof RUNNING_STATES)[number];
export type StartupType = (typeof STARTUP_TYPES)[number];
export type Confidence = (typeof CONFIDENCE)[number];
export type AppState = (typeof APP_STATES)[number];
export type SessionState = (typeof SESSION_STATES)[number];
export type UniversalClass = (typeof UNIVERSAL_CLASSES)[number];
export type ConditionClass = (typeof CONDITION_CLASSES)[number];

/* ── Normalized DTOs ── */
export interface PkComponent {
  id: string; name: string; displayName: string; type: ComponentType; role: ComponentRole; appId: string;
  executablePath: string | null; classification: ComponentClassification; runningState: RunningState;
  startupType: StartupType; originalStartupType: StartupType; isShared: boolean; sharedWithAppIds: string[];
  dependentServices: string[]; servicesDependedOn: string[]; confidence: Confidence; isRequiredForApp: boolean;
  classificationReason: string | null; conditionClass: ConditionClass; associatedFeature: string | null;
  canonicalCategory?: string | null | undefined; startupOrigin?: string | null | undefined; isProtected?: boolean | undefined;
}
export interface PkApplication {
  id: string; displayName: string; publisher: string; isRunning: boolean; state: AppState;
  gracePeriodRemainingSeconds: number; components: PkComponent[];
}
export interface PkSession {
  sessionId: string; appId: string; displayName: string; startTimeUtc: string | null; endTimeUtc: string | null;
  state: SessionState; requiredServices: string[]; requiredProcesses: string[]; gracePeriodRemainingSeconds: number;
}
export interface PkActivity { id: string; timestamp: string | null; appName: string; componentName: string; action: string; result: string; message: string; isSuccess: boolean }
export interface PkAuditEvent {
  id: string; timestampUtc: string | null; targetType: string; targetName: string; processId: number | null; action: string;
  classification: UniversalClass; reason: string; success: boolean; owningAppId: string | null; details: string;
}
export interface PkStatus {
  isEnabled: boolean; isBackgroundEngineRunning: boolean; hostMode: string; lastHeartbeatUtc: string | null;
  lastError: string | null; currentOperation: string; isInstallationInProgress: boolean; activeInstallerDetails: string;
  totalManagedApps: number; protectedComponentsCount: number; optimizedBackgroundComponentsCount: number;
  neutralizedLaunchSourcesCount: number; discoveredLaunchSourcesCount: number; totalProcessInstances: number;
  protectedProcessesCount: number; totalBackgroundProcessesCount: number; unknownProcessesCount: number;
  activeSessionsCount: number; hardwareRetainedCount: number; unauthorizedBackgroundCount: number;
  activeSessions: PkSession[]; managedApplications: PkApplication[]; protectedComponents: PkComponent[]; recentActivity: PkActivity[];
}

/* ── Field readers: accept PascalCase and camelCase keys ── */
type Rec = Record<string, unknown>;
const rec = (v: unknown): Rec => (v && typeof v === "object" && !Array.isArray(v) ? (v as Rec) : {});
function pick(o: Rec, key: string): unknown {
  if (key in o) return o[key];
  const camel = key.charAt(0).toLowerCase() + key.slice(1);
  return o[camel];
}
const str = (o: Rec, k: string, d = ""): string => { const v = pick(o, k); return typeof v === "string" ? v : d; };
const strOrNull = (o: Rec, k: string): string | null => { const v = pick(o, k); return typeof v === "string" && v.trim() ? v : null; };
const num = (o: Rec, k: string, d = 0): number => { const v = pick(o, k); return typeof v === "number" && Number.isFinite(v) ? v : d; };
const bool = (o: Rec, k: string, d = false): boolean => { const v = pick(o, k); return typeof v === "boolean" ? v : d; };
const strList = (o: Rec, k: string): string[] => { const v = pick(o, k); return Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : []; };
const list = (o: Rec, k: string): unknown[] => { const v = pick(o, k); return Array.isArray(v) ? v : []; };

/** Reads a C# enum serialized as its name or its numeric index. Unrecognized values fall back. */
export function enumOf<T extends string>(values: readonly T[], raw: unknown, fallback: T): T {
  if (typeof raw === "number" && Number.isInteger(raw)) return values[raw] ?? fallback;
  if (typeof raw === "string") {
    const hit = values.find((v) => v.toLowerCase() === raw.toLowerCase());
    if (hit) return hit;
  }
  return fallback;
}

function component(raw: unknown): PkComponent | null {
  const o = rec(raw);
  const name = str(o, "Name");
  const id = str(o, "Id") || name;
  if (!id) return null;
  return {
    id, name: name || id, displayName: str(o, "DisplayName") || name || id,
    type: enumOf(COMPONENT_TYPES, pick(o, "Type"), "BackgroundProcess"),
    role: enumOf(COMPONENT_ROLES, pick(o, "Role"), "Unknown"),
    appId: str(o, "AppId"), executablePath: strOrNull(o, "ExecutablePath"),
    classification: enumOf(COMPONENT_CLASSIFICATIONS, pick(o, "Classification"), "Unknown"),
    runningState: enumOf(RUNNING_STATES, pick(o, "CurrentRunningState"), "Unknown"),
    startupType: enumOf(STARTUP_TYPES, pick(o, "CurrentStartupType"), "Unknown"),
    originalStartupType: enumOf(STARTUP_TYPES, pick(o, "OriginalStartupType"), "Unknown"),
    isShared: bool(o, "IsShared"), sharedWithAppIds: strList(o, "SharedWithAppIds"),
    dependentServices: strList(o, "DependentServices"), servicesDependedOn: strList(o, "ServicesDependedOn"),
    confidence: enumOf(CONFIDENCE, pick(o, "Confidence"), "Unknown"), isRequiredForApp: bool(o, "IsRequiredForApp"),
    classificationReason: strOrNull(o, "ClassificationReason"),
    conditionClass: enumOf(CONDITION_CLASSES, pick(o, "ConditionClass"), "EssentialAlways"),
    associatedFeature: strOrNull(o, "AssociatedFeature"),
    canonicalCategory: strOrNull(o, "CanonicalCategory"),
    startupOrigin: strOrNull(o, "StartupOrigin"),
    isProtected: pick(o, "IsProtected") === undefined ? undefined : bool(o, "IsProtected"),
  };
}
const components = (o: Rec, k: string) => list(o, k).map(component).filter((c): c is PkComponent => c !== null);

export function normalizeSession(raw: unknown): PkSession | null {
  const o = rec(raw);
  const appId = str(o, "AppId");
  const sessionId = str(o, "SessionId") || appId;
  if (!sessionId) return null;
  return {
    sessionId, appId, displayName: str(o, "DisplayName") || appId,
    startTimeUtc: strOrNull(o, "StartTimeUtc"), endTimeUtc: strOrNull(o, "EndTimeUtc"),
    state: enumOf(SESSION_STATES, pick(o, "State"), "Active"),
    requiredServices: strList(o, "RequiredServices"), requiredProcesses: strList(o, "RequiredProcesses"),
    gracePeriodRemainingSeconds: num(o, "GracePeriodRemainingSeconds"),
  };
}
export function normalizeSessions(raw: unknown): PkSession[] | null {
  if (!Array.isArray(raw)) return null;
  return raw.map(normalizeSession).filter((s): s is PkSession => s !== null);
}

export function normalizeAuditEvents(raw: unknown): PkAuditEvent[] | null {
  if (!Array.isArray(raw)) return null;
  return raw.map((r, i): PkAuditEvent => {
    const o = rec(r);
    const pid = pick(o, "ProcessId");
    return {
      id: str(o, "Id") || `audit-${i}`, timestampUtc: strOrNull(o, "TimestampUtc"), targetType: str(o, "TargetType", "Process"),
      targetName: str(o, "TargetName"), processId: typeof pid === "number" ? pid : null, action: str(o, "Action"),
      classification: enumOf(UNIVERSAL_CLASSES, pick(o, "Classification"), "UnknownReviewRequired"),
      reason: str(o, "Reason"), success: bool(o, "Success"), owningAppId: strOrNull(o, "OwningAppId"), details: str(o, "Details"),
    };
  });
}

/** Returns null when the reply is not an AdaptiveProcessManagerStatus object. */
export function normalizeStatus(raw: unknown): PkStatus | null {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return null;
  const o = rec(raw);
  if (pick(o, "IsEnabled") === undefined && pick(o, "CurrentOperation") === undefined && pick(o, "ManagedApplications") === undefined) return null;
  return {
    isEnabled: bool(o, "IsEnabled"), isBackgroundEngineRunning: bool(o, "IsBackgroundEngineRunning"),
    hostMode: str(o, "HostMode"), lastHeartbeatUtc: strOrNull(o, "LastHeartbeatUtc"), lastError: strOrNull(o, "LastError"),
    currentOperation: str(o, "CurrentOperation"), isInstallationInProgress: bool(o, "IsInstallationInProgress"),
    activeInstallerDetails: str(o, "ActiveInstallerDetails"),
    totalManagedApps: num(o, "TotalManagedApps"), protectedComponentsCount: num(o, "ProtectedComponentsCount"),
    optimizedBackgroundComponentsCount: num(o, "OptimizedBackgroundComponentsCount"),
    neutralizedLaunchSourcesCount: num(o, "NeutralizedLaunchSourcesCount"), discoveredLaunchSourcesCount: num(o, "DiscoveredLaunchSourcesCount"),
    totalProcessInstances: num(o, "TotalProcessInstances"), protectedProcessesCount: num(o, "ProtectedProcessesCount"),
    totalBackgroundProcessesCount: num(o, "TotalBackgroundProcessesCount"), unknownProcessesCount: num(o, "UnknownProcessesCount"),
    activeSessionsCount: num(o, "ActiveSessionsCount"), hardwareRetainedCount: num(o, "HardwareRetainedCount"),
    unauthorizedBackgroundCount: num(o, "UnauthorizedBackgroundCount"),
    activeSessions: normalizeSessions(pick(o, "ActiveSessions")) ?? [],
    managedApplications: list(o, "ManagedApplications").map((r): PkApplication => {
      const a = rec(r);
      return {
        id: str(a, "Id"), displayName: str(a, "DisplayName") || str(a, "Id"), publisher: str(a, "Publisher"),
        isRunning: bool(a, "IsRunning"), state: enumOf(APP_STATES, pick(a, "State"), "Stopped"),
        gracePeriodRemainingSeconds: num(a, "GracePeriodRemainingSeconds"), components: components(a, "Components"),
      };
    }),
    protectedComponents: components(o, "ProtectedComponents"),
    recentActivity: list(o, "RecentActivity").map((r, i): PkActivity => {
      const a = rec(r);
      return {
        id: str(a, "Id") || `act-${i}`, timestamp: strOrNull(a, "Timestamp"), appName: str(a, "AppName"),
        componentName: str(a, "ComponentName"), action: str(a, "Action"), result: str(a, "Result"),
        message: str(a, "Message"), isSuccess: bool(a, "IsSuccess", true),
      };
    }),
  };
}

/* ── Display labels for backend values ── */
export type LifecycleLabel = "Active" | "Dormant" | "Execution Pending" | "Unknown";
export type ProtectionLabel = "Protected" | "Required" | "Dependency Retained" | "Review Required" | "Policy Managed";

export const TYPE_LABEL: Record<ComponentType, string> = {
  WindowsService: "Service", BackgroundProcess: "Process", HelperProcess: "Helper", ScheduledTask: "Task", StartupEntry: "Startup",
};
export const DECISION_LABEL: Record<ComponentClassification, string> = {
  Protected: "Protected", Active: "Active", OnDemand: "On demand", Inactive: "Dormant", Shared: "Dependency Retained",
  HardwareDependency: "Required", Unknown: "Review Required", BlockedBySafetyPolicy: "Blocked by safety policy",
};

const HARDWARE_ROLES: ReadonlySet<ComponentRole> = new Set([
  "HardwareAgent", "DeviceControlService", "ProfileService", "DpiService", "LightingService", "HardwareDependency", "RequiredRuntime",
]);
/** Mirrors ManagedComponent.IsHardwareRequiredComponent. */
export const isHardwareRequired = (c: PkComponent) => HARDWARE_ROLES.has(c.role);

/** Lifecycle state from the backend running state; an app in its grace period is a pending transition. */
export function lifecycleLabel(c: PkComponent, app: PkApplication | null): LifecycleLabel {
  if (c.runningState === "StartPending" || c.runningState === "StopPending") return "Execution Pending";
  if (c.runningState === "Running") return app?.state === "GracePeriod" ? "Execution Pending" : "Active";
  if (c.runningState === "Stopped" || c.runningState === "Paused") return "Dormant";
  return "Unknown";
}

/** Protection state. Unknown classification or low/unknown ownership confidence is always Review Required. */
export function protectionLabel(c: PkComponent): ProtectionLabel {
  if (c.classification === "Protected" || c.classification === "BlockedBySafetyPolicy") return "Protected";
  if (c.classification === "Unknown" || c.confidence === "Low" || c.confidence === "Unknown") return "Review Required";
  if (c.classification === "HardwareDependency" || isHardwareRequired(c)) return "Required";
  if (c.classification === "Shared" || c.isShared) return "Dependency Retained";
  if (c.isRequiredForApp) return "Required";
  return "Policy Managed";
}

export interface ProtectionReason { key: string; label: string; detail: string }
/** Reasons shown in the details panel — each one is backed by a field in the status DTO. */
export function protectionReasons(c: PkComponent, app: PkApplication | null, status: PkStatus): ProtectionReason[] {
  const out: ProtectionReason[] = [];
  if (c.classification === "Protected") out.push({ key: "protected", label: "Protected component", detail: c.classificationReason ?? "Classified Protected by the backend." });
  if (c.classification === "BlockedBySafetyPolicy") out.push({ key: "safety", label: "Safety policy", detail: c.classificationReason ?? "Blocked by the backend safety policy." });
  if (isHardwareRequired(c) || c.classification === "HardwareDependency") out.push({ key: "hardware", label: "Hardware functionality retention", detail: `Role: ${c.role}` });
  if (c.isRequiredForApp && app?.isRunning) out.push({ key: "app", label: "Active application dependency", detail: `Required by ${app.displayName}, which is running.` });
  if (c.isShared || c.sharedWithAppIds.length > 0) out.push({ key: "shared", label: "Shared service dependency", detail: c.sharedWithAppIds.length ? `Shared with ${c.sharedWithAppIds.join(", ")}` : "Marked shared by the backend." });
  if (status.isInstallationInProgress) out.push({ key: "install", label: "Active installation protection", detail: status.activeInstallerDetails || "An installation is in progress." });
  if (c.classification === "Unknown" || c.confidence === "Low" || c.confidence === "Unknown") out.push({ key: "review", label: "Unknown identity · review required", detail: `Ownership confidence: ${c.confidence}. Never treated as safe to stop.` });
  return out;
}

/* ── Component rows ── */
export interface ComponentRow { key: string; component: PkComponent; app: PkApplication | null; appName: string; publisher: string; lifecycle: LifecycleLabel; protection: ProtectionLabel; decision: string }

export function buildRows(status: PkStatus): ComponentRow[] {
  const rows: ComponentRow[] = [];
  const seen = new Set<string>();
  const appsById = new Map(status.managedApplications.map((a) => [a.id, a]));
  const push = (c: PkComponent, app: PkApplication | null) => {
    const key = `${c.appId || app?.id || "_"}:${c.id}`;
    if (seen.has(key)) return;
    seen.add(key);
    rows.push({
      key, component: c, app, appName: app?.displayName ?? (c.appId || "System"), publisher: app?.publisher ?? "",
      lifecycle: lifecycleLabel(c, app), protection: protectionLabel(c), decision: DECISION_LABEL[c.classification],
    });
  };
  for (const app of status.managedApplications) for (const c of app.components) push(c, app);
  for (const c of status.protectedComponents) push(c, appsById.get(c.appId) ?? null);
  return rows;
}

export type RowSort = "Name" | "Lifecycle" | "Protection" | "Publisher";
export type TypeFilter = "All" | ComponentType;
export interface RowFilter { query: string; type: TypeFilter; protection: "All" | ProtectionLabel; sort: RowSort }
const PROTECTION_ORDER: ProtectionLabel[] = ["Review Required", "Protected", "Required", "Dependency Retained", "Policy Managed"];
const LIFECYCLE_ORDER: LifecycleLabel[] = ["Execution Pending", "Active", "Dormant", "Unknown"];

export function filterRows(rows: ComponentRow[], f: RowFilter): ComponentRow[] {
  const q = f.query.trim().toLowerCase();
  const out = rows.filter((r) => {
    if (f.type !== "All" && r.component.type !== f.type) return false;
    if (f.protection !== "All" && r.protection !== f.protection) return false;
    if (!q) return true;
    return [r.component.displayName, r.component.name, r.appName, r.publisher, r.component.executablePath].some((s) => s?.toLowerCase().includes(q));
  });
  const byName = (a: ComponentRow, b: ComponentRow) => a.component.displayName.localeCompare(b.component.displayName);
  const cmp: Record<RowSort, (a: ComponentRow, b: ComponentRow) => number> = {
    Name: byName,
    Publisher: (a, b) => (a.publisher || "~").localeCompare(b.publisher || "~") || byName(a, b),
    Protection: (a, b) => PROTECTION_ORDER.indexOf(a.protection) - PROTECTION_ORDER.indexOf(b.protection) || byName(a, b),
    Lifecycle: (a, b) => LIFECYCLE_ORDER.indexOf(a.lifecycle) - LIFECYCLE_ORDER.indexOf(b.lifecycle) || byName(a, b),
  };
  return out.sort(cmp[f.sort]);
}

/* ── Metrics: null means unavailable (never shown as zero) ── */
export interface PkMetrics { processes: number | null; services: number | null; protected: number | null; actions: number | null }
export function metricsOf(status: PkStatus | null): PkMetrics {
  if (!status) return { processes: null, services: null, protected: null, actions: null };
  const services = buildRows(status).filter((r) => r.component.type === "WindowsService").length;
  return {
    processes: status.totalProcessInstances,
    services,
    protected: status.protectedComponentsCount,
    actions: status.optimizedBackgroundComponentsCount,
  };
}

/* ── Lifecycle workflow stage, read from the backend CurrentOperation text ── */
export const STAGES = ["Discovery", "Identity Validation", "Dependency Analysis", "Policy Evaluation", "Automatic Execution", "Verification"] as const;
export type Stage = (typeof STAGES)[number];
const STAGE_PATTERNS: Array<[Stage, RegExp]> = [
  ["Verification", /verif|restart/i],
  ["Automatic Execution", /enforc|execut|terminat|deactivat|stopp?ing|neutraliz|cleanup|clean-up/i],
  ["Policy Evaluation", /polic|evaluat|classif|eligib/i],
  ["Dependency Analysis", /depend/i],
  ["Identity Validation", /identit|signature|publisher|provenance/i],
  ["Discovery", /scan|discover|enumerat|refresh/i],
];
/** Returns null when the backend reports idle/monitoring or an operation that names no stage. */
export function stageOf(operation: string): Stage | null {
  if (!operation.trim() || /^idle\b/i.test(operation.trim())) return null;
  for (const [stage, re] of STAGE_PATTERNS) if (re.test(operation)) return stage;
  return null;
}

/* ── Activity log ── */
export type EventKind = "detected" | "identity" | "dependency" | "session" | "policy" | "retained" | "transitioned" | "verified" | "restart" | "event";
export interface ActivityEvent { id: string; at: number | null; kind: EventKind; title: string; subject: string; message: string; ok: boolean; source: "activity" | "audit" | "session" }

export function eventKind(action: string): EventKind {
  if (/restart/i.test(action)) return "restart";
  if (/verif/i.test(action)) return "verified";
  if (/session/i.test(action)) return "session";
  if (/identit|signature/i.test(action)) return "identity";
  if (/depend/i.test(action)) return "dependency";
  if (/polic|evaluat|classif/i.test(action)) return "policy";
  if (/retain|keep|protect/i.test(action)) return "retained";
  if (/terminat|stop|deactivat|transition|neutraliz|demand|dormant|cleanup|disable/i.test(action)) return "transitioned";
  if (/detect|discover|new|found/i.test(action)) return "detected";
  return "event";
}
const ts = (s: string | null): number | null => { if (!s) return null; const t = Date.parse(s); return Number.isNaN(t) ? null : t; };

export function buildActivity(status: PkStatus | null, audit: PkAuditEvent[] | null, sessions: PkSession[] | null): ActivityEvent[] {
  const out: ActivityEvent[] = [];
  for (const a of status?.recentActivity ?? []) {
    out.push({ id: `a:${a.id}`, at: ts(a.timestamp), kind: eventKind(a.action), title: a.action || "Backend event",
      subject: [a.appName, a.componentName].filter(Boolean).join(" · "), message: a.message || a.result, ok: a.isSuccess, source: "activity" });
  }
  for (const e of audit ?? []) {
    out.push({ id: `l:${e.id}`, at: ts(e.timestampUtc), kind: eventKind(e.action), title: e.action || "Lifecycle event",
      subject: [e.targetType, e.targetName].filter(Boolean).join(" · "), message: e.reason || e.details, ok: e.success, source: "audit" });
  }
  for (const s of sessions ?? status?.activeSessions ?? []) {
    out.push({ id: `s:${s.sessionId}`, at: ts(s.startTimeUtc), kind: "session", title: "Application session detected",
      subject: s.displayName, message: `Session ${s.state}`, ok: true, source: "session" });
  }
  return out.sort((a, b) => (b.at ?? 0) - (a.at ?? 0));
}

/* ── Compact display labels (AI Process Killer UI). Pure mappings of the backend's own
   classification and protection state; Unknown or low-confidence ownership is never Eligible. ── */
export type StateLabel = "Protected" | "Active" | "Unwanted Background" | "Unknown" | "Ineligible";
export type DecisionLabel = "Protected" | "Keep Running" | "Eligible" | "Review Required" | "Not Eligible";
export function stateLabel(r: Pick<ComponentRow, "component" | "protection">): StateLabel {
  const c = r.component.classification;
  if (c === "BlockedBySafetyPolicy") return "Ineligible";
  if (r.protection === "Review Required") return "Unknown";
  if (r.protection !== "Policy Managed") return "Protected";
  if (c === "Inactive") return "Unwanted Background";
  return "Active";
}
export function decisionLabel(r: Pick<ComponentRow, "component" | "protection">): DecisionLabel {
  const s = stateLabel(r);
  return s === "Ineligible" ? "Not Eligible" : s === "Unknown" ? "Review Required" : s === "Protected" ? "Protected"
    : s === "Unwanted Background" ? "Eligible" : "Keep Running";
}
/** Verified actions = audit entries the backend reports as successful verifications; null without an audit log. */
export function verifiedCount(events: ActivityEvent[], auditAvailable: boolean): number | null {
  return auditAvailable ? events.filter((e) => e.kind === "verified" && e.ok).length : null;
}
