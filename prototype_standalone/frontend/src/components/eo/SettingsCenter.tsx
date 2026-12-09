// Settings & Control Center: one page with a category navigation, settings search and compact
// sections. Theme + effect controls come from ThemeSettings.tsx; preferences are saved
// in settingsStore.
import { useEffect, useState, type ReactNode } from "react";
import { Link, useBlocker } from "@tanstack/react-router";
import {
  ChevronRight,
  Copy,
  Cpu,
  Download,
  Gauge,
  LayoutDashboard,
  Palette,
  Power,
  RefreshCw,
  Rocket,
  ScrollText,
  Search,
  Server,
  ShieldCheck,
  SlidersHorizontal,
  Sparkles,
  Trash2,
  type LucideIcon,
} from "lucide-react";
import { Btn, KV, Modal, PageHeader, Toggle, btnProps } from "./kit";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { reconnectBackend, useConnectionState, type ConnectionSnapshot } from "@/lib/eo/connectionStore";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { toast } from "sonner";
import { Segmented } from "./controls";
import { PremiumSelect } from "./dropdown";
import { AppearanceSection, MotionSection, saveDraftWithToast } from "./ThemeSettings";
import { SettingRow, SettingsCard, StatusDot } from "./settingsUi";
import { StatusIndicator } from "./StatusIndicator";
import { resetAppPrefs, setAppPrefs, useAppPrefs } from "./appPrefsStore";
import { useAutoOptimize } from "./autoOptimizeStore";
import { deriveAutoPhase } from "./AutoOptimizePanel";
import {
  onSettingsCategoryRequest,
  restoreSettingsDefaults,
  setSettings,
  takeSettingsCategoryRequest,
  useConfigVerification,
  useSettings,
  useSettingsSaveStatus,
  toggleAutoOptimization,
  toggleAiOptimization,
} from "./settingsStore";
import { discardThemeDraft, hasThemeDraft, resetThemeToDefault, resolveSaved, useThemeState } from "./themeStore";
import { useAppearance } from "./Appearance";
import { useServiceHealth } from "./ServiceStatus";
import { SOURCE_LABEL, STATE_LABEL } from "@/lib/eo/serviceHealth";
import { isDirty } from "@/lib/eo/theme";
import {
  LOG_RETENTION_DAYS,
  MONITOR_INTERVALS,
  PERFORMANCE_MODES,
  SETTINGS_CATEGORIES,
  categoryLabel,
  intervalLabel,
  isCustomized,
  needsSafetyConfirm,
  performanceLabel,
  retentionLabel,
  safetyStatus,
  searchSettings,
  serviceDisabledReason,
  unverifiedLabel,
  type ConfigVerification,
  type LogRetention,
  type MonitorInterval,
  type PerformanceMode,
  type SafetyKey,
  type SettingsCategory,
  type VerifiedLabel,
} from "@/lib/eo/settings";
import { cn } from "@/lib/utils";

const ICONS: Record<SettingsCategory, LucideIcon> = {
  overview: LayoutDashboard,
  general: SlidersHorizontal,
  appearance: Palette,
  backend: Server,
  engine: Rocket,
  startup: Power,
  safety: ShieldCheck,
  logs: ScrollText,
  system: Cpu,
};

type Tone = "success" | "warning" | "danger" | "muted" | "cyan";

function useServiceLock(): string | null {
  const reason = serviceDisabledReason(useIsBackendConnected());
  const saving = useSettingsSaveStatus().status === "saving";
  return reason ?? (saving ? "Saving and verifying with the system engine…" : null);
}

function VerifiedValue({ v }: { v: VerifiedLabel }) {
  return (
    <span
      className="eo-set-value"
      data-tone={v.verified ? undefined : v.tone}
      title={v.verified ? "Reported by the system engine" : "The system engine has not confirmed this value."}
    >
      {v.label}
    </span>
  );
}

function ServiceToggle({
  label,
  on,
  onChange,
  lock,
  verification,
}: {
  label: string;
  on: boolean;
  onChange: (on: boolean) => void;
  lock: string | null;
  verification: ConfigVerification;
}) {
  const unknown = unverifiedLabel(verification);
  if (unknown) return <VerifiedValue v={unknown} />;
  return <Toggle label={label} on={on} disabledReason={lock} onChange={onChange} />;
}

const MODE_LABEL: Record<ConnectionSnapshot["backendMode"], string> = {
  "windows-service": "Windows service",
  "desktop-host-engine": "Desktop host engine",
  none: "Not connected",
};
const PHASE_LABEL: Record<ConnectionSnapshot["phase"], string> = {
  INITIALIZING: "Starting",
  CONNECTING: "Connecting",
  CONNECTED: "Connected",
  DISCONNECTED: "Disconnected",
};
const effectivePhase = (p: ConnectionSnapshot["phase"]): ConnectionSnapshot["phase"] => (hasNativeBackend() ? p : "DISCONNECTED");
const phaseTone = (p: ConnectionSnapshot["phase"]): Tone => {
  const e = effectivePhase(p);
  return e === "CONNECTED" ? "success" : e === "DISCONNECTED" ? "danger" : "warning";
};

/* ───────── Overview ───────── */
function Tile({
  label,
  value,
  sub,
  tone,
  icon: Icon,
  cta,
  onOpen,
}: {
  label: string;
  value: string;
  sub: string;
  tone: Tone;
  icon: LucideIcon;
  cta: string;
  onOpen: () => void;
}) {
  return (
    <button type="button" className="eo-set-tile" data-tone={tone} onClick={onOpen}>
      <span className="eo-set-tile-head">
        <span className="eo-label text-muted-foreground">{label}</span>
        <span className="eo-set-tile-icon" aria-hidden="true">
          <Icon className="h-3.5 w-3.5" />
        </span>
      </span>
      <span className="eo-set-tile-value" title={value}>{value}</span>
      <span className="eo-set-tile-sub" title={sub}>{sub}</span>
      <span className="eo-set-tile-cta">
        {cta}
        <ChevronRight aria-hidden="true" className="h-3 w-3" />
      </span>
    </button>
  );
}

function OverviewSection({ open, onRestore }: { open: (c: SettingsCategory) => void; onRestore: () => void }) {
  const s = useSettings();
  const conn = useConnectionState();
  const verification = useConfigVerification();
  const theme = useThemeState();
  const appearance = useAppearance();
  const saved = resolveSaved(theme);
  const dirty = isDirty(theme);
  const motionLabel =
    appearance.motion === "Off" ? "Off" : appearance.motion === "Reduced" ? "Reduced motion" : "Full motion";
  const safe = safetyStatus(s) === "protected";
  const customized = isCustomized(s);
  const unknown = unverifiedLabel(verification);
  return (
    <div className="eo-set-overview">
      <SettingsCard id="overview-status" className="eo-set-grow" title="CONFIGURATION OVERVIEW" sub="Synchronized across User Profile and Control Center.">
        <div className="eo-set-tiles">
          <Tile
            label="Active Theme"
            icon={Palette}
            cta="Appearance"
            value={saved.name}
            sub={dirty ? "Unsaved changes in preview" : "Saved"}
            tone={dirty ? "warning" : "cyan"}
            onOpen={() => open("appearance")}
          />
          <Tile
            label="Motion Status"
            icon={Sparkles}
            cta="Appearance"
            value={motionLabel}
            sub={appearance.lightweight ? "Lightweight rendering on" : appearance.transitions ? "Page transitions on" : "Page transitions off"}
            tone={appearance.motion === "Full" ? "success" : "muted"}
            onOpen={() => open("appearance")}
          />
          <Tile
            label="System Engine"
            icon={Server}
            cta="System Engine"
            value={PHASE_LABEL[effectivePhase(conn.phase)]}
            sub={MODE_LABEL[conn.backendMode]}
            tone={phaseTone(conn.phase)}
            onOpen={() => open("backend")}
          />
          <Tile
            label="Performance Mode"
            icon={Gauge}
            cta="System Information"
            value={unknown ? unknown.label : performanceLabel(s.performanceMode)}
            sub={`Updates every ${intervalLabel(s.monitorIntervalSec).replace(/ \(.*\)$/, "")}`}
            tone={unknown ? unknown.tone : "cyan"}
            onOpen={() => open("system")}
          />
          <Tile
            label="Safety Status"
            icon={ShieldCheck}
            cta="Safety & Recovery"
            value={unknown ? unknown.label : safe ? "Fully protected" : "Reduced protection"}
            sub={safe ? "Confirmations and backups on" : "A safeguard is turned off"}
            tone={unknown ? unknown.tone : safe ? "success" : "warning"}
            onOpen={() => open("safety")}
          />
          <Tile
            label="Configuration"
            icon={LayoutDashboard}
            cta={dirty ? "Review theme changes" : "General preferences"}
            value={dirty ? "Unsaved theme" : customized ? "Customized" : "Default"}
            sub="Canonical local + service state"
            tone={dirty ? "warning" : customized ? "cyan" : "success"}
            onOpen={() => open(dirty ? "appearance" : "general")}
          />
        </div>
      </SettingsCard>
      <SettingsCard id="restore-defaults" title="QUICK ACTIONS" sub="Common changes, one click away.">
        <div className="eo-set-actions">
          <Btn size="sm" onClick={() => open("appearance")}>
            <Palette aria-hidden="true" className="h-3.5 w-3.5" />
            Theme &amp; motion
          </Btn>
          <Btn size="sm" onClick={() => open("general")}>
            <SlidersHorizontal aria-hidden="true" className="h-3.5 w-3.5" />
            General preferences
          </Btn>
          <Btn size="sm" variant="danger" onClick={onRestore}>
            Reset settings
          </Btn>
        </div>
      </SettingsCard>
    </div>
  );
}

/* ───────── General ───────── */
function GeneralSection({ onReset }: { onReset: () => void }) {
  const s = useSettings();
  const lock = useServiceLock();
  const v = useConfigVerification();
  const prefs = useAppPrefs();
  return (
    <SettingsCard title="GENERAL" sub="App preferences stored on this device.">
      <SettingRow id="general-language" title="Language" desc="More languages are not available yet.">
        <span className="eo-set-value">English</span>
      </SettingRow>
      <SettingRow id="general-confirm-exit" title="Ask before closing" desc="Confirm when you press the window's Close button." scope="local">
        <Toggle label="Ask before closing" on={prefs.confirmExit} onChange={(on) => setAppPrefs({ confirmExit: on })} />
      </SettingRow>
      <SettingRow id="general-last-page" title="Remember last opened page" desc="Open where you left off instead of the Dashboard." scope="local">
        <Toggle label="Remember last opened page" on={prefs.rememberLastPage} onChange={(on) => setAppPrefs({ rememberLastPage: on })} />
      </SettingRow>
      <SettingRow id="restore-defaults" title="Reset preferences" desc="Return app, theme, motion and engine preferences to defaults.">
        <Btn size="sm" variant="danger" onClick={onReset}>Reset</Btn>
      </SettingRow>
    </SettingsCard>
  );
}

/* ───────── System Engine / Backend ───────── */
function BackendSection() {
  const conn = useConnectionState();
  const h = useServiceHealth();
  const [reconnecting, setReconnecting] = useState(false);
  const serviceTone: Tone = h.state === "online" ? "success" : h.state === "offline" ? "danger" : "warning";
  return (
    <div className="space-y-3">
      <SettingsCard
        id="backend-connection"
        title="SYSTEM ENGINE CONNECTION"
        sub="Live WebView2 host bridge and Named Pipe service handshake."
        right={
          <Btn
            size="sm"
            loading={reconnecting}
            onClick={() => {
              setReconnecting(true);
              void reconnectBackend().finally(() => setReconnecting(false));
            }}
          >
            <RefreshCw aria-hidden="true" className="h-3.5 w-3.5" />
            Reconnect
          </Btn>
        }
      >
        <KV k="Connection State" v={<StatusDot tone={phaseTone(conn.phase)}>{PHASE_LABEL[effectivePhase(conn.phase)].toUpperCase()}</StatusDot>} />
        <KV k="Windows Service Pipe" v={<StatusDot tone={conn.serviceConnected ? "success" : "warning"}>{conn.serviceConnected ? "CONNECTED" : "OFFLINE (HOST FALLBACK)"}</StatusDot>} />
        <KV k="Execution Mode" v={MODE_LABEL[conn.backendMode]} />
        <KV k="IPC Pipe" v={conn.pipeName ?? "Not bound"} mono />
        <KV k="Detail" v={conn.message} />
      </SettingsCard>
      <SettingsCard id="backend-health" title="SERVICE HEALTH">
        <KV k="Service Status" v={<StatusDot tone={serviceTone}>{STATE_LABEL[h.state]}</StatusDot>} />
        <KV k="Source" v={h.source ? SOURCE_LABEL[h.source] : "Detecting…"} />
        <KV k="Last Check" v={h.last ? new Date(h.last.at).toLocaleTimeString() : "—"} />
      </SettingsCard>
    </div>
  );
}

/* ───────── Optimization Engine ───────── */
function EngineSection() {
  const s = useSettings();
  const lock = useServiceLock();
  const v = useConfigVerification();
  return (
    <SettingsCard title="OPTIMIZATION ENGINE" sub="How optimizations are evaluated and executed.">
      <SettingRow
        id="engine-adaptive"
        title="Adaptive Hardware Detection"
        desc="Inspect CPU architecture, GPU drivers and thermals before applying profile rules."
        scope="service"
      >
        <ServiceToggle verification={v} label="Adaptive Hardware Detection" on={s.adaptiveHardwareDetectionEnabled} lock={lock} onChange={(on) => setSettings({ adaptiveHardwareDetectionEnabled: on })} />
      </SettingRow>
      <SettingRow
        id="engine-scan"
        title="Automatic Scan"
        desc="Check hardware eligibility automatically when loading optimization pages."
        scope="service"
      >
        <ServiceToggle verification={v} label="Automatic Scan" on={s.automaticScanEnabled} lock={lock} onChange={(on) => setSettings({ automaticScanEnabled: on })} />
      </SettingRow>
      <SettingRow
        id="engine-exec"
        title="Automatic Execution"
        desc="Allow eligible optimizations to run automatically during maintenance cycles."
        scope="service"
      >
        <ServiceToggle verification={v} label="Automatic Execution" on={s.automaticExecutionEnabled} lock={lock} onChange={(on) => setSettings({ automaticExecutionEnabled: on })} />
      </SettingRow>
    </SettingsCard>
  );
}

/* ───────── Performance ───────── */
function PerformanceSection() {
  const s = useSettings();
  const mode = PERFORMANCE_MODES.find((m) => m.id === s.performanceMode)!;
  return (
    <SettingsCard
      title="PERFORMANCE & TELEMETRY ENGINE"
      sub="How much the app spends on live monitoring. Optimization results are not affected."
    >
      <SettingRow id="perf-mode" title="System Performance Mode" desc={mode.hint} tip="Auto is right for most PCs.">
        <Segmented
          label="System performance mode"
          options={PERFORMANCE_MODES.map((m) => m.label)}
          value={mode.label}
          onChange={(l) =>
            setSettings({ performanceMode: (PERFORMANCE_MODES.find((m) => m.label === l)?.id ?? "auto") as PerformanceMode })
          }
        />
      </SettingRow>
      <SettingRow
        id="perf-interval"
        title="Monitor Update Interval"
        desc="How often live CPU, GPU and RAM readings refresh."
        tip="Faster updates feel more live; slower updates use less CPU."
      >
        <PremiumSelect
          size="sm"
          className="w-48"
          label="Monitor update interval"
          value={String(s.monitorIntervalSec)}
          onChange={(v) => setSettings({ monitorIntervalSec: Number(v) as MonitorInterval })}
          options={MONITOR_INTERVALS.map((n) => ({ value: String(n), label: intervalLabel(n) }))}
        />
      </SettingRow>
      <p className="mt-2 text-[11px] text-subtle">
        Saved preference for the ERROR OPTIMIZER background monitoring service.
      </p>
    </SettingsCard>
  );
}

/* ───────── Startup & Master Workflows ───────── */
interface StartupEngineSummaryDto {
  engineId?: string;
  enabled?: boolean;
  participated?: boolean;
  status?: string;
  planned?: number;
  executed?: number;
  verified?: number;
  alreadyOptimized?: number;
  skipped?: number;
  blocked?: number;
  failed?: number;
  summary?: string;
}

interface StartupMasterReportDto {
  overallStatus?: string;
  aiMasterStatus?: string;
  autoMasterStatus?: string;
  aiMasterEnabled?: boolean;
  autoOptimizeMasterEnabled?: boolean;
  engines?: Record<string, StartupEngineSummaryDto>;
}

interface StartupRegistrationStatusDto {
  isEnabled?: boolean;
  status?: string;
  displayStatus?: string;
  detailMessage?: string;
}

function summarizeAiStatus(enabled: boolean, executing: boolean, connected: boolean, report: StartupMasterReportDto | null): { tone: Tone; label: string; detail?: string | undefined } {
  if (!connected) return { tone: "muted", label: "DISCONNECTED" };
  if (executing) return { tone: "warning", label: "EXECUTING" };
  if (!enabled) return { tone: "muted", label: "DISABLED" };

  const engines = report?.engines;
  const aiEngines = engines
    ? [engines["AI.ProcessKiller"], engines["AI.PowerPlan"], engines["AI.Workload"]].filter((e): e is StartupEngineSummaryDto => Boolean(e))
    : [];
  const detail = aiEngines.map((e) => `${e.engineId}: ${e.status ?? "Unknown"} (${e.summary ?? ""})`).join("\n");

  const master = report?.aiMasterStatus?.toUpperCase();
  if (master === "DEGRADED") return { tone: "warning", label: "DEGRADED", detail };
  if (master === "ACTIVE") return { tone: "success", label: "ACTIVE", detail };

  const active = aiEngines.filter((e) => e.participated);
  if (active.length === 0) return { tone: "cyan", label: "READY" };
  if (active.some((e) => (e.status ?? "").toUpperCase() === "FAILED" || (e.status ?? "").toUpperCase() === "PARTIAL" || (e.failed ?? 0) > 0)) {
    return { tone: "warning", label: "DEGRADED", detail };
  }
  return { tone: "success", label: "ACTIVE", detail };
}

function summarizeAutoStatus(
  enabled: boolean,
  executing: boolean,
  connected: boolean,
  auto: ReturnType<typeof useAutoOptimize>,
  report: StartupMasterReportDto | null,
): { tone: Tone; label: string; detail?: string | undefined } {
  if (!connected) return { tone: "muted", label: "DISCONNECTED" };
  if (executing) return { tone: "warning", label: "EXECUTING" };
  if (!enabled) return { tone: "muted", label: "DISABLED" };

  const engineReport = report?.engines?.["AutoOptimization"];
  const phase = deriveAutoPhase(auto, connected);
  const detail = engineReport?.summary;
  const engineStatus = (engineReport?.status ?? "").toUpperCase();

  if (phase === "Scheduler failed" || phase === "Configuration failed" || engineStatus === "FAILED") {
    return { tone: "danger", label: "DEGRADED", detail };
  }
  if (report?.autoMasterStatus?.toUpperCase() === "DEGRADED" || engineStatus === "PARTIAL") {
    return { tone: "warning", label: "DEGRADED", detail };
  }
  if (phase === "Enabled and running") return { tone: "warning", label: "RUNNING", detail };
  if (phase === "Paused") return { tone: "warning", label: "PAUSED", detail };
  if (phase === "Suspended until launch") return { tone: "warning", label: "SUSPENDED", detail };
  if (phase === "Enabled, waiting for next run") return { tone: "success", label: "ACTIVE", detail };
  return { tone: "success", label: "ACTIVE", detail };
}

function StartupSection() {
  const s = useSettings();
  const auto = useAutoOptimize();
  const lock = useServiceLock() ?? (auto.applying ? "Applying startup configuration…" : null);
  const v = useConfigVerification();
  const connected = useIsBackendConnected();
  const [report, setReport] = useState<StartupMasterReportDto | null>(null);
  const [regStatus, setRegStatus] = useState<StartupRegistrationStatusDto | null>(null);
  const [executingScope, setExecutingScope] = useState<"ai" | "auto" | null>(null);

  useEffect(() => {
    if (!connected || !hasNativeBackend()) return;
    let cancelled = false;
    void sendHostRequest<StartupMasterReportDto>("startup:execution-status", undefined, 10000)
      .then((res) => {
        if (!cancelled && res && typeof res === "object") setReport(res);
      })
      .catch(() => undefined);
    void sendHostRequest<StartupRegistrationStatusDto>("settings:startup-status", undefined, 10000)
      .then((res) => {
        if (!cancelled && res && typeof res === "object") setRegStatus(res);
      })
      .catch(() => undefined);
    return () => {
      cancelled = true;
    };
  }, [connected, s.startWithWindows, s.startMinimized, s.aiOptimizationEnabled, s.autoOptimizationEnabled]);

  const handleToggleAi = async () => {
    setExecutingScope("ai");
    try {
      const next = await toggleAiOptimization();
      if (hasNativeBackend()) {
        try {
          const res = await sendHostRequest<StartupMasterReportDto>(
            "startup:execute-master",
            { trigger: "SettingsStartupToggle", scope: "ai", forceExecute: true },
            90000,
          );
          if (res && typeof res === "object") setReport(res);
        } catch (err) {
          if (next) {
            toast.error("AI Optimization workflow execution failed", {
              description: err instanceof Error ? err.message : String(err),
            });
          }
        }
      }
    } finally {
      setExecutingScope(null);
    }
  };

  const handleToggleAuto = async () => {
    setExecutingScope("auto");
    try {
      const next = await toggleAutoOptimization();
      if (hasNativeBackend()) {
        try {
          const res = await sendHostRequest<StartupMasterReportDto>(
            "startup:execute-master",
            { trigger: "SettingsStartupToggle", scope: "auto", forceExecute: true },
            90000,
          );
          if (res && typeof res === "object") setReport(res);
        } catch (err) {
          if (next) {
            toast.error("Auto Optimization startup execution failed", {
              description: err instanceof Error ? err.message : String(err),
            });
          }
        }
      }
    } finally {
      setExecutingScope(null);
    }
  };

  const aiState = summarizeAiStatus(s.aiOptimizationEnabled, executingScope === "ai", connected, report);
  const autoState = summarizeAutoStatus(s.autoOptimizationEnabled, executingScope === "auto", connected, auto, report);
  const regTone: Tone = !connected
    ? "muted"
    : regStatus?.status === "BlockedByPolicy"
      ? "danger"
      : s.startWithWindows && regStatus?.isEnabled
        ? "success"
        : s.startWithWindows
          ? "warning"
          : "muted";
  const regLabel = !connected
    ? "DISCONNECTED"
    : regStatus?.status === "BlockedByPolicy"
      ? "BLOCKED"
      : s.startWithWindows
        ? (regStatus?.isEnabled ? "REGISTERED" : "PENDING")
        : "OFF";

  return (
    <SettingsCard
      title="STARTUP"
      sub="Control Windows sign-in launch behavior and automatic optimization workflows."
    >
      <SettingRow
        id="startup-windows"
        title="Start with Windows"
        desc="Automatically launch ERROR OPTIMIZER V4 when Windows starts and the user signs in."
        scope="service"
        status={
          <span title={regStatus?.detailMessage ?? "Windows startup registration status"}>
            <StatusDot tone={regTone}>{regLabel}</StatusDot>
          </span>
        }
      >
        <ServiceToggle
          verification={v}
          label="Start with Windows"
          on={s.startWithWindows}
          lock={lock}
          onChange={(on) => void setSettings({ startWithWindows: on })}
        />
      </SettingRow>
      <SettingRow
        id="startup-minimized"
        title="Start Minimized"
        desc="Launch minimized to the system tray on Windows startup and keep background monitoring accessible from the notification area."
        scope="service"
        status={<StatusDot tone={s.startMinimized ? "cyan" : "muted"}>{s.startMinimized ? "TRAY & MINIMIZED" : "NORMAL WINDOW"}</StatusDot>}
      >
        <ServiceToggle
          verification={v}
          label="Start Minimized"
          on={s.startMinimized}
          lock={lock}
          onChange={(on) => void setSettings({ startMinimized: on, runInSystemTray: on })}
        />
      </SettingRow>
      <SettingRow
        id="startup-ai-optimization"
        title="AI Optimization"
        desc="Automatically execute AI Process Killer, AI Power Plan and AI Workload Optimization when Windows starts and the user signs in."
        scope="service"
        status={
          <span title={aiState.detail}>
            <StatusDot tone={aiState.tone}>{aiState.label}</StatusDot>
          </span>
        }
      >
        <ServiceToggle
          verification={v}
          label="AI Optimization"
          on={s.aiOptimizationEnabled}
          lock={lock ?? (executingScope !== null ? "Synchronizing startup workflow…" : null)}
          onChange={() => void handleToggleAi()}
        />
      </SettingRow>
      <SettingRow
        id="startup-auto-optimization"
        title="Auto Optimization"
        desc="Automatically execute the configured Auto Optimization workflow when Windows starts and the user signs in."
        scope="service"
        status={
          <span title={autoState.detail}>
            <StatusDot tone={autoState.tone}>{autoState.label}</StatusDot>
          </span>
        }
      >
        <ServiceToggle
          verification={v}
          label="Auto Optimization"
          on={s.autoOptimizationEnabled}
          lock={lock ?? (executingScope !== null ? "Synchronizing startup workflow…" : null)}
          onChange={() => void handleToggleAuto()}
        />
      </SettingRow>
    </SettingsCard>
  );
}

/* ───────── Safety & Recovery ───────── */
const SAFETY_ROWS: { key: SafetyKey; title: string; desc: string; tip: string }[] = [
  {
    key: "confirmMedium",
    title: "Confirm Medium Risk",
    desc: "Ask before moderate system changes.",
    tip: "Medium-risk tweaks can change how Windows behaves. A quick confirmation prevents accidents.",
  },
  {
    key: "confirmHigh",
    title: "Confirm High Risk",
    desc: "Always show a warning before sensitive changes.",
    tip: "High-risk tweaks touch sensitive settings. Keep this on unless you know exactly what you are doing.",
  },
  {
    key: "autoBackup",
    title: "Automatic Transactional Backup",
    desc: "Snapshot registry values and services before every run.",
    tip: "The snapshot lets you undo a run from Backup & Restore.",
  },
];

function SafetySection() {
  const s = useSettings();
  const lock = useServiceLock();
  const v = useConfigVerification();
  const [pending, setPending] = useState<SafetyKey | null>(null);
  const safe = safetyStatus(s) === "protected";
  const row = SAFETY_ROWS.find((r) => r.key === pending);
  return (
    <>
      <SettingsCard
        title="SAFETY GUARDRAILS & TRANSACTIONAL RECOVERY"
        sub="These keep every optimization reversible and confirmed."
        right={<StatusIndicator tone={safe ? "pos" : "warn"} live reserve="REDUCED PROTECTION">{safe ? "FULLY PROTECTED" : "REDUCED PROTECTION"}</StatusIndicator>}
      >
        {SAFETY_ROWS.map((r) => (
          <SettingRow
            key={r.key}
            id={`safety-${r.key}`}
            title={r.title}
            desc={r.desc}
            tip={r.tip}
            scope="service"
            status={<StatusDot tone={s[r.key] ? "success" : "warning"}>{s[r.key] ? "ON" : "OFF"}</StatusDot>}
          >
            <ServiceToggle
              verification={v}
              label={r.title}
              on={s[r.key]}
              lock={lock}
              onChange={(on) => (needsSafetyConfirm(r.key, on) ? setPending(r.key) : void setSettings({ [r.key]: on }))}
            />
          </SettingRow>
        ))}
        <SettingRow
          id="safety-emulatorSafeMode"
          title="Emulator Debloater Safe Mode Only"
          desc="Restrict emulator debloating strictly to reversible SAFE TO DISABLE packages."
          tip="When on, targeted non-bloatware uninstall requires explicit opt-in below. Protected core Android/Google packages remain blocked regardless."
          scope="service"
          status={<StatusDot tone={s.emulatorDebloaterSafeModeOnly ? "success" : "warning"}>{s.emulatorDebloaterSafeModeOnly ? "ON" : "OFF"}</StatusDot>}
        >
          <ServiceToggle
            verification={v}
            label="Emulator Debloater Safe Mode Only"
            on={s.emulatorDebloaterSafeModeOnly}
            lock={lock}
            onChange={(on) => void setSettings({ emulatorDebloaterSafeModeOnly: on })}
          />
        </SettingRow>
        <SettingRow
          id="safety-emulatorAdvancedUninstall"
          title="Allow Emulator Advanced Uninstall"
          desc="Permit opt-in per-user package uninstall (pm uninstall --user 0) with explicit confirmation."
          tip="Keep off unless needed. System packages may be restored with install-existing depending on Android build; non-system APKs cannot be restored without re-installing."
          scope="service"
          status={<StatusDot tone={s.emulatorAdvancedUninstallEnabled ? "warning" : "success"}>{s.emulatorAdvancedUninstallEnabled ? "ENABLED" : "LOCKED"}</StatusDot>}
        >
          <ServiceToggle
            verification={v}
            label="Allow Emulator Advanced Uninstall"
            on={s.emulatorAdvancedUninstallEnabled}
            lock={lock}
            onChange={(on) => void setSettings({ emulatorAdvancedUninstallEnabled: on })}
          />
        </SettingRow>
        <SettingRow
          id="safety-restore"
          title="Restore & Recovery"
          desc="Create restore points, browse snapshots and undo past runs."
        >
          <Link to="/$page" params={{ page: "backup-restore" }} {...btnProps("primary", "sm")}>
            Open Backup & Restore
          </Link>
        </SettingRow>
      </SettingsCard>
      <Modal
        open={!!pending}
        onClose={() => setPending(null)}
        title={`Turn off ${row?.title ?? "safeguard"}?`}
        sub="This removes a safety net for future optimizations."
        tone="warning"
        width="max-w-md"
        footer={
          <>
            <Btn onClick={() => setPending(null)}>Keep it on</Btn>
            <Btn
              variant="danger"
              onClick={() => {
                if (pending) setSettings({ [pending]: false });
                setPending(null);
              }}
            >
              Turn off
            </Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">{row?.tip}</p>
      </Modal>
    </>
  );
}

/* ───────── Logs & Diagnostics ───────── */
function LogsSection() {
  const s = useSettings();
  const lock = useServiceLock();
  const v = useConfigVerification();
  const connected = useIsBackendConnected();
  const [busy, setBusy] = useState<string | null>(null);

  const handleCopyLogs = async () => {
    if (!hasNativeBackend()) return;
    setBusy("copy");
    try {
      const res = (await sendHostRequest("settings:logs-copy", { maxEntries: 300 }, 15000)) as { entryCount?: number; message?: string };
      toast.success("Diagnostic logs copied", { description: `${res?.entryCount ?? 0} entries copied to clipboard.` });
    } catch (err) {
      toast.error("Failed to copy logs", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(null);
    }
  };

  const handleExportLogs = async () => {
    if (!hasNativeBackend()) return;
    setBusy("export");
    try {
      const res = (await sendHostRequest("settings:logs-export", { maxEntries: 500 }, 15000)) as { exportedPath?: string; entryCount?: number };
      toast.success("Diagnostic logs exported", { description: res?.exportedPath ? `${res.entryCount ?? 0} entries written to ${res.exportedPath}` : "Export completed." });
    } catch (err) {
      toast.error("Failed to export logs", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(null);
    }
  };

  const handlePurgeLogs = async () => {
    if (!hasNativeBackend()) return;
    setBusy("purge");
    try {
      const res = (await sendHostRequest("settings:purge-logs", { retentionDays: s.logRetentionDays }, 15000)) as { deletedFiles?: number; retentionDays?: number };
      toast.success("Expired logs cleaned up", { description: `Removed ${res?.deletedFiles ?? 0} log file(s) older than ${res?.retentionDays ?? s.logRetentionDays} days.` });
    } catch (err) {
      toast.error("Failed to purge logs", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(null);
    }
  };

  return (
    <SettingsCard title="AUDIT LOGGING & DIAGNOSTICS" sub="Real backend audit trail settings, clipboard export, and retention cleanup.">
      <SettingRow
        id="logs-detailed"
        title="Detailed Execution Logs"
        desc="Record extra technical detail for troubleshooting."
        tip="Adds return codes and traces to logs. Useful when reporting a problem."
        scope="service"
      >
        <ServiceToggle verification={v} label="Detailed Execution Logs" on={s.detailedLogs} lock={lock} onChange={(on) => void setSettings({ detailedLogs: on })} />
      </SettingRow>
      <SettingRow id="logs-retention" title="Log Retention Period" desc="Older logs are cleaned up automatically by PolicySupervisorWorker." scope="service">
        <Segmented
          label="Log retention period"
          options={LOG_RETENTION_DAYS.map(retentionLabel)}
          value={retentionLabel(s.logRetentionDays)}
          onChange={(l) =>
            void setSettings({ logRetentionDays: (LOG_RETENTION_DAYS.find((n) => retentionLabel(n) === l) ?? 7) as LogRetention })
          }
        />
      </SettingRow>
      <SettingRow id="logs-copy" title="Copy diagnostic logs" desc="Copy recent backend & UI audit entries to your Windows clipboard.">
        <Btn size="sm" variant="secondary" disabled={!connected || busy !== null} loading={busy === "copy"} onClick={() => void handleCopyLogs()}>
          <Copy aria-hidden="true" className="h-3.5 w-3.5" />
          Copy Logs
        </Btn>
      </SettingRow>
      <SettingRow id="logs-export" title="Export diagnostic logs" desc="Write a timestamped audit log snapshot to %ProgramData%\ErrorOptimizer\logs.">
        <Btn size="sm" variant="secondary" disabled={!connected || busy !== null} loading={busy === "export"} onClick={() => void handleExportLogs()}>
          <Download aria-hidden="true" className="h-3.5 w-3.5" />
          Export File
        </Btn>
      </SettingRow>
      <SettingRow id="logs-purge" title="Purge expired logs" desc={`Delete audit logs older than ${s.logRetentionDays} days (backups are always preserved).`}>
        <Btn size="sm" variant="ghost" disabled={!connected || busy !== null} loading={busy === "purge"} onClick={() => void handlePurgeLogs()}>
          <Trash2 aria-hidden="true" className="h-3.5 w-3.5" />
          Purge Now
        </Btn>
      </SettingRow>
    </SettingsCard>
  );
}

/* ───────── System information ───────── */
interface SystemInfoSnapshot {
  osVersion?: string | undefined;
  cpuName?: string | undefined;
  gpuName?: string | undefined;
  ramTotalGb?: string | number | undefined;
  architecture?: string | undefined;
}

function SystemSection() {
  const h = useServiceHealth();
  const connected = useIsBackendConnected();
  const [sysInfo, setSysInfo] = useState<SystemInfoSnapshot | null>(null);
  const tone = h.state === "online" ? "success" : h.state === "offline" ? "danger" : "warning";

  useEffect(() => {
    if (!hasNativeBackend() || !connected) return;
    void sendHostRequest<Record<string, unknown>>("system:info", undefined, 10000)
      .then((res) => {
        if (!res || typeof res !== "object") return;
        setSysInfo({
          osVersion: typeof res["osVersion"] === "string" ? res["osVersion"] : typeof res["os"] === "string" ? res["os"] : undefined,
          cpuName: typeof res["cpuName"] === "string" ? res["cpuName"] : typeof res["cpu"] === "string" ? res["cpu"] : undefined,
          gpuName: typeof res["gpuName"] === "string" ? res["gpuName"] : typeof res["gpu"] === "string" ? res["gpu"] : undefined,
          ramTotalGb: (res["ramTotalGb"] ?? res["ram"]) as string | number | undefined,
          architecture: typeof res["architecture"] === "string" ? res["architecture"] : undefined,
        });
      })
      .catch(() => undefined);
  }, [connected]);

  return (
    <div className="eo-set-grid2">
      <SettingsCard id="system-version" title="SYSTEM SPECIFICATIONS & VERSION">
        <KV k="Application Version" v="ERROR OPTIMIZER — VERSION V4" />
        <KV k="Architecture" v={sysInfo?.architecture || "Unified Windows Engine"} />
        <KV k="Build Identifier" v="desktop-ui" mono />
        <KV k="Optimization Architecture" v="Unified Safe IPC Service" />
      </SettingsCard>
      <SettingsCard id="system-service" title="BACKEND / SERVICE STATUS">
        <KV k="Status" v={<StatusDot tone={tone}>{STATE_LABEL[h.state]}</StatusDot>} />
        <KV k="Source" v={h.source ? SOURCE_LABEL[h.source] : "Detecting…"} />
        <KV k="Last check" v={h.last ? new Date(h.last.at).toLocaleTimeString() : "—"} />
      </SettingsCard>
      <SettingsCard id="system-hardware" title="DETECTED HARDWARE & OS" sub="Live hardware and operating system values from the Windows host.">
        <KV k="Operating System" v={sysInfo?.osVersion || (connected ? "Windows (Detected)" : "Connect backend to inspect")} />
        <KV k="Processor (CPU)" v={sysInfo?.cpuName || (connected ? "Detected" : "Unavailable")} />
        <KV k="Graphics (GPU)" v={sysInfo?.gpuName || (connected ? "Detected" : "Unavailable")} />
        <KV k="Memory (RAM)" v={sysInfo?.ramTotalGb != null ? String(sysInfo.ramTotalGb) : (connected ? "Detected" : "Unavailable")} />
      </SettingsCard>
    </div>
  );
}

function initialTabFromUrl(): SettingsCategory | null {
  try {
    const hash = window.location.hash || "";
    const qIdx = hash.indexOf("?");
    const rawQuery = qIdx >= 0 ? hash.slice(qIdx + 1) : window.location.search.replace(/^\?/, "");
    const tab = new URLSearchParams(rawQuery).get("tab");
    if (tab && SETTINGS_CATEGORIES.some((c) => c.id === tab)) {
      return tab as SettingsCategory;
    }
  } catch {
    // ignore URL parsing errors
  }
  return null;
}

/* ───────── Page ───────── */
export function SettingsCenter() {
  // A pending APPEARANCE-shortcut or `--tab=<cat>` deep-link opens its category straight away.
  const [cat, setCat] = useState<SettingsCategory>(() => takeSettingsCategoryRequest() ?? initialTabFromUrl() ?? "overview");
  const [q, setQ] = useState("");
  const [target, setTarget] = useState<string | null>(null);
  const [confirmReset, setConfirmReset] = useState(false);
  const [pendingCat, setPendingCat] = useState<{ c: SettingsCategory; id?: string | undefined } | null>(null);
  const results = searchSettings(q);
  const themeDirty = isDirty(useThemeState());

  // Live Preview follows the user across pages (global tray), so in-app navigation never blocks;
  // only closing/reloading the window with an unsaved draft asks first. Nothing is saved silently.
  const blocker = useBlocker({
    shouldBlockFn: () => false,
    enableBeforeUnload: () => hasThemeDraft(),
    withResolver: true,
  });

  // After a search result opens its category, scroll to the setting and highlight it.
  useEffect(() => {
    if (!target) return;
    const id = window.requestAnimationFrame(() => {
      const el = document.querySelector<HTMLElement>(`[data-setting-id="${target}"]`);
      if (el) {
        el.scrollIntoView({ block: "center", behavior: "smooth" });
        el.dataset["flash"] = "true";
        window.setTimeout(() => delete el.dataset["flash"], 1600);
      }
      setTarget(null);
    });
    return () => window.cancelAnimationFrame(id);
  }, [target, cat]);

  // APPEARANCE shortcut (Live Preview tray): open the requested category on mount or while open.
  useEffect(
    () =>
      onSettingsCategoryRequest((c) => {
        takeSettingsCategoryRequest();
        setQ("");
        setCat(c);
      }),
    [],
  );

  const go = (c: SettingsCategory, settingId?: string) => {
    setCat(c);
    if (settingId) setTarget(settingId);
  };
  const open = (c: SettingsCategory, settingId?: string) => {
    go(c, settingId);
  };
  const leaveOpen = blocker.status === "blocked" || !!pendingCat;
  const keepEditing = () => {
    if (blocker.status === "blocked") blocker.reset();
    setPendingCat(null);
  };
  const leave = (save: boolean) => {
    if (save) {
      if (!saveDraftWithToast()) return keepEditing();
    } else discardThemeDraft();
    if (blocker.status === "blocked") blocker.proceed();
    if (pendingCat) go(pendingCat.c, pendingCat.id);
    setPendingCat(null);
  };

  let body: ReactNode;
  switch (cat) {
    case "overview":
      body = <OverviewSection open={open} onRestore={() => setConfirmReset(true)} />;
      break;
    case "general":
      body = <GeneralSection onReset={() => setConfirmReset(true)} />;
      break;
    case "appearance":
      body = (
        <div className="space-y-3">
          <AppearanceSection />
          <MotionSection />
        </div>
      );
      break;
    case "backend":
      body = <BackendSection />;
      break;
    case "engine":
      body = <EngineSection />;
      break;
    case "startup":
      body = <StartupSection />;
      break;
    case "safety":
      body = <SafetySection />;
      break;
    case "logs":
      body = <LogsSection />;
      break;
    case "system":
      body = (
        <div className="space-y-3">
          <PerformanceSection />
          <SystemSection />
        </div>
      );
      break;
  }

  return (
    <div className="eo-set-page">
      <PageHeader
        title="Settings & Control Center"
        sub="Manage your ERROR OPTIMIZER experience, appearance, performance and system preferences."
        actions={
          <Btn size="sm" variant="danger" onClick={() => setConfirmReset(true)}>
            Restore defaults
          </Btn>
        }
      />
      <div className="eo-set-wrap">
      <div className="eo-set-layout" data-cat={cat}>
        <nav className="eo-set-nav" aria-label="Settings categories">
          <div className="eo-set-search">
            <Search aria-hidden="true" className="h-3.5 w-3.5" />
            <input
              type="search"
              aria-label="Search settings"
              placeholder="Search settings"
              value={q}
              onChange={(e) => setQ(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === "Escape") setQ("");
                if (e.key === "Enter" && results[0]) {
                  open(results[0].category, results[0].id);
                  setQ("");
                }
              }}
            />
          </div>
          {q.trim() && (
            <div className="eo-set-results" role="list" aria-label="Search results">
              {results.length === 0 && <div className="px-2 py-2 text-[11.5px] text-muted-foreground">No settings match.</div>}
              {results.map((r) => (
                <button
                  key={r.id}
                  type="button"
                  role="listitem"
                  className="eo-set-result"
                  onClick={() => {
                    open(r.category, r.id);
                    setQ("");
                  }}
                >
                  <span className="truncate text-[12px] font-semibold text-foreground">{r.label}</span>
                  <span className="truncate text-[10.5px] text-muted-foreground">{categoryLabel(r.category)}</span>
                </button>
              ))}
            </div>
          )}
          <div className="eo-set-cats">
            {SETTINGS_CATEGORIES.map((c) => {
              const Icon = ICONS[c.id];
              return (
                <button
                  key={c.id}
                  type="button"
                  className="eo-set-cat"
                  aria-current={cat === c.id ? "page" : undefined}
                  data-dirty={c.id === "appearance" && themeDirty ? "true" : undefined}
                  title={c.hint}
                  onClick={() => open(c.id)}
                >
                  <Icon aria-hidden="true" className="h-4 w-4 shrink-0" />
                  <span className="truncate">{c.label}</span>
                </button>
              );
            })}
          </div>
          <p className="eo-set-nav-foot">Shared by V3 Classic and V4 Professional.</p>
        </nav>
        <section className="eo-set-main" aria-label={categoryLabel(cat)}>
          <div key={cat} className={cn("eo-set-pane", cat === "overview" && "eo-set-pane-fill")}>
            {body}
          </div>
        </section>
      </div>
      </div>
      <Modal
        open={leaveOpen}
        onClose={keepEditing}
        title="Discard unsaved theme changes?"
        sub="Your theme edits are only in the live preview and have not been saved."
        tone="warning"
        width="max-w-md"
        footer={
          <>
            <Btn onClick={keepEditing}>Continue editing</Btn>
            <Btn onClick={() => leave(true)}>Save changes</Btn>
            <Btn variant="danger" onClick={() => leave(false)}>
              Discard changes
            </Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">
          Discard keeps your saved theme. Continue editing to stay on Appearance &amp; Themes.
        </p>
      </Modal>
      <Modal
        open={confirmReset}
        onClose={() => setConfirmReset(false)}
        title="Restore default settings?"
        sub="Theme, motion, performance, startup, safety and log settings go back to their defaults."
        tone="warning"
        width="max-w-md"
        footer={
          <>
            <Btn onClick={() => setConfirmReset(false)}>Cancel</Btn>
            <Btn
              variant="danger"
              onClick={() => {
                restoreSettingsDefaults();
                resetThemeToDefault();
                resetAppPrefs();
                setConfirmReset(false);
                setCat("overview");
              }}
            >
              Restore defaults
            </Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">
          ERROR DEFAULT becomes the active theme. Your saved custom themes are kept.
        </p>
      </Modal>
    </div>
  );
}
