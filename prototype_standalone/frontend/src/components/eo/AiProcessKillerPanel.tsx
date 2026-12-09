import { Fragment, useCallback, useEffect, useMemo, useState } from "react";
import {
  Activity,
  AlertTriangle,
  BadgeCheck,
  ChevronDown,
  Cpu,
  Fingerprint,
  GitBranch,
  Play,
  RefreshCw,
  Rocket,
  RotateCcw,
  Scale,
  Settings2,
  ShieldAlert,
  ShieldCheck,
  SlidersHorizontal,
  Sparkles,
  Square,
  Wrench,
  Zap,
  type LucideIcon,
} from "lucide-react";
import { toast } from "sonner";
import { sendHostRequest, subscribeHostEvent } from "@/lib/eo/hostRpc";
import { deriveProcessKillerRuntimeState, normalizeProcessKillerStatus } from "@/lib/eo/aiOptimizationNormalizer";
import { formatInterval, validateCustomInterval, type IntervalUnit } from "@/lib/eo/autoOptimize";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { reconnectBackend } from "@/lib/eo/connectionStore";
import { syncProcessKiller } from "./processKillerLiveStore";
import { cn } from "@/lib/utils";
import {
  Badge,
  Btn,
  Card,
  Modal,
  OptEmptyState,
  OptSearch,
  SectionTitle,
  Toggle,
  notifyBackendRequired,
} from "./kit";
import { Segmented } from "./controls";
import { PremiumSelect } from "./dropdown";
import { StatusIndicator, type StatusTone } from "./StatusIndicator";

export interface ManagedComponentDto {
  id: string;
  name: string;
  displayName: string;
  type: string;
  appId: string;
  publisher?: string;
  executablePath?: string;
  role?: string;
  classification: string;
  currentRunningState: string;
  currentStartupType: string;
  originalStartupType: string;
  originalRunningState: string;
  isShared: boolean;
  sharedWithAppIds: string[];
  dependentServices: string[];
  servicesDependedOn: string[];
  confidence: string;
  isRequiredForApp: boolean;
  classificationReason?: string;
  protectionReason?: string;
  recommendedAction?: string;
  conditionClass?: string;
  associatedFeature?: string;
  canonicalCategory?: string;
  startupOrigin?: string;
  isProtected?: boolean;
  requiresAdmin?: boolean;
  canRestore?: boolean;
  actionOutcome?: string;
  isNewlyDiscovered?: boolean;
  firstDiscoveredUtc?: string;
  governanceState?: string;
  isSignatureValid?: boolean;
  signerSubject?: string;
}

export interface ManagedApplicationDto {
  id: string;
  displayName: string;
  publisher: string;
  installPath: string;
  mainExecutablePath: string;
  mainProcessNames: string[];
  isRunning: boolean;
  activeProcessCount: number;
  activeProcessIds: number[];
  totalCpuPercent: number;
  totalWorkingSetMb: number;
  isExcluded: boolean;
  state: string; // "Stopped" | "Running" | "GracePeriod"
  gracePeriodRemainingSeconds: number;
  components: ManagedComponentDto[];
  lastLaunchedAt?: string;
  lastExitedAt?: string;
}

export interface ActivityLogDto {
  id: string;
  timestamp: string;
  appName: string;
  componentName: string;
  action: string;
  result: string;
  message: string;
  isSuccess: boolean;
}

export interface ApplicationSessionDto {
  sessionId: string;
  appId: string;
  displayName: string;
  startTimeUtc: string;
  state: string;
  userInitiated: boolean;
  mainPids: number[];
  dependentPids: number[];
  requiredServices: string[];
  requiredProcesses: string[];
  keepHardwareProfilesActive: boolean;
}

interface AuditLogEntry {
  id: string;
  timestampUtc: string;
  targetType: string;
  targetName: string;
  action: string;
  reason: string;
  details: string;
  success: boolean;
}

export interface ProcessKillerStatusDto {
  isEnabled: boolean;
  isBackgroundEngineRunning?: boolean;
  startupPolicyEnabled?: boolean;
  masterAiEnabled?: boolean;
  featureEnabled?: boolean;
  initialDiscoveryCompleted?: boolean;
  workerState?: string;
  startupStatusLabel?: string;
  lastStartupInitUtc?: string;
  lastStartupTrigger?: string;
  hostMode?: string;
  lastHeartbeatUtc?: string;
  lastRecoveryStatus?: string;
  lastError?: string;
  currentOperation?: string;
  autoActivationEnabled: boolean;
  autoCleanupEnabled: boolean;
  strictAllowlistOnlyMode: boolean;
  gracePeriodSeconds: number;
  autoScanEnabled?: boolean;
  scanIntervalMinutes?: number;
  lastScanUtc?: string;
  nextScanUtc?: string;
  protectedAppIds?: string[];
  totalManagedApps: number;
  activeAppsCount: number;
  userApprovedPersistentAppsCount?: number;
  onDemandComponentsCount: number;
  protectedComponentsCount: number;
  optimizedBackgroundComponentsCount: number;
  terminatedProcessesCount?: number;
  servicesStoppedCount?: number;
  servicesStartupDisabledCount?: number;
  servicesAlreadyOptimizedCount?: number;
  servicesConditionalSkippedCount?: number;
  servicesProtectedSkippedCount?: number;
  servicesUnknownSkippedCount?: number;
  servicesBlockedCount?: number;
  servicesFailedCount?: number;
  serviceDiscoveryMs?: number;
  serviceEligibilityMs?: number;
  serviceRuntimeCleanupMs?: number;
  serviceStartupOptimizationMs?: number;
  serviceVerificationMs?: number;
  lastPipelineDurationMs?: number;
  lastBatchId?: string;
  discoveredLaunchSourcesCount: number;
  neutralizedLaunchSourcesCount: number;
  totalStartupEntriesDiscovered?: number;
  thirdPartyStartupEntriesCount?: number;
  eligibleGovernanceCandidatesCount?: number;
  protectedStartupEntriesCount?: number;
  unknownStartupEntriesCount?: number;
  newlyDiscoveredStartupCount?: number;
  deferredActiveAppsCount?: number;
  governedStartupSuccessCount?: number;
  governedStartupFailureCount?: number;
  lastReconciliationUtc?: string;
  nextReconciliationDueUtc?: string;
  nextReconciliationStatus?: string;
  eventWatcherActive?: boolean;
  watcherStatus?: string;
  totalProcessInstances?: number;
  protectedProcessesCount?: number;
  activeAppProcessesCount?: number;
  persistentHardwareProcessesCount?: number;
  unnecessaryOptionalProcessesCount?: number;
  unknownProcessesCount?: number;
  totalBackgroundProcessesCount?: number;
  isInstallationInProgress?: boolean;
  activeInstallerDetails?: string;
  conditionAwareLifecycleEnabled?: boolean;
  keepHardwareProfilesActive?: boolean;
  essentialAlwaysProcessesCount?: number;
  requiredWhenAppActiveProcessesCount?: number;
  requiredWhenFeatureActiveProcessesCount?: number;
  optionalBackgroundProcessesCount?: number;
  optionalUpdaterProcessesCount?: number;
  activeSessionsCount?: number;
  hardwareRetainedCount?: number;
  unauthorizedBackgroundCount?: number;
  activeSessions?: ApplicationSessionDto[];
  managedApplications: ManagedApplicationDto[];
  protectedComponents: ManagedComponentDto[];
  recentActivity: ActivityLogDto[];
}

const EMPTY_STATUS: ProcessKillerStatusDto = {
  isEnabled: false,
  isBackgroundEngineRunning: false,
  hostMode: "Disconnected",
  currentOperation: "Awaiting backend connection",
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
  onDemandComponentsCount: 0,
  protectedComponentsCount: 0,
  optimizedBackgroundComponentsCount: 0,
  discoveredLaunchSourcesCount: 0,
  neutralizedLaunchSourcesCount: 0,
  managedApplications: [],
  protectedComponents: [],
  recentActivity: [],
  activeSessions: [],
};

export type IntelState = "Protected" | "Active" | "Unwanted Background" | "Unknown" | "Ineligible";
export type IntelDecision = "Protected" | "Keep Running" | "Eligible" | "Review Required" | "Not Eligible";

const STATE_TONE: Record<IntelState, StatusTone> = {
  Protected: "pos",
  Active: "info",
  "Unwanted Background": "warn",
  Unknown: "warn",
  Ineligible: "muted",
};

const DECISION_TONE: Record<IntelDecision, StatusTone> = {
  Protected: "pos",
  "Keep Running": "info",
  Eligible: "warn",
  "Review Required": "warn",
  "Not Eligible": "muted",
};

const STATE_SORT_ORDER: Record<IntelState, number> = {
  "Unwanted Background": 0,
  Active: 1,
  Unknown: 2,
  Protected: 3,
  Ineligible: 4,
};

const TYPE_DISPLAY: Record<string, string> = {
  WindowsService: "Service",
  BackgroundProcess: "Process",
  HelperProcess: "Helper",
  ScheduledTask: "Task",
  StartupEntry: "Startup",
  "0": "Service",
  "1": "Process",
  "2": "Helper",
  "3": "Task",
  "4": "Startup",
};

const HARDWARE_ROLES = new Set([
  "HardwareAgent",
  "DeviceControlService",
  "ProfileService",
  "DpiService",
  "LightingService",
  "HardwareDependency",
  "RequiredRuntime",
]);

/** Maps backend component classification to UI intelligence state without overriding known backend classifications when Confidence is default Unknown. */
export function deriveIntelState(c: ManagedComponentDto): IntelState {
  const cat = (c.canonicalCategory ?? "").toUpperCase();
  if (cat) {
    if (
      cat === "WINDOWS_CRITICAL" ||
      cat === "MICROSOFT_SYSTEM" ||
      cat === "INTEL_DRIVER_OR_SERVICE" ||
      cat === "AMD_DRIVER_OR_SERVICE" ||
      cat === "NVIDIA_DRIVER_OR_SERVICE" ||
      cat === "HARDWARE_DRIVER" ||
      cat === "SECURITY_PROTECTED" ||
      cat === "THIRD_PARTY_SERVICE" ||
      cat === "THIRD_PARTY_AUTO_START"
    ) {
      return "Protected";
    }
    if (
      cat === "USER_ACTIVE_APPLICATION" ||
      cat === "USER_MINIMIZED_APPLICATION" ||
      cat === "USER_TRAY_APPLICATION" ||
      cat === "ACTIVE_BACKGROUND_TASK"
    ) {
      return "Active";
    }
    if (cat === "UNWANTED_AUTO_START_CANDIDATE") {
      return "Unwanted Background";
    }
    if (cat === "UNKNOWN_NEEDS_REVIEW") {
      return "Unknown";
    }
  }

  const cls = c.classification;
  if (cls === "BlockedBySafetyPolicy") return "Ineligible";
  if (
    cls === "Protected" ||
    cls === "WindowsCore" ||
    cls === "DriverEssential" ||
    cls === "SecurityEssential" ||
    cls === "HardwareDependency" ||
    cls === "HardwareRetained" ||
    cls === "InstallationProtected" ||
    cls === "UserApprovedPersistent" ||
    cls === "Shared" ||
    c.isShared ||
    HARDWARE_ROLES.has(c.role ?? "")
  ) {
    return "Protected";
  }
  if (cls === "Inactive" || cls === "UnauthorizedBackground") {
    return "Unwanted Background";
  }
  if (cls === "Active") {
    return "Active";
  }
  if (cls === "OnDemand") {
    return c.currentRunningState === "Stopped" ? "Unwanted Background" : "Active";
  }
  if (c.isRequiredForApp) return "Protected";
  if (cls === "Unknown" || cls === "UnknownReviewRequired" || c.confidence === "Low") {
    return "Unknown";
  }
  return "Unknown";
}

export function deriveIntelDecision(state: IntelState): IntelDecision {
  switch (state) {
    case "Ineligible":
      return "Not Eligible";
    case "Unknown":
      return "Review Required";
    case "Protected":
      return "Protected";
    case "Unwanted Background":
      return "Eligible";
    case "Active":
      return "Keep Running";
  }
}

type EventKind =
  | "detected"
  | "identity"
  | "dependency"
  | "session"
  | "policy"
  | "retained"
  | "transitioned"
  | "verified"
  | "restart"
  | "event";

const EVENT_ICON: Record<EventKind, LucideIcon> = {
  detected: Sparkles,
  identity: Fingerprint,
  dependency: GitBranch,
  session: Activity,
  policy: Scale,
  retained: ShieldCheck,
  transitioned: Zap,
  verified: BadgeCheck,
  restart: RotateCcw,
  event: Cpu,
};

function classifyActionKind(action: string): EventKind {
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

function formatShortClock(iso?: string): string {
  if (!iso) return "Time not reported";
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return "Time not reported";
  return new Date(t).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
}

function normalizeAuditList(raw: unknown): AuditLogEntry[] | null {
  if (!Array.isArray(raw)) return null;
  return raw.map((item, idx) => {
    const o = (item && typeof item === "object" ? item : {}) as Record<string, unknown>;
    const str = (k1: string, k2: string, d = "") => {
      const v = o[k1] ?? o[k2];
      return typeof v === "string" ? v : d;
    };
    const boolVal = o["success"] ?? o["Success"];
    return {
      id: str("id", "Id", `audit-${idx}`),
      timestampUtc: str("timestampUtc", "TimestampUtc", ""),
      targetType: str("targetType", "TargetType", "Process"),
      targetName: str("targetName", "TargetName", "Unknown"),
      action: str("action", "Action", "Event"),
      reason: str("reason", "Reason", ""),
      details: str("details", "Details", ""),
      success: typeof boolVal === "boolean" ? boolVal : false,
    };
  });
}

const STATE_OPTIONS: Array<{ value: "All" | "Startup Entries" | IntelState; label: string }> = [
  { value: "All", label: "All states" },
  { value: "Startup Entries", label: "Startup & Auto-Start" },
  { value: "Protected", label: "Protected" },
  { value: "Active", label: "Active" },
  { value: "Unwanted Background", label: "Unwanted Background" },
  { value: "Unknown", label: "Unknown" },
  { value: "Ineligible", label: "Ineligible" },
];

const APK_PRESET_INTERVALS = [1, 5, 10, 15, 30] as const;
const APK_PRESET_LABELS = APK_PRESET_INTERVALS.map((m) => `${m} min`);

export function AiProcessKillerPanel() {
  const backendConnected = useIsBackendConnected();
  const [status, setStatus] = useState<ProcessKillerStatusDto>(EMPTY_STATUS);
  const [hasLoaded, setHasLoaded] = useState(false);
  const [auditLogs, setAuditLogs] = useState<AuditLogEntry[] | null>(null);
  const [sessions, setSessions] = useState<ApplicationSessionDto[]>([]);
  const [loading, setLoading] = useState(false);

  const [searchQuery, setSearchQuery] = useState("");
  const [stateFilter, setStateFilter] = useState<"All" | "Startup Entries" | IntelState>("All");
  const [openRowKey, setOpenRowKey] = useState<string | null>(null);
  const [policiesOpen, setPoliciesOpen] = useState(false);
  const [configureOpen, setConfigureOpen] = useState(false);
  const [actionInProgress, setActionInProgress] = useState<string | null>(null);
  const [draftSelection, setDraftSelection] = useState<string>("5 min");
  const [draftCustomUnit, setDraftCustomUnit] = useState<IntervalUnit>("minutes");
  const [draftCustomInput, setDraftCustomInput] = useState("45");
  const [savingInterval, setSavingInterval] = useState(false);
  const [intervalError, setIntervalError] = useState<string | null>(null);
  const [protectAppInput, setProtectAppInput] = useState("");

  const fetchStatus = useCallback(async (notify = false) => {
    if (!hasNativeBackend()) return;
    try {
      const [statusRes, sessionsRes, auditRes] = await Promise.allSettled([
        sendHostRequest<unknown>("ai-process-killer:get-status", undefined, 15000),
        sendHostRequest<ApplicationSessionDto[]>("ai-process-killer:get-sessions", undefined, 10000),
        sendHostRequest<unknown>("ai-process-killer:get-audit-logs", { limit: 50 }, 10000),
      ]);
      if (statusRes.status === "fulfilled" && statusRes.value) {
        setStatus(normalizeProcessKillerStatus(statusRes.value));
        setHasLoaded(true);
        if (notify) toast.success("AI Process Killer telemetry updated");
      }
      if (sessionsRes.status === "fulfilled" && Array.isArray(sessionsRes.value)) {
        setSessions(sessionsRes.value);
      }
      if (auditRes.status === "fulfilled") {
        setAuditLogs(normalizeAuditList(auditRes.value));
      }
      void syncProcessKiller();
    } catch {
      // Preserve last verified snapshot cleanly
    }
  }, []);

  const handleScanAndRefresh = async () => {
    if (!hasNativeBackend()) {
      notifyBackendRequired("Scan & Refresh");
      return;
    }
    setLoading(true);
    try {
      const res = await sendHostRequest<unknown>("ai-process-killer:scan", undefined, 20000);
      if (res) {
        setStatus(normalizeProcessKillerStatus(res));
        setHasLoaded(true);
        toast.success("Discovered applications and components refreshed");
      }
      await fetchStatus(false);
    } catch (err) {
      toast.error("Scan failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    if (!backendConnected) return;
    // Automatically run live scan on entry using real backend
    void sendHostRequest<unknown>("ai-process-killer:scan", undefined, 20000)
      .then((res) => {
        if (res) {
          setStatus(normalizeProcessKillerStatus(res));
          setHasLoaded(true);
        }
      })
      .catch(() => undefined)
      .finally(() => {
        void fetchStatus(false);
      });
    const interval = window.setInterval(() => void fetchStatus(false), 5000);
    const unsubscribe = subscribeHostEvent<Record<string, unknown>>("event", (msg) => {
      const ev = msg["event"];
      if (
        ev === "ai-process-killer:status-changed" ||
        ev === "global-config:changed" ||
        ev === "settings:changed"
      ) {
        void fetchStatus(false);
      }
    });
    return () => {
      window.clearInterval(interval);
      unsubscribe();
    };
  }, [backendConnected, fetchStatus]);

  /* ── Backend Interactive Controls ──────────────────────────────────────────────────── */

  const handleToggleAutoActivation = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Auto Activation"); return; }
    const next = !status.autoActivationEnabled;
    try {
      await sendHostRequest("ai-process-killer:toggle-auto-activation", { enabled: next });
      setStatus((s) => ({ ...s, autoActivationEnabled: next }));
      toast.success(next ? "Auto Application Activation Enabled" : "Auto Application Activation Disabled");
    } catch (err) {
      toast.error("Failed to update auto activation", { description: String(err) });
    }
  };

  const handleToggleAutoCleanup = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Auto Cleanup"); return; }
    const next = !status.autoCleanupEnabled;
    try {
      await sendHostRequest("ai-process-killer:toggle-auto-cleanup", { enabled: next });
      setStatus((s) => ({ ...s, autoCleanupEnabled: next }));
      toast.success(next ? "Auto Background Cleanup Enabled" : "Auto Background Cleanup Disabled");
    } catch (err) {
      toast.error("Failed to update auto cleanup", { description: String(err) });
    }
  };

  const handleSetGracePeriod = async (seconds: number) => {
    if (!hasNativeBackend()) { notifyBackendRequired("Grace Period"); return; }
    try {
      await sendHostRequest("ai-process-killer:set-grace-period", { seconds });
      setStatus((s) => ({ ...s, gracePeriodSeconds: seconds }));
      toast.success(`Grace period set to ${seconds}s`);
    } catch (err) {
      toast.error("Failed to update grace period", { description: String(err) });
    }
  };

  const draftPresetIndex = APK_PRESET_LABELS.indexOf(draftSelection);
  const isDraftCustom = draftSelection === "Custom" || draftPresetIndex < 0;
  const draftCustomCheck = validateCustomInterval(draftCustomInput, draftCustomUnit);
  const draftTargetMinutes = isDraftCustom
    ? (draftCustomCheck.ok ? draftCustomCheck.minutes : null)
    : APK_PRESET_INTERVALS[draftPresetIndex] ?? null;

  const handleOpenConfigureSettings = () => {
    const savedMinutes = Math.max(1, Math.min(1440, status.scanIntervalMinutes ?? 5));
    const presetIdx = APK_PRESET_INTERVALS.indexOf(savedMinutes as (typeof APK_PRESET_INTERVALS)[number]);
    if (presetIdx >= 0) {
      setDraftSelection(APK_PRESET_LABELS[presetIdx]!);
      setDraftCustomUnit("minutes");
      setDraftCustomInput(String(savedMinutes));
    } else if (savedMinutes >= 60 && savedMinutes % 60 === 0) {
      setDraftSelection("Custom");
      setDraftCustomUnit("hours");
      setDraftCustomInput(String(savedMinutes / 60));
    } else {
      setDraftSelection("Custom");
      setDraftCustomUnit("minutes");
      setDraftCustomInput(String(savedMinutes));
    }
    setIntervalError(null);
    setConfigureOpen(true);
  };

  const handleCloseConfigureSettings = () => {
    if (savingInterval) return;
    setIntervalError(null);
    setConfigureOpen(false);
  };

  const handleSaveConfigureSettings = async () => {
    if (!hasNativeBackend()) {
      notifyBackendRequired("Configure Settings");
      return;
    }
    if (isDraftCustom && !draftCustomCheck.ok) {
      setIntervalError(draftCustomCheck.error);
      return;
    }
    if (!draftTargetMinutes || draftTargetMinutes < 1 || draftTargetMinutes > 1440) {
      setIntervalError("Scan interval must be between 1 minute and 24 hours.");
      return;
    }

    setSavingInterval(true);
    setIntervalError(null);
    try {
      const res = await sendHostRequest<{
        success?: boolean;
        error?: string;
        scanIntervalMinutes?: number;
        ScanIntervalMinutes?: number;
        nextScanUtc?: string | null;
        NextScanUtc?: string | null;
        lastScanUtc?: string | null;
        LastScanUtc?: string | null;
      }>("ai-process-killer:set-scan-interval", { minutes: draftTargetMinutes });
      if (res && res.success === false) {
        throw new Error(res.error || "Failed to save scan interval.");
      }

      const appliedMinutes = res?.scanIntervalMinutes ?? res?.ScanIntervalMinutes ?? draftTargetMinutes;
      const nextScanRaw = res && "nextScanUtc" in res ? res.nextScanUtc : res?.NextScanUtc;
      const lastScanRaw = res && "lastScanUtc" in res ? res.lastScanUtc : res?.LastScanUtc;
      setStatus((s) => ({
        ...s,
        scanIntervalMinutes: appliedMinutes,
        ...(nextScanRaw !== undefined ? { nextScanUtc: nextScanRaw ?? undefined } : {}),
        ...(lastScanRaw !== undefined ? { lastScanUtc: lastScanRaw ?? undefined } : {}),
      }));
      setConfigureOpen(false);
      toast.success(`Scan schedule saved: ${formatInterval(appliedMinutes)}`);
      void syncProcessKiller();
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      setIntervalError(message || "Failed to save scan interval.");
    } finally {
      setSavingInterval(false);
    }
  };

  const handleProtectAppToggle = async (appId: string, excluded: boolean) => {
    const trimmed = appId.trim();
    if (!trimmed) return;
    if (!hasNativeBackend()) { notifyBackendRequired("Protected Applications"); return; }
    try {
      await sendHostRequest("ai-process-killer:exclude-app", { appId: trimmed, excluded });
      if (excluded) setProtectAppInput("");
      toast.success(excluded ? `Protected "${trimmed}" from termination` : `Removed protection override for "${trimmed}"`);
      await fetchStatus(false);
    } catch (err) {
      toast.error("Failed to update application protection", { description: String(err) });
    }
  };

  const handleToggleStrictAllowlist = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Strict Allowlist"); return; }
    const next = !status.strictAllowlistOnlyMode;
    try {
      await sendHostRequest("ai-process-killer:toggle-strict-allowlist", { enabled: next });
      setStatus((s) => ({ ...s, strictAllowlistOnlyMode: next }));
      toast.success(next ? "Strict Allowlist Policy Enabled" : "Strict Allowlist Policy Disabled");
    } catch (err) {
      toast.error("Failed to update strict allowlist policy", { description: String(err) });
    }
  };

  const handleToggleConditionAware = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Condition-Aware Engine"); return; }
    const next = !status.conditionAwareLifecycleEnabled;
    try {
      await sendHostRequest("ai-process-killer:toggle-condition-aware", { enabled: next });
      setStatus((s) => ({ ...s, conditionAwareLifecycleEnabled: next }));
      toast.success(next ? "Condition-Aware Lifecycle Enabled" : "Condition-Aware Lifecycle Disabled");
    } catch (err) {
      toast.error("Failed to update condition-aware lifecycle", { description: String(err) });
    }
  };

  const handleToggleKeepHardwareProfiles = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Keep Hardware Profiles"); return; }
    const next = !status.keepHardwareProfilesActive;
    try {
      await sendHostRequest("ai-process-killer:toggle-keep-hardware-profiles", { enabled: next });
      setStatus((s) => ({ ...s, keepHardwareProfilesActive: next }));
      toast.success(next ? "Keep Hardware Profiles Enabled" : "Keep Hardware Profiles Disabled");
    } catch (err) {
      toast.error("Failed to update hardware profile setting", { description: String(err) });
    }
  };

  const handleEnforceAllowlist = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Enforce Allowlist"); return; }
    setActionInProgress("enforce-allowlist");
    try {
      const res = await sendHostRequest<{ success: boolean; evaluatedCount: number; terminated: number; messages: string[] }>(
        "ai-process-killer:enforce-allowlist",
      );
      if (res?.success) {
        toast.success("Enforced Strict Allowlist Policy", {
          description: `Evaluated ${res.evaluatedCount} processes · terminated ${res.terminated}.`,
        });
        await fetchStatus(false);
      }
    } catch (err) {
      toast.error("Failed to enforce allowlist", { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleEnforceUniversalLifecycle = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Enforce Universal Lifecycle"); return; }
    setActionInProgress("enforce-universal");
    try {
      const res = await sendHostRequest<{
        deactivatedServices: number;
        terminatedProcesses: number;
        retainedHardware: number;
        servicesStopped?: number;
        servicesStartupDisabled?: number;
        servicesAlreadyOptimized?: number;
        servicesConditionalSkipped?: number;
        servicesProtectedSkipped?: number;
        servicesUnknownSkipped?: number;
        servicesBlocked?: number;
        servicesFailed?: number;
        messages: string[];
      }>("ai-process-killer:enforce-universal-lifecycle");
      if (res) {
        const skippedTotal =
          (res.servicesConditionalSkipped ?? 0) +
          (res.servicesProtectedSkipped ?? 0) +
          (res.servicesUnknownSkipped ?? 0) +
          (res.servicesBlocked ?? 0);
        toast.success("Universal Third-Party Lifecycle Enforced", {
          description:
            res.servicesStopped !== undefined
              ? `Terminated ${res.terminatedProcesses} processes · Stopped ${res.servicesStopped} services · Disabled startup ${res.servicesStartupDisabled ?? 0} · Already optimal ${res.servicesAlreadyOptimized ?? 0} · Skipped ${skippedTotal} · Failed ${res.servicesFailed ?? 0}.`
              : `Deactivated ${res.deactivatedServices} services, terminated ${res.terminatedProcesses} processes, retained ${res.retainedHardware} hardware components.`,
        });
        await fetchStatus(false);
      }
    } catch (err) {
      toast.error("Failed to enforce universal lifecycle", { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleRestoreAll = async () => {
    if (!hasNativeBackend()) { notifyBackendRequired("Restore Original Config"); return; }
    setActionInProgress("restore-all");
    try {
      const res = await sendHostRequest<{ total: number; restored: number; messages: string[] }>(
        "ai-process-killer:restore-all",
      );
      if (res) {
        toast.success("Restored Original Configurations", {
          description: `Restored ${res.restored}/${res.total} components to their original state.`,
        });
        await fetchStatus(false);
      }
    } catch (err) {
      toast.error("Failed to restore configurations", { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleToggleExcludeApp = async (appId: string, currentlyExcluded: boolean) => {
    if (!hasNativeBackend()) return;
    try {
      const next = !currentlyExcluded;
      await sendHostRequest("ai-process-killer:exclude-app", { appId, excluded: next });
      setStatus((s) => ({
        ...s,
        managedApplications: (s.managedApplications || []).map((a) => (a.id === appId ? { ...a, isExcluded: next } : a)),
      }));
      toast.success(next ? "Application excluded" : "Application included");
      await fetchStatus(false);
    } catch (err) {
      toast.error("Failed to update app exclusion", { description: String(err) });
    }
  };

  const handleActivateApp = async (appId: string, appName: string) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`activate-${appId}`);
    try {
      const res = await sendHostRequest<{ success: boolean; activated: number; messages: string[] }>(
        "ai-process-killer:activate-app",
        { appId },
      );
      if (res?.success) {
        toast.success(`Activated components for ${appName}`, {
          description: res.messages.join(" ") || `Activated ${res.activated} components.`,
        });
        await fetchStatus(false);
      }
    } catch (err) {
      toast.error(`Failed to activate ${appName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleCleanupApp = async (appId: string, appName: string) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`cleanup-${appId}`);
    try {
      const res = await sendHostRequest<{ success: boolean; cleaned: number; messages: string[] }>(
        "ai-process-killer:cleanup-app",
        { appId },
      );
      if (res?.success) {
        toast.success(`Cleaned up ${appName}`, {
          description: res.messages.join(" ") || `Cleaned ${res.cleaned} background components.`,
        });
        await fetchStatus(false);
      }
    } catch (err) {
      toast.error(`Failed to clean up ${appName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleLaunchWithDependencies = async (appId: string, appName: string) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`launch-${appId}`);
    try {
      const res = await sendHostRequest<{
        success: boolean;
        launchedProcessId?: number;
        activatedServices: string[];
        message: string;
      }>("ai-process-killer:launch-app", { appId });
      if (res?.success) {
        toast.success(`Launched ${appName} (PID: ${res.launchedProcessId || "active"})`, {
          description: res.message || `Activated services: ${res.activatedServices.join(", ") || "None required"}`,
        });
        await fetchStatus(false);
      } else {
        toast.error(`Launch failed: ${appName}`, { description: res?.message || "Blocked or unavailable" });
      }
    } catch (err) {
      toast.error(`Failed to launch ${appName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleExplicitStop = async (appId: string, componentName: string) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`stop-${componentName}`);
    try {
      const res = await sendHostRequest<{ success: boolean; message: string }>(
        "ai-process-killer:explicit-stop",
        { appId, componentName, reason: "Explicit user stop via AI Process Killer" },
      );
      if (res?.success) {
        toast.success(`Stopped ${componentName}`, { description: res.message });
        await fetchStatus(false);
      } else {
        toast.error(`Failed to stop ${componentName}`, { description: res?.message || "Safety policy blocked" });
      }
    } catch (err) {
      toast.error(`Error stopping ${componentName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleRunMaintenance = async (appId: string, componentName: string) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`maint-${componentName}`);
    try {
      const res = await sendHostRequest<{ success: boolean; message: string }>(
        "ai-process-killer:run-maintenance",
        { appId, componentName },
      );
      if (res?.success) {
        toast.success(`Maintenance completed: ${componentName}`, { description: res.message });
        await fetchStatus(false);
      } else {
        toast.error(`Maintenance failed: ${componentName}`, { description: res?.message });
      }
    } catch (err) {
      toast.error(`Maintenance error for ${componentName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  const handleGovernStartup = async (targetId: string, displayName: string, disable: boolean) => {
    if (!hasNativeBackend()) return;
    setActionInProgress(`startup-${targetId}`);
    try {
      const res = await sendHostRequest<{
        success?: boolean;
        finalState?: string;
        errorCode?: string;
        readBackResult?: string;
        requiresAdmin?: boolean;
        message?: string;
      }>("ai-process-killer:govern-startup", {
        targetId,
        disable,
        reason: disable ? "Third-party startup governance disable" : "Restore original startup state",
      });
      if (res?.success) {
        toast.success(disable ? `Disabled auto-start: ${displayName}` : `Restored auto-start: ${displayName}`, {
          description: res.readBackResult ? `Verified Windows state: ${res.readBackResult}` : res.message,
        });
        await fetchStatus(false);
      } else {
        toast.error(res?.requiresAdmin ? "Administrator privileges required" : `Startup governance blocked: ${displayName}`, {
          description: res?.message || "Protected or failed verification.",
        });
      }
    } catch (err) {
      toast.error(`Failed startup governance for ${displayName}`, { description: String(err) });
    } finally {
      setActionInProgress(null);
    }
  };

  /* ── Derived Table Rows & Authentic Backend Telemetry ──────────────────────────────── */

  const intelRows = useMemo(() => {
    const out: Array<{
      key: string;
      component: ManagedComponentDto;
      app: ManagedApplicationDto | null;
      appName: string;
      publisher: string;
      state: IntelState;
      decision: IntelDecision;
    }> = [];
    const seen = new Set<string>();
    const appsById = new Map((status.managedApplications || []).map((a) => [a.id, a]));

    const push = (c: ManagedComponentDto, app: ManagedApplicationDto | null) => {
      const key = `${c.appId || app?.id || "_"}:${c.id || c.name}`;
      if (seen.has(key)) return;
      seen.add(key);
      const state = deriveIntelState(c);
      out.push({
        key,
        component: c,
        app,
        appName: app?.displayName ?? (c.appId || "System"),
        publisher: c.publisher ?? app?.publisher ?? "",
        state,
        decision: deriveIntelDecision(state),
      });
    };

    for (const app of status.managedApplications || []) {
      for (const c of app.components || []) push({ ...c, appId: app.id }, app);
    }
    for (const c of status.protectedComponents || []) {
      push(c, appsById.get(c.appId) ?? null);
    }

    return out.sort(
      (a, b) =>
        STATE_SORT_ORDER[a.state] - STATE_SORT_ORDER[b.state] ||
        a.component.displayName.localeCompare(b.component.displayName),
    );
  }, [status.managedApplications, status.protectedComponents]);

  const filteredIntelRows = useMemo(() => {
    const q = searchQuery.trim().toLowerCase();
    return intelRows.filter((r) => {
      if (stateFilter === "Startup Entries") {
        const isStartupType =
          r.component.type === "StartupEntry" ||
          r.component.type === "ScheduledTask" ||
          (r.component.type === "WindowsService" &&
            (r.component.currentStartupType === "Automatic" ||
              r.component.currentStartupType === "AutomaticDelayedStart" ||
              r.component.canonicalCategory === "UNWANTED_AUTO_START_CANDIDATE"));
        if (!isStartupType) return false;
      } else if (stateFilter !== "All" && r.state !== stateFilter) {
        return false;
      }
      if (!q) return true;
      return (
        r.component.displayName.toLowerCase().includes(q) ||
        r.component.name.toLowerCase().includes(q) ||
        r.appName.toLowerCase().includes(q) ||
        r.publisher.toLowerCase().includes(q) ||
        (r.component.executablePath ?? "").toLowerCase().includes(q)
      );
    });
  }, [intelRows, searchQuery, stateFilter]);

  const combinedActivity = useMemo(() => {
    const list: Array<{
      id: string;
      at: number;
      ts: string;
      kind: EventKind;
      title: string;
      subject: string;
      message: string;
      ok: boolean;
      source: "activity" | "audit" | "session";
    }> = [];

    for (const a of status.recentActivity || []) {
      list.push({
        id: `a:${a.id}`,
        at: Date.parse(a.timestamp) || 0,
        ts: a.timestamp,
        kind: classifyActionKind(a.action),
        title: a.action || "Backend event",
        subject: [a.appName, a.componentName].filter(Boolean).join(" · "),
        message: a.message || a.result || "Completed",
        ok: a.isSuccess,
        source: "activity",
      });
    }
    for (const e of auditLogs ?? []) {
      list.push({
        id: `l:${e.id}`,
        at: Date.parse(e.timestampUtc) || 0,
        ts: e.timestampUtc,
        kind: classifyActionKind(e.action),
        title: e.action || "Lifecycle event",
        subject: [e.targetType, e.targetName].filter(Boolean).join(" · "),
        message: e.reason || e.details || (e.success ? "Verified" : "Failed"),
        ok: e.success,
        source: "audit",
      });
    }
    for (const s of sessions.length > 0 ? sessions : (status.activeSessions ?? [])) {
      list.push({
        id: `s:${s.sessionId}`,
        at: Date.parse(s.startTimeUtc) || 0,
        ts: s.startTimeUtc,
        kind: "session",
        title: "Application session",
        subject: s.displayName || s.appId,
        message: `Session ${s.state}`,
        ok: true,
        source: "session",
      });
    }
    return list.sort((a, b) => b.at - a.at);
  }, [auditLogs, sessions, status.activeSessions, status.recentActivity]);

  const activeSessionList = sessions.length > 0 ? sessions : (status.activeSessions ?? []);

  const backendPill: { tone: StatusTone; text: string } = !backendConnected
    ? { tone: "muted", text: "Disconnected" }
    : hasLoaded
      ? { tone: "pos", text: "Connected" }
      : { tone: "info", text: "Connecting" };

  const runtimeState = deriveProcessKillerRuntimeState({
    backendConnected,
    hasLoaded,
    status,
  });

  const isMainToggleOn = Boolean(
    status.isEnabled &&
      (status.masterAiEnabled ?? true) &&
      (status.featureEnabled ?? true),
  );

  const protectionPill: { tone: StatusTone; text: string } = !backendConnected || !hasLoaded
    ? { tone: "muted", text: "—" }
    : runtimeState.state === "StartupFailed"
      ? { tone: "neg", text: "Startup Failed" }
      : runtimeState.state === "Starting"
        ? { tone: "info", text: "Starting" }
        : runtimeState.state === "Running" && isMainToggleOn
          ? { tone: "pos", text: "Active" }
          : !isMainToggleOn || runtimeState.state === "Disabled"
            ? { tone: "muted", text: "Paused" }
            : { tone: "warn", text: "Standby" };

  const monitoringPill: { tone: StatusTone; text: string } = !backendConnected
    ? { tone: "warn", text: "Provider Unavailable" }
    : !hasLoaded
      ? { tone: "muted", text: "—" }
      : {
          tone:
            runtimeState.tone === "success"
              ? "pos"
              : runtimeState.tone === "danger"
                ? "neg"
                : runtimeState.tone === "warning"
                  ? "warn"
                  : runtimeState.tone === "cyan"
                    ? "info"
                    : "muted",
          text: runtimeState.label,
        };

  const currentIntervalMin = Math.max(1, status.scanIntervalMinutes ?? 5);
  const lastScanDisplay = backendConnected && hasLoaded
    ? ((status.lastScanUtc || status.lastReconciliationUtc)
        ? formatShortClock(status.lastScanUtc || status.lastReconciliationUtc)
        : "Never")
    : "—";
  const nextScanDisplay = !backendConnected
    ? "Disconnected"
    : !hasLoaded
      ? "—"
      : !isMainToggleOn
        ? "Disabled"
        : runtimeState.state === "StartupFailed"
          ? "Unavailable"
          : status.nextScanUtc
            ? formatShortClock(status.nextScanUtc)
            : (runtimeState.state === "Running" ? "Scheduled" : runtimeState.label);

  return (
    <div className="eo-apk eo-apk-v2">
      {/* ── A. Lovable Summary Hero Card ── */}
      <Card className="eo-apk-engine-card">
        <div className="eo-apk-head">
          <div className="eo-apk-head-text">
            <h2 className="eo-apk-title">AI Process Killer</h2>
            <p className="eo-apk-sub">
              Intelligently manages unnecessary background applications while protecting active apps, drivers and Windows services.
            </p>
          </div>
          <div className="eo-apk-pills">
            <StatusIndicator
              tone={backendPill.tone}
              size="sm"
              label="Backend"
              reserve="Disconnected"
              title={status.lastError ?? undefined}
            >
              {backendPill.text}
            </StatusIndicator>
            <StatusIndicator
              tone={protectionPill.tone}
              size="sm"
              label="Protection"
              reserve="Startup Failed"
              title={
                runtimeState.detail ??
                (protectionPill.text === "Active"
                  ? "Autonomous process protection active"
                  : "Protection is not running")
              }
            >
              {protectionPill.text}
            </StatusIndicator>
            <StatusIndicator
              tone={monitoringPill.tone}
              size="sm"
              label="Monitoring"
              reserve="Active"
              title={status.currentOperation || undefined}
            >
              {monitoringPill.text}
            </StatusIndicator>
          </div>
        </div>

        <dl className="eo-apk-stats" aria-label="AI Process Killer summary">
          <div>
            <dt>Active Apps</dt>
            <dd className="tabular-nums">
              {backendConnected && hasLoaded ? `${status.activeAppsCount} / ${status.totalManagedApps}` : "—"}
            </dd>
          </div>
          <div>
            <dt>Protected</dt>
            <dd className="tabular-nums">
              {backendConnected && hasLoaded ? status.protectedComponentsCount : "—"}
            </dd>
          </div>
          <div>
            <dt>Last Scan</dt>
            <dd className="tabular-nums">{lastScanDisplay}</dd>
          </div>
          <div>
            <dt>Next Scan</dt>
            <dd className="tabular-nums">{nextScanDisplay}</dd>
          </div>
        </dl>

        <div className="mt-2.5 pt-2.5 border-t border-border/40 flex flex-wrap items-center justify-between gap-2 text-[11px] text-muted-foreground">
          <div className="flex flex-wrap items-center gap-3 font-mono">
            <span>Scan Interval: <strong className="text-foreground">{backendConnected && hasLoaded ? formatInterval(currentIntervalMin).replace("Every ", "") : "—"}</strong></span>
            <span>User Protected Apps: <strong className="text-foreground">{backendConnected && hasLoaded ? (status.protectedAppIds?.length ?? 0) : "—"}</strong></span>
          </div>
          <Btn
            size="sm"
            variant="toggle"
            pressed={configureOpen}
            onClick={handleOpenConfigureSettings}
            title="Configure AI Process Killer scan interval"
          >
            <Settings2 className="h-3 w-3" />
            Configure Settings
          </Btn>
        </div>
      </Card>

      <Modal
        open={configureOpen}
        onClose={handleCloseConfigureSettings}
        title="Configure Settings"
        sub="Choose how often AI Process Killer scans background components."
        width="max-w-md"
        icon={<Settings2 className="h-4 w-4" />}
        footer={
          <>
            <Btn
              size="sm"
              variant="quiet"
              disabled={savingInterval}
              onClick={handleCloseConfigureSettings}
            >
              Cancel
            </Btn>
            <Btn
              size="sm"
              variant="primary"
              disabled={!backendConnected || savingInterval || (isDraftCustom && !draftCustomCheck.ok)}
              onClick={() => void handleSaveConfigureSettings()}
            >
              {savingInterval ? "Saving…" : "Save"}
            </Btn>
          </>
        }
      >
        <div className="space-y-3 text-[12px]">
          <Segmented
            label="AI Process Killer scan interval"
            fill
            options={[...APK_PRESET_LABELS, "Custom"]}
            value={isDraftCustom ? "Custom" : draftSelection}
            onChange={(v) => {
              setIntervalError(null);
              if (v === "Custom") {
                setDraftSelection("Custom");
                if (!draftCustomInput.trim()) setDraftCustomInput(String(currentIntervalMin));
                return;
              }
              setDraftSelection(v);
            }}
          />

          {isDraftCustom && (
            <div className="eo-swap flex flex-wrap items-center gap-2 pt-1">
              <label htmlFor="eo-apk-custom-interval" className="text-[11.5px] font-semibold text-foreground">
                Every
              </label>
              <input
                id="eo-apk-custom-interval"
                inputMode="numeric"
                value={draftCustomInput}
                aria-invalid={!draftCustomCheck.ok}
                onChange={(e) => {
                  setIntervalError(null);
                  setDraftCustomInput(e.target.value);
                }}
                onKeyDown={(e) => {
                  if (e.key === "Enter" && draftCustomCheck.ok && !savingInterval) {
                    void handleSaveConfigureSettings();
                  }
                }}
                className={cn(
                  "eo-input h-8 w-20 font-mono",
                  !draftCustomCheck.ok && "eo-input-invalid",
                )}
              />
              <Segmented
                label="Custom interval unit"
                options={["minutes", "hours"]}
                value={draftCustomUnit}
                onChange={(v) => {
                  setIntervalError(null);
                  setDraftCustomUnit(v as IntervalUnit);
                }}
              />
              <span className={cn("w-full text-[11px]", !draftCustomCheck.ok ? "text-destructive" : "text-muted-foreground")}>
                {!draftCustomCheck.ok ? draftCustomCheck.error : "1 minute to 24 hours, whole minutes."}
              </span>
            </div>
          )}

          {intervalError && (
            <div
              role="alert"
              className="rounded-md border border-destructive/40 bg-destructive/10 px-2.5 py-2 text-[11.5px] text-destructive"
            >
              {intervalError}
            </div>
          )}
        </div>
      </Modal>

      {!backendConnected && (
        <Card className="p-3 border border-warning/40 bg-warning/10 flex flex-wrap items-center justify-between gap-2 text-xs text-warning">
          <div className="flex items-center gap-2">
            <AlertTriangle className="h-4 w-4 shrink-0" />
            <span>
              <strong>Provider Unavailable</strong> — Background process governance service is disconnected. Connect to scan live Windows processes, services, and startup entries.
            </span>
          </div>
          <Btn
            size="sm"
            variant="primary"
            onClick={() => void reconnectBackend().then(() => handleScanAndRefresh())}
          >
            Reconnect / Retry
          </Btn>
        </Card>
      )}

      {status.isInstallationInProgress && (
        <Card className="p-2.5 border border-warning/40 bg-warning/10 flex items-center justify-between gap-3 text-xs text-warning">
          <div className="flex items-center gap-2">
            <AlertTriangle className="h-4 w-4 shrink-0" />
            <span>
              <strong>Active Installation Deferred:</strong> {status.activeInstallerDetails || "Installation in progress"}
            </span>
          </div>
          <Badge tone="warning">INSTALLATION PROTECTED</Badge>
        </Card>
      )}

      {/* ── B. Background Application Intelligence (Lovable 4-Column Table Layout) ── */}
      <Card className="eo-apk-intel">
        <SectionTitle
          title="Background Application Intelligence"
          badge={
            <span className="eo-opt-count tabular-nums">
              {backendConnected && hasLoaded ? filteredIntelRows.length : "—"}
            </span>
          }
          sub="Live application and service protection decisions for managed applications."
          right={
            <div className="flex items-center gap-1.5">
              <Btn
                size="sm"
                variant="toggle"
                pressed={loading}
                disabled={!backendConnected || loading}
                onClick={() => void handleScanAndRefresh()}
                title="Run live Windows process and service scan"
              >
                <RefreshCw className={cn("h-3 w-3", loading && "animate-spin")} />
                Scan
              </Btn>
              <Btn
                size="sm"
                variant="toggle"
                pressed={policiesOpen}
                onClick={() => setPoliciesOpen((v) => !v)}
                title="Engine controls, lifecycle policies and active sessions"
              >
                <SlidersHorizontal className="h-3 w-3" />
                Policies
              </Btn>
            </div>
          }
        />

        {policiesOpen && (
          <div className="mb-3 rounded-lg border border-border/60 bg-window/50 p-3 space-y-2.5 text-[11px]">
            <div className="flex flex-wrap items-center justify-between gap-2 pb-2 border-b border-border/40">
              <div className="flex flex-wrap items-center gap-1.5">
                <Btn
                  size="sm"
                  variant="toggle"
                  disabled={!backendConnected || actionInProgress === "enforce-allowlist"}
                  onClick={() => void handleEnforceAllowlist()}
                >
                  <ShieldAlert className="h-3 w-3 text-cyan" />
                  Enforce Allowlist
                </Btn>
                <Btn
                  size="sm"
                  variant="toggle"
                  disabled={!backendConnected || actionInProgress === "enforce-universal"}
                  onClick={() => void handleEnforceUniversalLifecycle()}
                >
                  <ShieldCheck className="h-3 w-3 text-cyan" />
                  Universal Lifecycle
                </Btn>
                <Btn
                  size="sm"
                  variant="danger"
                  disabled={!backendConnected || actionInProgress === "restore-all"}
                  onClick={() => void handleRestoreAll()}
                >
                  <RotateCcw className="h-3 w-3" />
                  Restore Original
                </Btn>
              </div>
              <span className="text-muted-foreground font-mono">
                Active sessions: <strong className="text-foreground">{activeSessionList.length}</strong> · Recovery:{" "}
                <strong className="text-foreground">{status.lastRecoveryStatus || "Verified"}</strong>
              </span>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-3 lg:grid-cols-6 gap-2.5">
              <div className="flex items-center justify-between gap-2">
                <span>Auto Activation</span>
                <Toggle
                  label="Auto Activation"
                  on={status.autoActivationEnabled}
                  onChange={() => void handleToggleAutoActivation()}
                />
              </div>
              <div className="flex items-center justify-between gap-2">
                <span>Auto Cleanup</span>
                <Toggle
                  label="Auto Cleanup"
                  on={status.autoCleanupEnabled}
                  onChange={() => void handleToggleAutoCleanup()}
                />
              </div>
              <div className="flex items-center justify-between gap-2">
                <span>Strict Allowlist</span>
                <Toggle
                  label="Strict Allowlist"
                  on={status.strictAllowlistOnlyMode}
                  onChange={() => void handleToggleStrictAllowlist()}
                />
              </div>
              <div className="flex items-center justify-between gap-2">
                <span>Condition-Aware</span>
                <Toggle
                  label="Condition-Aware"
                  on={status.conditionAwareLifecycleEnabled ?? true}
                  onChange={() => void handleToggleConditionAware()}
                />
              </div>
              <div className="flex items-center justify-between gap-2">
                <span>Keep HW Profiles</span>
                <Toggle
                  label="Keep HW Profiles"
                  on={status.keepHardwareProfilesActive ?? true}
                  onChange={() => void handleToggleKeepHardwareProfiles()}
                />
              </div>
              <div className="flex items-center justify-between gap-1.5">
                <span>Grace Period</span>
                <div className="flex items-center gap-1">
                  {[5, 10, 20].map((sec) => (
                    <button
                      key={sec}
                      type="button"
                      onClick={() => void handleSetGracePeriod(sec)}
                      className={cn(
                        "px-1.5 py-0.5 rounded text-[10.5px] font-semibold",
                        status.gracePeriodSeconds === sec
                          ? "bg-cyan/20 border border-cyan/40 text-cyan"
                          : "bg-muted/40 text-muted-foreground hover:bg-muted",
                      )}
                    >
                      {sec}s
                    </button>
                  ))}
                </div>
              </div>
            </div>

            <div className="pt-2.5 border-t border-border/40 flex flex-wrap items-center justify-between gap-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-muted-foreground font-medium">Protected Apps:</span>
                <input
                  type="text"
                  aria-label="Add protected app or process"
                  placeholder="Protect app (e.g. AfterFX)"
                  value={protectAppInput}
                  onChange={(e) => setProtectAppInput(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === "Enter" && protectAppInput.trim()) {
                      void handleProtectAppToggle(protectAppInput, true);
                    }
                  }}
                  className="w-44 px-2 py-0.5 rounded border border-border/60 bg-background/60 text-[11px] text-foreground"
                />
                <button
                  type="button"
                  onClick={() => void handleProtectAppToggle(protectAppInput, true)}
                  disabled={!protectAppInput.trim()}
                  className="px-2 py-0.5 rounded text-[10.5px] font-semibold bg-cyan/15 border border-cyan/30 text-cyan disabled:opacity-40"
                >
                  Protect
                </button>
                {(status.protectedAppIds ?? []).map((appId) => (
                  <span
                    key={appId}
                    className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-success/15 border border-success/30 text-success text-[10.5px] font-mono"
                  >
                    {appId}
                    <button
                      type="button"
                      aria-label={`Remove protection for ${appId}`}
                      onClick={() => void handleProtectAppToggle(appId, false)}
                      className="hover:text-foreground ml-0.5"
                    >
                      ×
                    </button>
                  </span>
                ))}
              </div>
            </div>
          </div>
        )}

        <div className="eo-apk-tools">
          <OptSearch
            label="Search applications"
            placeholder="Search application or component…"
            value={searchQuery}
            onChange={setSearchQuery}
          />
          <div className="eo-apk-filter">
            <PremiumSelect
              size="sm"
              label="State"
              value={stateFilter}
              onChange={setStateFilter}
              options={STATE_OPTIONS}
            />
          </div>
        </div>

        <div className="eo-apk-table" role="table" aria-label="Background applications and components">
          <div className="eo-apk-row eo-apk-th" role="row">
            <span role="columnheader">Application / Component</span>
            <span role="columnheader">Type</span>
            <span role="columnheader">State</span>
            <span role="columnheader">Decision</span>
            <span role="columnheader" />
          </div>

          {!backendConnected || !hasLoaded ? (
            <OptEmptyState kind="empty">
              {!backendConnected
                ? "Scanning for installed applications — no background application data"
                : "No background application data"}
            </OptEmptyState>
          ) : intelRows.length === 0 ? (
            <OptEmptyState kind="empty">No background applications reported</OptEmptyState>
          ) : filteredIntelRows.length === 0 ? (
            <OptEmptyState kind="empty">No matches</OptEmptyState>
          ) : (
            filteredIntelRows.map((r) => {
              const c = r.component;
              const isOpen = openRowKey === r.key;
              const appSessions = activeSessionList.filter((s) => r.app && s.appId === r.app.id);
              const isProtected = r.state === "Protected" || r.state === "Ineligible";
              const rowHistory = combinedActivity.filter((e) =>
                [c.name, c.displayName, r.appName].some((n) => n && e.subject.toLowerCase().includes(n.toLowerCase())),
              );

              return (
                <Fragment key={r.key}>
                  <div className="eo-apk-row" role="row" data-open={isOpen || undefined}>
                    <span role="cell" className="min-w-0">
                      <button
                        type="button"
                        className="eo-apk-name"
                        aria-expanded={isOpen}
                        onClick={() => setOpenRowKey(isOpen ? null : r.key)}
                      >
                        <span className="min-w-0">
                          <b className="flex items-center gap-1.5 truncate" title={c.displayName}>
                            <span className="truncate">{c.displayName}</span>
                            {c.isNewlyDiscovered && (
                              <Badge tone="warning" className="shrink-0">NEW</Badge>
                            )}
                          </b>
                          <small className="block truncate" title={[r.appName, r.publisher, c.currentStartupType, c.currentRunningState, c.governanceState].filter(Boolean).join(" · ")}>
                            {[r.appName, r.publisher || undefined, c.currentStartupType, c.currentRunningState, c.governanceState || undefined].filter(Boolean).join(" · ")}
                          </small>
                        </span>
                      </button>
                    </span>
                    <span role="cell" className="truncate">{TYPE_DISPLAY[c.type] ?? c.type}</span>
                    <span role="cell">
                      <StatusIndicator tone={STATE_TONE[r.state]} size="sm">
                        {r.state}
                      </StatusIndicator>
                    </span>
                    <span role="cell">
                      <StatusIndicator
                        tone={DECISION_TONE[r.decision]}
                        size="sm"
                        title={c.classificationReason || undefined}
                      >
                        {r.decision}
                      </StatusIndicator>
                    </span>
                    <span role="cell">
                      <button
                        type="button"
                        className="eo-apk-chev"
                        aria-label={`${isOpen ? "Hide" : "Show"} details for ${c.displayName}`}
                        aria-expanded={isOpen}
                        onClick={() => setOpenRowKey(isOpen ? null : r.key)}
                      >
                        <ChevronDown
                          aria-hidden="true"
                          className={cn("eo-chevron h-3.5 w-3.5", isOpen && "rotate-180 text-cyan")}
                        />
                      </button>
                    </span>
                  </div>

                  {isOpen && (
                    <div className="eo-apk-details" role="region" aria-label={`${c.displayName} details`}>
                      <section>
                        <h4>Identity</h4>
                        <dl>
                          <div><dt>Name</dt><dd className="font-mono" title={c.name}>{c.name}</dd></div>
                          <div><dt>Application</dt><dd>{r.appName}</dd></div>
                          <div><dt>Category</dt><dd className="font-mono">{c.canonicalCategory || c.classification}</dd></div>
                          <div><dt>Publisher</dt><dd>{r.publisher || "Not reported"}</dd></div>
                          <div><dt>Signature</dt><dd>{c.isSignatureValid ? `Verified (${c.signerSubject || r.publisher || "Signed"})` : (c.signerSubject || "Unsigned / Unverified")}</dd></div>
                          {c.governanceState && <div><dt>Governance</dt><dd className="font-mono">{c.governanceState}</dd></div>}
                          <div><dt>Executable</dt><dd className="font-mono truncate" title={c.executablePath || "Not reported"}>{c.executablePath || "Not reported"}</dd></div>
                          <div><dt>Current state</dt><dd>{c.currentRunningState}</dd></div>
                          {c.startupOrigin && <div><dt>Startup source</dt><dd className="truncate" title={c.startupOrigin}>{c.startupOrigin}</dd></div>}
                          <div>
                            <dt>Startup type</dt>
                            <dd>
                              {c.currentStartupType === c.originalStartupType
                                ? c.currentStartupType
                                : `${c.currentStartupType} (was ${c.originalStartupType})`}
                            </dd>
                          </div>
                        </dl>
                      </section>

                      <section>
                        <h4>Classification, Protection &amp; Dependencies</h4>
                        <dl>
                          <div>
                            <dt>Classification reason</dt>
                            <dd>{c.classificationReason || "Classified by unified Windows discovery & session policy."}</dd>
                          </div>
                          <div>
                            <dt>Protection reason</dt>
                            <dd>{c.protectionReason || (isProtected ? c.classificationReason || "Protected by SafetyKernel policy." : "Not protected (safe closed-app background candidate)")}</dd>
                          </div>
                          <div>
                            <dt>Recommended action</dt>
                            <dd>{c.recommendedAction || r.decision}</dd>
                          </div>
                          <div><dt>Depends on</dt><dd>{c.servicesDependedOn?.length ? c.servicesDependedOn.join(", ") : "None reported"}</dd></div>
                          <div><dt>Dependents</dt><dd>{c.dependentServices?.length ? c.dependentServices.join(", ") : "None reported"}</dd></div>
                          <div><dt>Shared with</dt><dd>{c.sharedWithAppIds?.length ? c.sharedWithAppIds.join(", ") : "None reported"}</dd></div>
                        </dl>
                        <h4>Lifecycle history</h4>
                        {rowHistory.length ? (
                          <ul className="eo-apk-history">
                            {rowHistory.slice(0, 4).map((e) => (
                              <li key={e.id} data-ok={e.ok || undefined}>
                                <b>{e.title}</b>
                                <span>{formatShortClock(e.ts)} · {e.message}</span>
                              </li>
                            ))}
                          </ul>
                        ) : (
                          <p className="eo-apk-muted">No backend events for this component yet.</p>
                        )}
                      </section>

                      <section>
                        <h4>Application Session &amp; Controls</h4>
                        <dl>
                          <div>
                            <dt>App state</dt>
                            <dd>
                              {r.app
                                ? r.app.state === "GracePeriod"
                                  ? `Grace period · ${r.app.gracePeriodRemainingSeconds}s`
                                  : r.app.state
                                : "Standalone"}
                            </dd>
                          </div>
                          <div>
                            <dt>Active sessions</dt>
                            <dd>{appSessions.length ? appSessions.map((x) => `${x.displayName || x.appId} · ${x.state}`).join(", ") : "None reported"}</dd>
                          </div>
                          <div><dt>RAM / PIDs</dt><dd>{r.app ? `${r.app.totalWorkingSetMb} MB · ${r.app.activeProcessCount} PID(s)` : "—"}</dd></div>
                        </dl>

                        <div className="flex flex-wrap gap-1.5 mt-2">
                          {r.app && (
                            <>
                              <Btn
                                size="sm"
                                variant="toggle"
                                disabled={r.app.isExcluded || isProtected || actionInProgress === `launch-${r.app.id}`}
                                disabledReason={
                                  r.app.isExcluded
                                    ? "Excluded from AI Process Killer management"
                                    : isProtected
                                      ? (c.classificationReason || "Blocked by Safety Policy")
                                      : undefined
                                }
                                onClick={() => void handleLaunchWithDependencies(r.app!.id, r.appName)}
                              >
                                <Rocket className="h-3 w-3" />
                                Launch
                              </Btn>
                              <Btn
                                size="sm"
                                variant="toggle"
                                disabled={r.app.isExcluded || isProtected || actionInProgress === `activate-${r.app.id}`}
                                disabledReason={
                                  r.app.isExcluded
                                    ? "Excluded from AI Process Killer management"
                                    : isProtected
                                      ? (c.classificationReason || "Blocked by Safety Policy")
                                      : undefined
                                }
                                onClick={() => void handleActivateApp(r.app!.id, r.appName)}
                              >
                                <Play className="h-3 w-3" />
                                Activate
                              </Btn>
                              <Btn
                                size="sm"
                                variant="toggle"
                                disabled={r.app.isExcluded || isProtected || actionInProgress === `cleanup-${r.app.id}`}
                                onClick={() => void handleCleanupApp(r.app!.id, r.appName)}
                              >
                                <Square className="h-3 w-3" />
                                Clean Up
                              </Btn>
                              <Btn
                                size="sm"
                                variant="toggle"
                                pressed={r.app.isExcluded}
                                onClick={() => void handleToggleExcludeApp(r.app!.id, r.app!.isExcluded)}
                              >
                                {r.app.isExcluded ? "Include App" : "Exclude App"}
                              </Btn>
                            </>
                          )}
                          {(c.role === "Updater" || c.role === "Maintenance") && (
                            <Btn
                              size="sm"
                              variant="toggle"
                              disabled={actionInProgress === `maint-${c.name}`}
                              onClick={() => void handleRunMaintenance(c.appId, c.name)}
                            >
                              <Wrench className="h-3 w-3" />
                              Maintenance
                            </Btn>
                          )}
                          {(c.type === "StartupEntry" || c.type === "ScheduledTask" || c.type === "WindowsService") &&
                            c.canonicalCategory === "UNWANTED_AUTO_START_CANDIDATE" && (
                              <Btn
                                size="sm"
                                variant={c.currentStartupType === "Disabled" || c.currentStartupType === "Manual" ? "toggle" : "danger"}
                                disabled={actionInProgress === `startup-${c.id}`}
                                onClick={() =>
                                  void handleGovernStartup(
                                    c.id,
                                    c.displayName,
                                    c.currentStartupType !== "Disabled" && c.currentStartupType !== "Manual",
                                  )
                                }
                              >
                                <ShieldCheck className="h-3 w-3" />
                                {c.currentStartupType === "Disabled" || c.currentStartupType === "Manual"
                                  ? "Restore Auto-Start"
                                  : "Disable Auto-Start"}
                              </Btn>
                            )}
                          {!isProtected && c.currentRunningState === "Running" && (
                            <Btn
                              size="sm"
                              variant="danger"
                              disabled={actionInProgress === `stop-${c.name}`}
                              onClick={() => void handleExplicitStop(c.appId, c.name)}
                            >
                              <Square className="h-3 w-3" />
                              Stop Component
                            </Btn>
                          )}
                        </div>
                      </section>
                    </div>
                  )}
                </Fragment>
              );
            })
          )}
        </div>
      </Card>

      {/* ── C. Recent Activity Feed (Lovable Timeline) ── */}
      <Card className="eo-apk-log">
        <SectionTitle title="Recent Activity" />
        {combinedActivity.length === 0 ? (
          <OptEmptyState kind="empty">No recent activity</OptEmptyState>
        ) : (
          <ol className="eo-apk-events">
            {combinedActivity.slice(0, 8).map((e) => {
              const Icon = EVENT_ICON[e.kind];
              return (
                <li key={e.id} className="eo-apk-event" data-kind={e.kind} data-ok={e.ok || undefined}>
                  <span className="eo-apk-event-icon" aria-hidden="true">
                    <Icon className="h-3 w-3" />
                  </span>
                  <b className="truncate" title={e.title}>{e.title}</b>
                  <span className="truncate" title={e.subject}>{e.subject}</span>
                  <span className="eo-apk-event-res truncate" title={e.message}>
                    {e.message}
                  </span>
                  <time className="tabular-nums">{formatShortClock(e.ts)}</time>
                </li>
              );
            })}
          </ol>
        )}
      </Card>
    </div>
  );
}
