// Settings & Control Center rules: categories, saved preferences (startup, AI policies,
// performance, safety, logs, motion), saved-value cleanup and the settings search index.
// Pure (no React, no storage). Themes live in theme.ts.

export const SETTINGS_CATEGORIES = [
  { id: "overview", label: "Overview", hint: "Your main settings at a glance", keywords: "settings overview configuration summary" },
  { id: "general", label: "General", hint: "Language, closing and startup page", keywords: "general app preferences" },
  { id: "appearance", label: "Appearance", hint: "Theme, colours and motion", keywords: "look theme" },
  { id: "backend", label: "System Engine", hint: "Is the engine running?", keywords: "backend services service connection" },
  { id: "engine", label: "Optimization", hint: "How optimizations are found and applied", keywords: "optimization settings engine" },
  { id: "startup", label: "Startup", hint: "AI Optimization and Auto Optimization at Windows startup", keywords: "startup ai optimization auto optimization boot sign-in process killer power plan workload" },
  { id: "safety", label: "Safety & Recovery", hint: "Backups and safety rules", keywords: "protection recovery backup" },
  { id: "logs", label: "Diagnostics", hint: "Logs for troubleshooting", keywords: "logs activity" },
  { id: "system", label: "System Information", hint: "Your PC, live readings and app version", keywords: "system info hardware performance monitoring telemetry monitor" },
] as const;
export type SettingsCategory = (typeof SETTINGS_CATEGORIES)[number]["id"];

export const PERFORMANCE_MODES = [
  { id: "auto", label: "Auto", hint: "Adjusts the monitoring budget to your PC automatically" },
  { id: "low", label: "Low Resource (Smooth)", hint: "Lightest monitoring for the smoothest feel" },
  { id: "balanced", label: "Balanced", hint: "Good detail with modest resource use" },
  { id: "high", label: "High Telemetry", hint: "Most detail, uses a little more CPU" },
] as const;
export type PerformanceMode = (typeof PERFORMANCE_MODES)[number]["id"];

export const MONITOR_INTERVALS = [1, 2, 3, 5, 10] as const;
export type MonitorInterval = (typeof MONITOR_INTERVALS)[number];

export const LOG_RETENTION_DAYS = [3, 7, 14, 30] as const;
export type LogRetention = (typeof LOG_RETENTION_DAYS)[number];

export const DEPTH_OPTIONS = ["LOW (2D)", "MEDIUM (3D)", "HIGH (DEEP)"] as const;
export type DepthOption = (typeof DEPTH_OPTIONS)[number];

export const AI_POLICIES = [
  {
    id: "processKillerAutoStart",
    label: "AI Process Killer Auto-Start at Sign-in",
    hint: "Automatically initialize AI Process Killer and its background monitoring after Windows sign-in.",
  },
  { id: "powerPlan", label: "AI Power Plan Auto-Enable", hint: "Turn on the optimized power plan when you sign in to Windows" },
  { id: "workload", label: "AI Workload Optimization", hint: "Start safe, watch-only workload monitoring at boot" },
  { id: "autoOptimize", label: "Smart Auto Optimize", hint: "Let the maintenance scheduler resume after restart" },
] as const;
export type AiPolicy = (typeof AI_POLICIES)[number]["id"];

/** The three features owned by AI Optimization; each is a saved preference under the AI master. */
export const AI_FEATURES = [
  { id: "processKiller", label: "AI Process Killer", hint: "Safely manages idle background processes. Apps you opened are never stopped." },
  { id: "powerPlan", label: "AI Power Plan", hint: "Follows your workloads and keeps the matching Windows power plan active." },
  { id: "workload", label: "AI Workload Optimization", hint: "Watches the apps you run and applies safe tuning while they are active." },
] as const;
export type AiFeature = (typeof AI_FEATURES)[number]["id"];

/** A child feature only acts while both its own switch and the AI master are on; its saved value is never changed by the master. */
export function aiFeatureActive(s: Pick<AppSettings, "aiOptimizationEnabled" | "aiFeatures">, f: AiFeature): boolean {
  return s.aiOptimizationEnabled && s.aiFeatures[f];
}

/** Which master a startup policy depends on; a startup preference never turns its master on. */
export const STARTUP_DEPENDS: Record<AiPolicy, "auto" | AiFeature> = {
  processKillerAutoStart: "processKiller",
  autoOptimize: "auto",
  powerPlan: "powerPlan",
  workload: "workload",
};

/** Why a startup policy will not take effect at the next boot, or null when it will. */
export function startupBlockedReason(s: Pick<AppSettings, "aiOptimizationEnabled" | "aiFeatures">, autoEnabled: boolean, p: AiPolicy): string | null {
  const dep = STARTUP_DEPENDS[p];
  if (dep === "auto") return autoEnabled ? null : "Auto Optimization is off, so nothing resumes at startup.";
  if (!s.aiOptimizationEnabled) return "AI Optimization is off, so this does not start with Windows.";
  if (!s.aiFeatures[dep]) return `${AI_FEATURES.find((x) => x.id === dep)!.label} is off, so this does not start with Windows.`;
  return null;
}

export const SAFETY_KEYS = ["confirmMedium", "confirmHigh", "autoBackup"] as const;
/** Safeguards the user may switch off (with confirmation). Optimization confirmations are always shown. */
export const EDITABLE_SAFETY_KEYS = ["autoBackup"] as const;
export type SafetyKey = (typeof SAFETY_KEYS)[number];

/**
 * Where a setting takes effect. "service": saved through the host configuration contract
 * (global-config / settings IPC) and only editable while the system engine is connected.
 * "local": applied by this app only. Every control row shows its scope.
 */
export type SettingScope = "service" | "local";
export const SCOPE_LABEL: Record<SettingScope, string> = { service: "Service config", local: "This app" };
export const SCOPE_HINT: Record<SettingScope, string> = {
  service: "Saved to the system engine configuration; the engine confirms each change.",
  local: "Applied by this app only; saved on this device.",
};
/** Reason shown on a service-scoped control while it cannot be saved, or null when it can. */
export const serviceDisabledReason = (connected: boolean) =>
  connected ? null : "Connect the system engine to change this setting.";

/** Configuration save status shown in the Overview and page header. */
export type SaveStatus = "idle" | "saving" | "saved" | "local" | "error";
export const SAVE_STATUS_LABEL: Record<SaveStatus, string> = {
  idle: "No changes yet",
  saving: "Saving…",
  saved: "Saved",
  local: "Saved on this device",
  error: "Save failed",
};

/** A host reply applies only when no newer local change was made after its request started. */
export const isStaleReply = (requestSeq: number, latestSeq: number) => requestSeq < latestSeq;

export type Suite = "V3" | "V4";

export interface AppSettings {
  startWithWindows: boolean;
  startMinimized: boolean;
  policies: Record<AiPolicy, boolean>;
  /** Saved per-feature preferences under the AI Optimization master. */
  aiFeatures: Record<AiFeature, boolean>;
  aiEnabled: boolean;
  performanceMode: PerformanceMode;
  monitorIntervalSec: MonitorInterval;
  confirmMedium: boolean;
  confirmHigh: boolean;
  autoBackup: boolean;
  detailedLogs: boolean;
  logRetentionDays: LogRetention;
  uiAnimations: boolean;
  pageTransitions: boolean;
  reducedMotion: boolean;
  /** Lightweight rendering for low-end PCs: no glass blur or decorative entrance motion. */
  lightweight: boolean;
  depth: DepthOption;
  /** Last V3 / V4 suite the user worked in (shown in the Overview; never reset). */
  lastSuite: Suite;

  /* ── Unified Auto Optimize & Global Settings ── */
  autoOptimizationEnabled: boolean;
  aiOptimizationEnabled: boolean;
  runInSystemTray: boolean;
  backgroundServiceEnabled: boolean;
  adaptiveHardwareDetectionEnabled: boolean;
  automaticScanEnabled: boolean;
  automaticExecutionEnabled: boolean;
  monitoringInterval: number;
  selectedOptimizationProfile: string;
  approvedOptimizationCategories: string[];
  userConsentVersion: string;
  lastSuccessfulScan: string;
  lastExecutionStatus: string;
  configVersion: number;
  emulatorDebloaterSafeModeOnly: boolean;
  emulatorAdvancedUninstallEnabled: boolean;
}

export const DEFAULT_SETTINGS: AppSettings = {
  startWithWindows: false,
  startMinimized: false,
  policies: { processKillerAutoStart: true, powerPlan: true, workload: true, autoOptimize: false },
  aiFeatures: { processKiller: true, powerPlan: true, workload: true },
  aiEnabled: true,
  performanceMode: "auto",
  monitorIntervalSec: 3,
  confirmMedium: true,
  confirmHigh: true,
  autoBackup: true,
  detailedLogs: false,
  logRetentionDays: 7,
  uiAnimations: true,
  pageTransitions: true,
  reducedMotion: false,
  lightweight: false,
  depth: "MEDIUM (3D)",
  lastSuite: "V4",

  autoOptimizationEnabled: false,
  aiOptimizationEnabled: true,
  runInSystemTray: false,
  backgroundServiceEnabled: true,
  adaptiveHardwareDetectionEnabled: true,
  automaticScanEnabled: true,
  automaticExecutionEnabled: false,
  monitoringInterval: 30,
  selectedOptimizationProfile: "MaximumPerformance",
  approvedOptimizationCategories: ["MEMORY", "TEMP", "SYSTEM", "BROWSER"],
  userConsentVersion: "1",
  lastSuccessfulScan: "",
  lastExecutionStatus: "IDLE",
  configVersion: 1,
  emulatorDebloaterSafeModeOnly: true,
  emulatorAdvancedUninstallEnabled: false,
};

/** Factory defaults; the last used suite is kept because it is not a preference. */
/** User-chosen preferences that Reset Settings returns to their defaults. */
const PREFERENCE_KEYS = [
  "startWithWindows", "startMinimized", "policies", "aiFeatures", "performanceMode", "monitorIntervalSec",
  "confirmMedium", "confirmHigh", "autoBackup", "detailedLogs", "logRetentionDays", "uiAnimations",
  "pageTransitions", "reducedMotion", "lightweight", "depth", "aiOptimizationEnabled",
  "backgroundServiceEnabled", "adaptiveHardwareDetectionEnabled", "automaticScanEnabled", "automaticExecutionEnabled",
] as const satisfies readonly (keyof AppSettings)[];

/** True when any preference differs from its default. */
export function isCustomized(s: AppSettings): boolean {
  return PREFERENCE_KEYS.some((k) => JSON.stringify(s[k]) !== JSON.stringify(DEFAULT_SETTINGS[k]));
}

export function restoreDefaults(s: AppSettings): AppSettings {
  return { ...DEFAULT_SETTINGS, lastSuite: s.lastSuite };
}

const bool = (v: unknown, d: boolean) => (typeof v === "boolean" ? v : d);
const oneOf = <T>(list: readonly T[], v: unknown, d: T): T =>
  (list as readonly unknown[]).includes(v) ? (v as T) : d;

export function sanitizeSettings(raw: unknown): AppSettings {
  const r = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
  const p = (r["policies"] && typeof r["policies"] === "object" ? r["policies"] : {}) as Record<string, unknown>;
  const d = DEFAULT_SETTINGS;
  const policies = { ...d.policies };
  for (const a of AI_POLICIES) policies[a.id] = bool(p[a.id], d.policies[a.id]);
  const af = (r["aiFeatures"] && typeof r["aiFeatures"] === "object" ? r["aiFeatures"] : {}) as Record<string, unknown>;
  const aiFeatures = { ...d.aiFeatures };
  for (const a of AI_FEATURES) aiFeatures[a.id] = bool(af[a.id], d.aiFeatures[a.id]);
  return {
    startWithWindows: bool(r["startWithWindows"], d.startWithWindows),
    startMinimized: bool(r["startMinimized"], d.startMinimized),
    policies,
    aiFeatures,
    aiEnabled: bool(r["aiEnabled"], d.aiEnabled),
    performanceMode: oneOf(PERFORMANCE_MODES.map((m) => m.id), r["performanceMode"], d.performanceMode),
    monitorIntervalSec: oneOf(MONITOR_INTERVALS, r["monitorIntervalSec"], d.monitorIntervalSec),
    confirmMedium: bool(r["confirmMedium"], d.confirmMedium),
    confirmHigh: bool(r["confirmHigh"], d.confirmHigh),
    autoBackup: bool(r["autoBackup"], d.autoBackup),
    detailedLogs: bool(r["detailedLogs"], d.detailedLogs),
    logRetentionDays: oneOf(LOG_RETENTION_DAYS, r["logRetentionDays"], d.logRetentionDays),
    uiAnimations: bool(r["uiAnimations"], d.uiAnimations),
    pageTransitions: bool(r["pageTransitions"], d.pageTransitions),
    reducedMotion: bool(r["reducedMotion"], d.reducedMotion),
    lightweight: bool(r["lightweight"], d.lightweight),
    depth: oneOf(DEPTH_OPTIONS, r["depth"], d.depth),
    lastSuite: oneOf(["V3", "V4"] as const, r["lastSuite"], d.lastSuite),

    autoOptimizationEnabled: bool(r["autoOptimizationEnabled"], d.autoOptimizationEnabled),
    aiOptimizationEnabled: bool(r["aiOptimizationEnabled"], bool(r["aiEnabled"], d.aiOptimizationEnabled)),
    runInSystemTray: bool(r["startMinimized"], bool(r["runInSystemTray"], d.startMinimized)),
    backgroundServiceEnabled: bool(r["backgroundServiceEnabled"], d.backgroundServiceEnabled),
    adaptiveHardwareDetectionEnabled: bool(r["adaptiveHardwareDetectionEnabled"], d.adaptiveHardwareDetectionEnabled),
    automaticScanEnabled: bool(r["automaticScanEnabled"], d.automaticScanEnabled),
    automaticExecutionEnabled: bool(r["automaticExecutionEnabled"], d.automaticExecutionEnabled),
    monitoringInterval: typeof r["monitoringInterval"] === "number" ? (r["monitoringInterval"] as number) : d.monitoringInterval,
    selectedOptimizationProfile: typeof r["selectedOptimizationProfile"] === "string" ? (r["selectedOptimizationProfile"] as string) : d.selectedOptimizationProfile,
    approvedOptimizationCategories: Array.isArray(r["approvedOptimizationCategories"]) ? (r["approvedOptimizationCategories"] as string[]) : d.approvedOptimizationCategories,
    userConsentVersion: typeof r["userConsentVersion"] === "string" ? (r["userConsentVersion"] as string) : d.userConsentVersion,
    lastSuccessfulScan: typeof r["lastSuccessfulScan"] === "string" ? (r["lastSuccessfulScan"] as string) : d.lastSuccessfulScan,
    lastExecutionStatus: typeof r["lastExecutionStatus"] === "string" ? (r["lastExecutionStatus"] as string) : d.lastExecutionStatus,
    configVersion: typeof r["configVersion"] === "number" ? (r["configVersion"] as number) : d.configVersion,
    emulatorDebloaterSafeModeOnly: bool(r["emulatorDebloaterSafeModeOnly"], d.emulatorDebloaterSafeModeOnly),
    emulatorAdvancedUninstallEnabled: bool(r["emulatorAdvancedUninstallEnabled"], d.emulatorAdvancedUninstallEnabled),
  };
}

/** "protected" only while every safeguard is on. */
export function safetyStatus(s: AppSettings): "protected" | "reduced" {
  return SAFETY_KEYS.every((k) => s[k]) ? "protected" : "reduced";
}

/** Turning a safeguard OFF asks for confirmation first; turning it on never does. */
export const needsSafetyConfirm = (key: SafetyKey, next: boolean) =>
  SAFETY_KEYS.includes(key) && next === false;

export const performanceLabel = (m: PerformanceMode) =>
  PERFORMANCE_MODES.find((x) => x.id === m)?.label ?? "Auto";

export const intervalLabel = (n: MonitorInterval) =>
  n === 1 ? "1 second (Fast)" : n === 3 ? "3 seconds (Default)" : n === 10 ? "10 seconds (Eco)" : `${n} seconds`;

export const retentionLabel = (n: LogRetention) => (n === 7 ? "7 Days (Default)" : `${n} Days`);

/* ── Settings search ── */
export interface SettingEntry {
  /** Anchor id of the setting row (data-setting-id). */
  id: string;
  label: string;
  category: SettingsCategory;
  keywords?: string;
}

export const SETTINGS_INDEX: readonly SettingEntry[] = [
  { id: "overview-status", label: "Settings Overview", category: "overview", keywords: "configuration overview summary status save" },
  { id: "restore-defaults", label: "Reset Settings", category: "general", keywords: "restore defaults reset factory" },

  { id: "general-language", label: "Language", category: "general", keywords: "english locale" },
  { id: "general-confirm-exit", label: "Ask before closing", category: "general", keywords: "exit quit close confirm" },
  { id: "general-last-page", label: "Remember last opened page", category: "general", keywords: "reopen restore page startup" },
  { id: "startup-windows", label: "Start with Windows", category: "startup", keywords: "windows logon boot auto start launch" },
  { id: "startup-minimized", label: "Start Minimized", category: "startup", keywords: "minimized hidden system tray notification area close background" },
  { id: "startup-ai-optimization", label: "AI Optimization", category: "startup", keywords: "ai process killer power plan workload startup sign-in boot" },
  { id: "startup-auto-optimization", label: "Auto Optimization", category: "startup", keywords: "auto optimize scheduler startup sign-in boot maintenance" },
  { id: "theme-active", label: "Active theme", category: "appearance", keywords: "apply restore previous reset default live preview" },
  { id: "theme-classic", label: "Theme Preset", category: "appearance", keywords: "classic custom error default midnight blue cyber cyan crimson red emerald green purple neon royal violet arctic ice amber gold obsidian graphite ocean teal rose pink color colour accent" },
  { id: "theme-colors", label: "Manual Color Customization", category: "appearance", keywords: "custom colors colours accent background surface text border success warning danger hex save custom theme" },
  { id: "display-depth", label: "3D Spatial Depth", category: "appearance", keywords: "advanced display elevation tilt" },
  { id: "fx-motion", label: "Motion", category: "appearance", keywords: "animations reduce reduced off full page transitions background accessibility" },
  { id: "fx-lite", label: "Lightweight Rendering", category: "appearance", keywords: "low end pc performance blur glass transparency material fps smooth lite" },
  { id: "backend-connection", label: "Service connection", category: "backend", keywords: "ipc status host pipe reconnect handshake" },
  { id: "backend-health", label: "Service health", category: "backend", keywords: "online offline diagnostics" },
  { id: "engine-adaptive", label: "Adaptive Hardware Detection", category: "engine", keywords: "cpu gpu drivers thermals profile" },
  { id: "engine-scan", label: "Automatic Scan", category: "engine", keywords: "eligibility detection" },
  { id: "engine-exec", label: "Automatic Execution", category: "engine", keywords: "apply run" },
  { id: "perf-mode", label: "System Performance Mode", category: "system", keywords: "auto low resource smooth balanced high telemetry" },
  { id: "perf-interval", label: "Monitor Update Interval", category: "system", keywords: "polling refresh seconds cpu ram gpu" },
  { id: "safety-confirm", label: "Optimization confirmation", category: "safety", keywords: "prompt dialog confirm medium high risk" },
  { id: "safety-autoBackup", label: "Automatic Transactional Backup", category: "safety", keywords: "snapshot registry services rollback" },
  { id: "safety-kernel", label: "SafetyKernel", category: "safety", keywords: "rules protection mandatory" },
  { id: "safety-restore", label: "Restore & Recovery", category: "safety", keywords: "restore point backup recovery undo history" },
  { id: "logs-detailed", label: "Detailed Execution Logs", category: "logs", keywords: "verbose trace" },
  { id: "logs-retention", label: "Log Retention Period", category: "logs", keywords: "days cleanup" },
  { id: "logs-copy", label: "Copy diagnostic logs", category: "logs", keywords: "export clipboard" },
  { id: "logs-export", label: "Export diagnostic logs", category: "logs", keywords: "file export diagnostics" },
  { id: "logs-purge", label: "Purge expired logs", category: "logs", keywords: "cleanup retention expired" },
  { id: "system-version", label: "Application Version", category: "system", keywords: "build identifier architecture" },
  { id: "system-hardware", label: "Hardware", category: "system", keywords: "cpu gpu ram storage os" },
];

export const categoryLabel = (c: SettingsCategory) =>
  SETTINGS_CATEGORIES.find((x) => x.id === c)?.label ?? c;
const categoryKeywords = (c: SettingsCategory) =>
  SETTINGS_CATEGORIES.find((x) => x.id === c)?.keywords ?? "";

/** Matches setting names, category names and keywords; every word must match. */
export function searchSettings(query: string, limit = 8): SettingEntry[] {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  if (!words.length) return [];
  const hay = (e: SettingEntry) => `${e.label} ${categoryLabel(e.category)} ${categoryKeywords(e.category)} ${e.keywords ?? ""}`.toLowerCase();
  const scored = SETTINGS_INDEX.map((e) => {
    const h = hay(e);
    if (!words.every((w) => h.includes(w))) return null;
    const name = e.label.toLowerCase();
    const score = name.startsWith(words[0]!) ? 0 : name.includes(words[0]!) ? 1 : 2;
    return { e, score };
  }).filter((x): x is { e: SettingEntry; score: number } => !!x);
  scored.sort((a, b) => a.score - b.score);
  return scored.slice(0, limit).map((x) => x.e);
}

/* ── Verified runtime state ──
 * A saved switch is only shown as On / Off once the system engine has reported its configuration
 * this session; values cached on the device or taken from defaults are never shown as real state. */
export type ConfigVerification = "disconnected" | "unchecked" | "checking" | "verified" | "failed";

/** Keys owned by the engine configuration; every other key is applied by this app only. */
export const SERVICE_KEYS = [
  "startWithWindows", "startMinimized", "policies", "aiFeatures", "aiEnabled", "aiOptimizationEnabled",
  "autoOptimizationEnabled", "performanceMode", "monitorIntervalSec", "confirmMedium", "confirmHigh", "autoBackup", "detailedLogs",
  "logRetentionDays", "runInSystemTray", "backgroundServiceEnabled", "adaptiveHardwareDetectionEnabled",
  "automaticScanEnabled", "automaticExecutionEnabled", "selectedOptimizationProfile",
  "emulatorDebloaterSafeModeOnly", "emulatorAdvancedUninstallEnabled",
] as const satisfies readonly (keyof AppSettings)[];
export type ServiceKey = (typeof SERVICE_KEYS)[number];

export const isServicePatch = (patch: Partial<AppSettings>) =>
  Object.keys(patch).some((k) => (SERVICE_KEYS as readonly string[]).includes(k));

/** Keys whose read-back value differs from what was sent; empty means the engine confirmed every change. */
export function readBackMismatch(sent: Partial<AppSettings>, readBack: AppSettings): (keyof AppSettings)[] {
  return (Object.keys(sent) as (keyof AppSettings)[]).filter((k) => JSON.stringify(sent[k]) !== JSON.stringify(readBack[k]));
}

export type StatusTone = "success" | "warning" | "danger" | "muted" | "cyan";
export interface VerifiedLabel {
  label: string;
  tone: StatusTone;
  /** True only when the label shows an engine-reported value. */
  verified: boolean;
}

/** Label for an unverified state, or null once the engine has reported. */
export function unverifiedLabel(v: ConfigVerification): VerifiedLabel | null {
  switch (v) {
    case "disconnected": return { label: "Status unavailable", tone: "muted", verified: false };
    case "unchecked": return { label: "Not verified", tone: "muted", verified: false };
    case "checking": return { label: "Checking…", tone: "muted", verified: false };
    case "failed": return { label: "Verification failed", tone: "danger", verified: false };
    default: return null;
  }
}

/** An engine-reported on/off value; green only when verified and on. */
export function verifiedSwitch(v: ConfigVerification, on: boolean, onLabel = "Enabled", offLabel = "Disabled"): VerifiedLabel {
  return unverifiedLabel(v) ?? (on ? { label: onLabel, tone: "success", verified: true } : { label: offLabel, tone: "muted", verified: true });
}
