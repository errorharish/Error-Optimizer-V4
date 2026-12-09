// Dashboard — premium control centre. Hierarchy (user-directed, see MISSING_REFERENCES):
// 1. Overall Optimization Score · 2. Auto Optimize maintenance panel · 2b. Temperature Monitoring
// (one equal-width row) · 3. compact system overview · 4. system information strip · 5. navigation shortcuts + Quick Optimize. Optimization Status was removed.
// The full System Performance Telemetry chart lives on the System Telemetry page.
import { memo, useEffect, useRef, useState, type CSSProperties } from "react";
import { toast } from "sonner";
import { Link } from "@tanstack/react-router";
import {
  Activity,
  AlertTriangle,
  ArrowUpRight,
  Cpu,
  Eraser,
  HardDrive,
  HeartPulse,
  Info,
  Loader2,
  MemoryStick,
  Microchip,
  MonitorCog,
  Play,
  RefreshCw,
  Rocket,
  ShieldAlert,
  ArchiveRestore,
  Sparkles,
  Trash2,
  Wifi,
  Zap,
  type LucideIcon,
} from "lucide-react";
import {
  Badge,
  Bar,
  Btn,
  Card,
  Check,
  KV,
  Label,
  Modal,
  PageGuide,
  PageHeader,
  SectionTitle,
  notifyBackendRequired,
} from "../kit";
import { hasNativeBackend, isDesktopApp, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { isBackendConnected, useConnectionState } from "@/lib/eo/connectionStore";
import { startSharedSystemScan } from "@/lib/eo/telemetryStore";
import { sendHostRequest, normalizeBackendExecutionResult } from "@/lib/eo/hostRpc";
import { useAutoOptimize } from "../autoOptimizeStore";
import { deriveAutoPhase } from "../AutoOptimizePanel";
import { GuideTip } from "../Guide";
import { OpProgress } from "../OpProgress";
import { ExecutionResultPanel } from "../ExecutionResult";
import { RUN_STATUS_TITLE, countResults, runStatus, type ExecutionResult } from "@/lib/eo/executionResult";
import { UniversalOptimizationConfirmModal, type ConfirmOperation } from "../UniversalOptimizationConfirmModal";
import { OptimizationProgressModal } from "../OptimizationProgressModal";
import { InlineOptimizationExecution } from "../InlineOptimizationExecution";
import {
  beginInlineExecution, isInlineActive, resetInlineExecution, updateInlineExecution, useInlineExecution,
} from "@/lib/eo/inlineExecutionStore";
import { buildStages, detailRowsFromResult, progressPercent, statusFromResult, type ProgressStatus } from "@/lib/eo/progressModel";
import {
  NAV_SHORTCUTS,
  QUICK_OPTIMIZE,
  canStartQuick,
  type QuickAction,
} from "@/lib/eo/quickActions";
import { RestorePointDialog } from "../RestorePoint";
import { refreshRestorePointStatus, useRestoreState } from "../restorePointStore";
import { AnimatedNumber, ScoreRing } from "../controls";
import { liveScanCoordinator } from "@/lib/eo/liveScanCoordinator";
import { AutoOptimizePanel } from "../AutoOptimizePanel";
import { TemperatureCard } from "../TemperatureCard";
import { EMPTY_READINGS, evaluateScan, type ScanReadings } from "@/lib/eo/dashboardScan";
import { useSystemScan, type SystemScan } from "../useSystemScan";
import { ScanStatusLine, ScanSourceBadge } from "../ScanStatus";

interface Tile {
  icon: LucideIcon;
  label: string;
  value: number | null;
  decimals?: number;
  l1: string;
  l2: string;
  foot: string;
}

function tilesFromReadings(r: ScanReadings | null, overallScoreVal: number | null): Tile[] {
  if (!r) {
    return [
      { icon: Cpu, label: "CPU", value: null, l1: "Data unavailable", l2: "Waiting for system data", foot: "NOT DETECTED" },
      { icon: MemoryStick, label: "RAM", value: null, l1: "Data unavailable", l2: "Waiting for system data", foot: "NOT DETECTED" },
      { icon: MonitorCog, label: "GPU", value: null, l1: "Data unavailable", l2: "Waiting for system data", foot: "NOT DETECTED" },
      { icon: HardDrive, label: "STORAGE", value: null, l1: "Data unavailable", l2: "Waiting for system data", foot: "NOT DETECTED" },
      { icon: HeartPulse, label: "HEALTH", value: null, decimals: 1, l1: "No scan available", l2: "Awaiting backend connection", foot: "NOT SCANNED" },
    ];
  }
  const ramPct = r.ram.usedGb !== null && r.ram.totalGb ? Math.round((r.ram.usedGb / r.ram.totalGb) * 100) : null;
  const storPct = r.storage.usedGb !== null && r.storage.totalGb ? Math.round((r.storage.usedGb / r.storage.totalGb) * 100) : null;
  return [
    {
      icon: Cpu,
      label: "CPU",
      value: r.cpu.loadPct,
      l1: r.cpu.model ?? "Processor",
      l2: [r.cpu.cores ? `${r.cpu.cores}C / ${r.cpu.threads ?? r.cpu.cores * 2}T` : null, r.cpu.tempC !== null ? `${r.cpu.tempC}°C` : null].filter(Boolean).join(" · ") || "Data unavailable",
      foot: r.cpu.loadPct === null ? "UNAVAILABLE" : r.cpu.loadPct >= 80 ? "HIGH LOAD" : "OPTIMAL",
    },
    {
      icon: MemoryStick,
      label: "RAM",
      value: ramPct,
      l1: r.ram.usedGb !== null && r.ram.totalGb !== null ? `${r.ram.usedGb} / ${r.ram.totalGb} GB` : "Data unavailable",
      l2: r.ram.spec ?? "System memory",
      foot: ramPct === null ? "UNAVAILABLE" : ramPct >= 85 ? "HIGH USAGE" : "NORMAL",
    },
    {
      icon: MonitorCog,
      label: "GPU",
      value: r.gpu.loadPct,
      l1: r.gpu.model ?? "Graphics adapter",
      l2: [r.gpu.vramUsedGb !== null && r.gpu.vramTotalGb !== null ? `${r.gpu.vramUsedGb} / ${r.gpu.vramTotalGb} GB VRAM` : null, r.gpu.tempC !== null ? `${r.gpu.tempC}°C` : null].filter(Boolean).join(" · ") || "Data unavailable",
      foot: r.gpu.loadPct === null ? "UNAVAILABLE" : r.gpu.loadPct >= 80 ? "ACTIVE LOAD" : "NORMAL",
    },
    {
      icon: HardDrive,
      label: "STORAGE",
      value: storPct,
      l1: r.storage.usedGb !== null && r.storage.totalGb !== null ? `${r.storage.usedGb.toFixed(1)} / ${r.storage.totalGb} GB` : "Data unavailable",
      l2: r.storage.model ?? "Primary drive",
      foot: r.storage.healthPct !== null ? `HEALTH ${r.storage.healthPct}%` : "UNAVAILABLE",
    },
    {
      icon: HeartPulse,
      label: "HEALTH",
      value: overallScoreVal,
      decimals: 1,
      l1: overallScoreVal !== null ? "System responsiveness" : "No scan available",
      l2: r.latency.dpcUs !== null
        ? `DPC ${r.latency.dpcUs} µs`
        : (r.latency.timerMs !== null ? `Timer ${r.latency.timerMs.toFixed(2)} ms` : "DPC latency unavailable"),
      foot: overallScoreVal !== null ? "MEASURED" : "NOT SCANNED",
    },
  ];
}

/** One System Overview hardware card — the System Telemetry metric-card language at
 * Dashboard size: icon + name, reading, model, supporting detail, slim bar, status label. */
const HwMetric = memo(function HwMetric({ tile: t, index }: { tile: Tile; index: number }) {
  const unit = t.label === "HEALTH" ? "" : "%";
  const pct = t.value ?? 0;
  return (
    <li
      className="eo-card eo-stat eo-hwm"
      data-hw={t.label.toLowerCase()}
      style={{ "--i": index } as CSSProperties}
    >
      <div className="eo-hwm-head">
        <span className="eo-hwm-icon" aria-hidden="true">
          <t.icon className="h-3.5 w-3.5" />
        </span>
        <Label className="eo-hwm-name">
          {t.label}
        </Label>
        <span className="eo-hwm-value tabular-nums">
          {t.value === null ? (
            "—"
          ) : (
            <AnimatedNumber value={t.value} decimals={t.decimals ?? 0} suffix={unit} duration={650} />
          )}
        </span>
      </div>
      <div className="eo-hwm-model" title={t.l1}>
        {t.l1}
      </div>
      <div className="eo-hwm-info" title={t.l2}>
        {t.l2}
      </div>
      <div
        className="eo-hwm-bar"
        role="progressbar"
        aria-label={`${t.label} ${t.label === "HEALTH" ? "health" : "utilization"}`}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.round(pct)}
      >
        <span style={{ "--v": pct / 100 } as CSSProperties} />
      </div>
      <div className="eo-hwm-foot">{t.foot}</div>
    </li>
  );
});

export function DashboardPage() {
  // The V3 Dashboard starts its own system scan when it loads.
  const scan = useSystemScan({ auto: true });
  const [rpOpen, setRpOpen] = useState(false);
  const connected = useIsBackendConnected();

  useEffect(() => {
    const isConn = isBackendConnected() || hasNativeBackend() || isDesktopApp();
    if (isConn) {
      startSharedSystemScan({ force: true });
      void refreshRestorePointStatus();
    }
  }, [connected]);

  if (scan.error && !scan.result) {
    return (
      <div className="space-y-4 pb-16">
        <PageHeader
          title="Dashboard"
          guide={null}
          badges={<Badge tone="cyan">V4</Badge>}
          sub="System overview, optimization score and automatic maintenance"
        />
        <Card className="border-danger/40 bg-window/80 p-6">
          <div className="flex items-start gap-3">
            <div className="rounded-md bg-danger/10 p-2 text-danger">
              <Activity className="h-6 w-6" />
            </div>
            <div className="flex-1 min-w-0">
              <div className="flex items-center gap-2">
                <h2 className="text-base font-bold text-foreground">
                  System Scan Communication Failed
                </h2>
                <Badge tone="danger">SCAN ERROR</Badge>
              </div>
              <p className="mt-1 text-xs text-muted-foreground">
                Unable to retrieve hardware telemetry and system health ratings from the background service.
              </p>
              <div className="mt-3 rounded-md bg-black/40 p-2.5 font-mono text-[11px] text-danger/90">
                {scan.error}
              </div>
              <div className="mt-4 flex items-center gap-2">
                <Btn variant="primary" size="sm" onClick={() => scan.start()}>
                  <RefreshCw className="mr-1.5 h-3.5 w-3.5" />
                  Retry Scan
                </Btn>
              </div>
            </div>
          </div>
        </Card>
      </div>
    );
  }

  return (
    <div className="space-y-3.5">
      <PageHeader
        title="Dashboard"
        guide={null}
        badges={<Badge tone="cyan">V4</Badge>}
        sub="System overview, optimization score and automatic maintenance"
        actions={
          <>
            {/* Order: Create Restore Point → Guide → Refresh */}
            <Btn
              variant="primary"
              onClick={() => setRpOpen(true)}
              loading={rpOpen}
              aria-label="Create restore point"
            >
              <ArchiveRestore aria-hidden="true" className="h-3.5 w-3.5" /> Create Restore Point
            </Btn>
            <PageGuide id="dashboard" />
            <Btn onClick={() => { scan.start(); void refreshRestorePointStatus(true); }} loading={scan.phase === "scanning"}>
              <RefreshCw aria-hidden="true" className="h-3.5 w-3.5" /> Refresh
            </Btn>
          </>
        }
      />
      <RestorePointDialog
        open={rpOpen}
        onClose={() => {
          setRpOpen(false);
          void refreshRestorePointStatus(true);
        }}
        defaultName="Before optimization"
        origin="dashboard"
      />

      {/* 1–3: score, Auto Optimize maintenance engine and Temperature Monitoring — three equal columns */}
      <div className="eo-dash-hero">
        <ScoreCard scan={scan} />
        <AutoOptimizePanel />
        <TemperatureCard scan={scan.result} />
      </div>

      <SystemOverview scan={scan} />
      <SystemInfo scan={scan} />
      <NavShortcuts />
      <QuickOptimize />
    </div>
  );
}

/* ── 4. System information strip ── */
const SystemInfo = memo(function SystemInfo({ scan }: { scan: SystemScan }) {
  const rp = useRestoreState();
  const conn = useConnectionState();
  const auto = useAutoOptimize();
  const connected = useIsBackendConnected();
  const rd = scan.result?.readings ?? null;

  const osShort = rd?.os?.name
    ? [rd.os.name, rd.os.build ? `Build ${rd.os.build}` : null, rd.os.language].filter(Boolean).join(" · ")
    : rd
      ? "Windows (Detected)"
      : connected
        ? "Detecting…"
        : "Unavailable";
  const osTitle = rd?.os?.fullName
    ? `${rd.os.fullName}${rd.os.language ? ` · Language: ${rd.os.language}` : ""}`
    : osShort;

  const autoPhase = deriveAutoPhase(auto, connected);
  const hasCollectorErrors = Boolean(rd?.sources?.collectorErrors && Object.keys(rd.sources.collectorErrors).length > 0);
  const optState = !connected
    ? "Unavailable"
    : auto.run
      ? "Running"
      : scan.error || autoPhase === "Configuration failed" || autoPhase === "Scheduler failed"
        ? "Failed"
        : !conn.serviceConnected || hasCollectorErrors
          ? "Degraded"
          : scan.phase === "done" && rd
            ? "Ready"
            : "Checking…";

  const timerText = rd?.latency.timerMs !== null && rd?.latency.timerMs !== undefined
    ? `${rd.latency.timerMs.toFixed(2)} ms`
    : "Unavailable";
  const timerTitle = rd?.latency.timerMs !== null && rd?.latency.timerMs !== undefined
    ? `${timerText}${rd.latency.timerMinMs != null && rd.latency.timerMaxMs != null ? ` (Min ${rd.latency.timerMinMs} ms · Max ${rd.latency.timerMaxMs} ms)` : ""}${rd.latency.timerSource ? ` · ${rd.latency.timerSource}` : ""}`
    : "Windows timer resolution unavailable";

  const restoreText = !connected
    ? "Unavailable"
    : !rp.verified
      ? rp.checking
        ? "Checking…"
        : rp.availability === "unavailable"
          ? "Unavailable"
          : "Not verified"
      : rp.availability === "unavailable"
        ? "Unavailable"
        : rp.protection === "disabled"
          ? "Disabled"
          : rp.last
            ? `Enabled · ${rp.last.name}`
            : "Enabled · No points";
  const restoreTitle = rp.reason
    ? `${restoreText} — ${rp.reason}`
    : rp.last?.at
      ? `${restoreText} (${rp.last.at})`
      : restoreText;

  const rows: { label: string; value: string; title: string }[] = [
    { label: "Operating System", value: osShort, title: osTitle },
    { label: "Optimization State", value: optState, title: optState },
    { label: "Timer Resolution", value: timerText, title: timerTitle },
    { label: "Restore Point", value: restoreText, title: restoreTitle },
  ];
  return (
    <section aria-labelledby="eo-sysinfo-title" className="eo-card eo-sysinfo px-4 py-2.5">
      <h2 id="eo-sysinfo-title" className="sr-only">
        System information
      </h2>
      <dl className="eo-sysinfo-list">
        {rows.map(({ label, value, title }) => (
          <div key={label}>
            <dt>{label}</dt>
            <dd title={title}>{value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
});

/* ── 1. Overall Optimization Score — Unavailable / Insufficient data until real measurements arrive ── */
const ScoreCard = memo(function ScoreCard({ scan }: { scan: SystemScan }) {
  const [open, setOpen] = useState(false);
  const connected = useIsBackendConnected();
  const ev = scan.result ? evaluateScan(scan.result.readings) : null;
  const hasOverall = ev !== null && ev.overall !== null;
  const score = hasOverall ? ev.overall : null;
  const displayStatus = !connected || (scan.error && !scan.result)
    ? "Unavailable"
    : !ev || ev.overall === null
      ? scan.phase === "scanning"
        ? "Scanning…"
        : "Insufficient data"
      : ev.status;
  const tone = displayStatus === "Excellent"
    ? "success"
    : displayStatus === "Good"
      ? "cyan"
      : displayStatus === "Unavailable"
        ? "muted"
        : "warning";
  const categories = ev?.categories ?? evaluateScan(EMPTY_READINGS).categories;
  return (
    <Card
      className={`eo-hero eo-score-card flex flex-col${scan.phase === "scanning" ? " eo-scan" : ""}`}
    >
      <div className="flex items-center justify-between gap-2">
        <span className="flex items-center gap-1.5 min-w-0">
          <Label as="h2" className="text-foreground truncate">
            OVERALL PERFORMANCE SCORE
          </Label>
          <GuideTip id="dashboard.score" />
        </span>
        <ScanSourceBadge scan={scan} />
      </div>
      {/* Gauge beside its classification, then the four categories in a 2 × 2 grid. */}
      <div className="eo-score-main">
        <ScoreRing
          value={score}
          size={112}
          stroke={9}
          valueClassName="text-[30px] leading-none font-black"
          unitClassName="mt-0.5 text-[10px] font-bold text-subtle"
          label={
            score !== null
              ? `Overall performance score ${score} out of 100, ${displayStatus}.`
              : scan.phase === "scanning"
                ? "Scanning system telemetry"
                : `Overall performance score unavailable: ${displayStatus}`
          }
        />
        <div className="eo-score-meta">
          <span className="eo-score-meta-k">CLASSIFICATION</span>
          {scan.phase === "done" || !connected ? (
            <Badge tone={tone} className="self-start text-[10px]">
              {displayStatus}
            </Badge>
          ) : (
            <ScanStatusLine scan={scan} />
          )}
          <span className="eo-score-meta-note">
            {ev && score !== null
              ? `${categories.filter((c) => c.value !== null).length} of ${categories.length} categories measured`
              : !connected
                ? "Service disconnected"
                : "Awaiting system measurements"}
          </span>
        </div>
      </div>
      <ul className="eo-score-cats" aria-label="Score categories">
        {categories.map((c, i) => (
          <li key={c.key}>
            <span className="eo-score-cat-head">
              <span className="truncate">{c.label}</span>
              <b className="tabular-nums">
                {c.value === null ? (
                  "Unavailable"
                ) : (
                  <AnimatedNumber value={c.value} duration={850} />
                )}
              </b>
            </span>
            <span
              className="eo-score-bar"
              style={{ "--v": `${c.value ?? 0}%`, "--i": i } as CSSProperties}
            />
          </li>
        ))}
      </ul>
      <Btn size="sm" variant="ghost" className="eo-score-more w-full" onClick={() => setOpen(true)}>
        <Info aria-hidden="true" className="h-3.5 w-3.5" />
        What makes up this score
      </Btn>
      <Modal
        open={open}
        onClose={() => setOpen(false)}
        title="Overall Optimization Score"
        sub={
          !scan.result
            ? "No scan result yet — awaiting ERROR OPTIMIZER background service connection."
            : `Readings from the Windows backend · scanned ${scan.result.at}`
        }
        footer={
          <Btn variant="primary" onClick={() => setOpen(false)}>
            Got it
          </Btn>
        }
      >
        <div className="space-y-3">
          <p className="text-[12.5px] text-muted-foreground">
            The Dashboard calculates the overall score when the background service returns system
            diagnostics. Each category takes its worst reading, and missing readings are excluded.
          </p>
          {categories.map((c) => (
            <div key={c.key} className="rounded-lg border border-border bg-window p-3">
              <div className="flex items-center justify-between text-[13px] font-bold">
                {c.label}
                <span className="tabular-nums">
                  {c.value ?? "—"}{" "}
                  <span className="text-[10.5px] text-subtle">
                    · weight {Math.round(c.weight * 100)}%
                  </span>
                </span>
              </div>
              <Bar value={c.value ?? 0} className="mt-2" />
              <p className="mt-1.5 text-[11.5px] text-muted-foreground">{c.basis}</p>
            </div>
          ))}
          <KV k="Excellent" v="85 – 100" />
          <KV k="Good" v="70 – 84" />
          <KV k="Needs Attention" v="Below 70" />
        </div>
      </Modal>
    </Card>
  );
});

/* ── 3. Compact system overview ── */
const SystemOverview = memo(function SystemOverview({ scan }: { scan: SystemScan }) {
  const ev = scan.result ? evaluateScan(scan.result.readings) : null;
  const tiles = tilesFromReadings(scan.result?.readings ?? null, ev?.overall ?? null);
  return (
    <section aria-labelledby="eo-overview-title">
      <SectionTitle
        id="eo-overview-title"
        title="SYSTEM OVERVIEW"
        sub={scan.result ? `Last scanned ${scan.result.at}` : "Waiting for system telemetry"}
        right={
          <Link to="/$page" params={{ page: "system-info" }}>
            <Btn size="sm">
              Open System Telemetry
              <ArrowUpRight aria-hidden="true" className="h-3.5 w-3.5" />
            </Btn>
          </Link>
        }
      />
      <ul className="eo-hwm-grid" aria-label="Hardware overview">
        {tiles.map((t, i) => (
          <HwMetric key={t.label} tile={t} index={i} />
        ))}
      </ul>
    </section>
  );
});

/* ── 5a. Navigation shortcuts — open existing pages, never run anything ── */
const ACTION_ICONS: Record<string, LucideIcon> = {
  "one-click": Sparkles,
  boost: Microchip,
  startup: Rocket,
  telemetry: Activity,
  temp: Trash2,
  ram: MemoryStick,
  cache: Eraser,
  network: Wifi,
  "wu-disable": RefreshCw,
  "security-disable": ShieldAlert,
};

const NavShortcuts = memo(function NavShortcuts() {
  return (
    <section aria-labelledby="eo-shortcuts-title">
      <SectionTitle
        id="eo-shortcuts-title"
        title="NAVIGATION SHORTCUTS"
        guide="dashboard.shortcuts"
        sub="Open a page — nothing runs until you start it there"
      />
      <ul className="eo-nav-grid">
        {NAV_SHORTCUTS.map((a) => {
          const Icon = ACTION_ICONS[a.id] ?? Zap;
          return (
            <li key={a.id}>
              <Link
                to="/$page"
                params={{ page: a.to ?? "" }}
                className="eo-nav-tile"
                data-primary={a.id === "one-click" ? "true" : undefined}
              >
                <span className="eo-quick-icon" aria-hidden="true">
                  <Icon className="h-4 w-4" />
                </span>
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-[12.5px] font-bold">{a.title}</span>
                  <span className="block truncate text-[11px] text-muted-foreground">{a.desc}</span>
                </span>
                <ArrowUpRight aria-hidden="true" className="eo-quick-arrow h-4 w-4 text-cyan" />
              </Link>
            </li>
          );
        })}
      </ul>
    </section>
  );
});

/** The tasks each quick card actually sends to the desktop service (same IDs as `trigger`). */
function quickOperations(a: QuickAction): ConfirmOperation[] {
  const cat = a.cat;
  const rows: Record<string, [string, string][]> = {
    ram: [["mem-standby", "Clear standby memory list"]],
    temp: [["temp-windows", "Windows temporary files"], ["temp-user", "User temporary files"], ["temp-crash", "Crash dump files"]],
    cache: [["sys-shader", "DirectX shader cache"], ["browser-chrome", "Chrome cache"], ["browser-edge", "Edge cache"], ["browser-firefox", "Firefox cache"]],
    network: [["network:apply-quick", "Quick network optimization"]],
  };
  return (rows[a.id] ?? [[`auto:${a.id}`, a.title]]).map(([id, name]) => ({ id, name, category: cat }));
}

/* ── 5b. Quick Optimize — each card triggers its optimization action ── */
interface WuStatusSnapshot {
  isSupported?: boolean;
  isDisabled?: boolean;
  partialDriftDetected?: boolean;
  state?: string;
  liveStatus?: string;
  statusReason?: string;
  initialStateSummary?: string;
  lastBatchId?: string;
}

interface SecurityComponentDto {
  id?: string;
  group?: string;
  name?: string;
  status?: string;
  currentState?: string;
  reason?: string;
}

interface SecurityStatusSnapshot {
  isSupported?: boolean;
  tamperProtectionActive?: boolean;
  liveStatus?: string;
  state?: string;
  allComponentsDisabled?: boolean;
  disabledOrAlreadyCount?: number;
  blockedCount?: number;
  unsupportedCount?: number;
  activeCount?: number;
  summaryMessage?: string;
  lastBatchId?: string;
  hasBackup?: boolean;
  components?: SecurityComponentDto[];
}

const QuickOptimize = memo(function QuickOptimize() {
  const connected = useIsBackendConnected();
  const [runningId, setRunningId] = useState<string | null>(null);
  const [action, setAction] = useState<QuickAction | null>(null);
  const [execResult, setExecResult] = useState<ExecutionResult | null>(null);
  const [open, setOpen] = useState(false);
  const [pendingQuick, setPendingQuick] = useState<QuickAction | null>(null);

  // Card A (Permanent Windows Update Disable) confirmation & status state
  const [wuModalOpen, setWuModalOpen] = useState(false);
  const [wuAck, setWuAck] = useState(false);
  const [wuStatus, setWuStatus] = useState<WuStatusSnapshot | null>(null);
  const [wuProbing, setWuProbing] = useState(false);

  // Card B (Permanent Windows Security Disable) two-step warning & confirmation state
  const [secModalOpen, setSecModalOpen] = useState(false);
  const [secStep, setSecStep] = useState<1 | 2>(1);
  const [secWarnAck, setSecWarnAck] = useState(false);
  const [secFinalAck, setSecFinalAck] = useState(false);
  const [secStatus, setSecStatus] = useState<SecurityStatusSnapshot | null>(null);
  const [secProbing, setSecProbing] = useState(false);

  /** Cards ask for confirmation when required; others execute immediately. */
  const request = (a: QuickAction) => {
    if (!hasNativeBackend()) {
      void trigger(a);
      return;
    }
    if (!canStartQuick(runningId)) return;
    if (a.id === "wu-disable") {
      setPendingQuick(a);
      setWuAck(false);
      setWuModalOpen(true);
      setWuProbing(true);
      void sendHostRequest<WuStatusSnapshot>("debloat:wu-status", undefined, 15000)
        .then((s) => {
          if (s && typeof s === "object") setWuStatus(s);
        })
        .catch(() => {})
        .finally(() => setWuProbing(false));
      return;
    }
    if (a.id === "security-disable") {
      setPendingQuick(a);
      setSecStep(1);
      setSecWarnAck(false);
      setSecFinalAck(false);
      setSecModalOpen(true);
      setSecProbing(true);
      void sendHostRequest<SecurityStatusSnapshot>("security:status", undefined, 15000)
        .then((s) => {
          if (s && typeof s === "object") setSecStatus(s);
        })
        .catch(() => {})
        .finally(() => setSecProbing(false));
      return;
    }
    void trigger(a);
  };

  const restoreWindowsUpdates = async () => {
    const a = QUICK_OPTIMIZE.find((q) => q.id === "wu-disable");
    if (!a || !canStartQuick(runningId)) return;
    setWuModalOpen(false);
    const opId = `quick:${a.id}`;
    const token = beginInlineExecution(opId, "quick-optimize", "Restoring Windows Update defaults...", 1);
    if (token === null) return;
    setRunningId(a.id);
    updateInlineExecution(opId, token, {
      phase: "optimizing",
      statusText: "Restoring...",
      currentOperation: "Restoring Windows Update policies, services & tasks",
      percent: null,
    });
    try {
      const res = await sendHostRequest<{ success?: boolean; message?: string; updatedStatus?: WuStatusSnapshot }>(
        "debloat:wu-restore",
        { batchId: wuStatus?.lastBatchId ?? "" },
        60000,
      );
      if (res?.updatedStatus) setWuStatus(res.updatedStatus);
      if (res?.success) {
        updateInlineExecution(opId, token, {
          phase: "completed",
          statusText: "Restored",
          percent: 100,
          summary: res.message ?? "Windows Update defaults restored and verified.",
        });
      } else {
        updateInlineExecution(opId, token, {
          phase: "failed",
          statusText: "Restore failed",
          error: res?.message ?? "Could not restore Windows Update defaults.",
        });
      }
      liveScanCoordinator.notifyOptimizationCompleted("dashboard");
    } catch (err) {
      updateInlineExecution(opId, token, {
        phase: "failed",
        statusText: "Restore failed",
        error: err instanceof Error ? err.message : String(err),
      });
    } finally {
      setRunningId(null);
    }
  };

  const restoreWindowsSecurity = async () => {
    const a = QUICK_OPTIMIZE.find((q) => q.id === "security-disable");
    if (!a || !canStartQuick(runningId)) return;
    setSecModalOpen(false);
    const opId = `quick:${a.id}`;
    const token = beginInlineExecution(opId, "quick-optimize", "Restoring Windows Security...", 1);
    if (token === null) return;
    setRunningId(a.id);
    updateInlineExecution(opId, token, {
      phase: "optimizing",
      statusText: "Restoring...",
      currentOperation: "Restoring Windows Security policies, Defender & Firewall profiles",
      percent: null,
    });
    try {
      const res = await sendHostRequest<{ success?: boolean; outcome?: string; message?: string; updatedStatus?: SecurityStatusSnapshot }>(
        "security:restore",
        { batchId: secStatus?.lastBatchId ?? "" },
        60000,
      );
      if (res?.updatedStatus) setSecStatus(res.updatedStatus);
      if (res?.success && res.outcome === "RESTORED") {
        updateInlineExecution(opId, token, {
          phase: "completed",
          statusText: "Restored",
          percent: 100,
          summary: res.message ?? "Windows Security defaults restored and verified.",
        });
      } else if (res?.outcome === "PARTIAL") {
        updateInlineExecution(opId, token, {
          phase: "partial",
          statusText: "Partially restored",
          skipReason: res.message ?? "Some security components could not be automatically reverted.",
        });
      } else {
        updateInlineExecution(opId, token, {
          phase: "failed",
          statusText: "Restore failed",
          error: res?.message ?? "Could not restore Windows Security defaults.",
        });
      }
      liveScanCoordinator.notifyOptimizationCompleted("dashboard");
    } catch (err) {
      updateInlineExecution(opId, token, {
        phase: "failed",
        statusText: "Restore failed",
        error: err instanceof Error ? err.message : String(err),
      });
    } finally {
      setRunningId(null);
    }
  };

  const trigger = async (a: QuickAction) => {
    const opId = `quick:${a.id}`;
    if (!hasNativeBackend()) {
      const token = beginInlineExecution(opId, "quick-optimize", "Starting...", a.steps.length);
      if (token !== null) {
        updateInlineExecution(opId, token, {
          phase: "failed",
          statusText: "Backend required",
          error: "Connect the desktop service to run this optimization.",
        });
      }
      return;
    }
    if (!canStartQuick(runningId)) return;
    const token = beginInlineExecution(opId, "quick-optimize", "Starting...", a.steps.length);
    if (token === null) return;
    setRunningId(a.id);
    setAction(a);
    setExecResult(null);
    updateInlineExecution(opId, token, {
      phase: "optimizing",
      statusText: "Optimizing...",
      currentOperation: a.steps[0]?.t ?? a.title,
      percent: null,
    });
    const t0 = Date.now();
    try {
      let raw: unknown;
      if (a.id === "ram") {
        raw = await sendHostRequest("auto:execute", { tasks: ["mem-standby"], trigger: "Quick Optimize" }, 60000);
      } else if (a.id === "temp") {
        raw = await sendHostRequest("auto:execute", { tasks: ["temp-windows", "temp-user", "temp-crash"], trigger: "Quick Optimize" }, 90000);
      } else if (a.id === "cache") {
        raw = await sendHostRequest("auto:execute", { tasks: ["sys-shader", "browser-chrome", "browser-edge", "browser-firefox"], trigger: "Quick Optimize" }, 90000);
      } else if (a.id === "network") {
        raw = await sendHostRequest("network:apply-quick", undefined, 30000);
      } else if (a.id === "wu-disable") {
        raw = await sendHostRequest("debloat:wu-disable", { confirmed: true }, 120000);
        const wuRes = (raw && typeof raw === "object" ? raw : {}) as {
          success?: boolean;
          outcome?: string;
          verified?: boolean;
          message?: string;
          updatedStatus?: WuStatusSnapshot;
        };
        if (wuRes.updatedStatus) setWuStatus(wuRes.updatedStatus);
        const wuOutcome = String(wuRes.outcome ?? "").toUpperCase();
        liveScanCoordinator.notifyOptimizationCompleted("dashboard");
        liveScanCoordinator.notifyOptimizationCompleted(a.id);
        if (wuOutcome === "ALREADY_OPTIMIZED") {
          updateInlineExecution(opId, token, {
            phase: "completed",
            statusText: "Already Disabled",
            percent: 100,
            summary: wuRes.message || "Windows Automatic Updates are already disabled and verified.",
          });
          return;
        }
        if (wuRes.success && (wuOutcome === "VERIFIED" || wuRes.verified)) {
          updateInlineExecution(opId, token, {
            phase: "completed",
            statusText: "Completed",
            percent: 100,
            summary: wuRes.message || "Windows Automatic Updates disabled and persistently verified.",
          });
          return;
        }
        if (wuOutcome === "DISABLE_PARTIAL" || wuOutcome === "DISABLE_PENDING") {
          updateInlineExecution(opId, token, {
            phase: "partial",
            statusText: "Partially Disabled",
            skipReason: wuRes.message || "Some Windows Update components could not be verified disabled.",
          });
          return;
        }
        throw new Error(wuRes.message || "Windows Update disable could not be verified.");
      } else if (a.id === "security-disable") {
        raw = await sendHostRequest("security:disable", { confirmed: true, warningAcknowledged: true }, 120000);
        const secRes = (raw && typeof raw === "object" ? raw : {}) as {
          success?: boolean;
          outcome?: string;
          verified?: boolean;
          message?: string;
          disabledCount?: number;
          alreadyDisabledCount?: number;
          blockedCount?: number;
          unsupportedCount?: number;
          failedCount?: number;
          components?: SecurityComponentDto[];
          updatedStatus?: SecurityStatusSnapshot;
        };
        if (secRes.updatedStatus) setSecStatus(secRes.updatedStatus);
        const secOutcome = String(secRes.outcome ?? "").toUpperCase();
        const comps = Array.isArray(secRes.components) ? secRes.components : [];
        const tally = {
          succeeded: (secRes.disabledCount ?? 0) + (secRes.alreadyDisabledCount ?? 0),
          applied: secRes.disabledCount ?? 0,
          skipped: (secRes.blockedCount ?? 0) + (secRes.unsupportedCount ?? 0),
          unverified: 0,
          failed: secRes.failedCount ?? 0,
        };
        const firstBlockedOrUnsupported = comps.find((c) => c.status === "BLOCKED" || c.status === "UNSUPPORTED" || c.status === "FAILED");
        liveScanCoordinator.notifyOptimizationCompleted("dashboard");
        liveScanCoordinator.notifyOptimizationCompleted(a.id);
        if (secOutcome === "ALREADY_OPTIMIZED") {
          updateInlineExecution(opId, token, {
            phase: "completed",
            statusText: "Already Disabled",
            percent: 100,
            counts: tally,
            summary: secRes.message || "All applicable Windows Security components are already disabled.",
          });
          return;
        }
        if (secOutcome === "VERIFIED" && secRes.success) {
          updateInlineExecution(opId, token, {
            phase: "completed",
            statusText: "Completed",
            percent: 100,
            counts: tally,
            summary: secRes.message || "All applicable Windows Security components disabled and verified.",
          });
          return;
        }
        if (secOutcome === "PARTIAL") {
          updateInlineExecution(opId, token, {
            phase: "partial",
            statusText: "Partially Disabled",
            counts: tally,
            skipReason: secRes.message || firstBlockedOrUnsupported?.reason || "Some Windows Security protections remain blocked or unsupported.",
          });
          return;
        }
        throw new Error(secRes.message || firstBlockedOrUnsupported?.reason || "Windows Security disable failed or was blocked.");
      } else {
        raw = await sendHostRequest("auto:run-now", { trigger: a.title }, 90000);
      }
      const rawObj = raw && typeof raw === "object" ? (raw as Record<string, unknown>) : null;
      const taskArr = Array.isArray(rawObj?.["tasks"]) ? (rawObj["tasks"] as Array<Record<string, unknown>>) : null;
      const failedTasks = taskArr?.filter((t) => String(t["outcome"] ?? "").toLowerCase() === "failed") ?? [];
      const completedTasks = taskArr?.filter((t) => String(t["outcome"] ?? "").toLowerCase() === "completed") ?? [];
      if (failedTasks.length > 0 && completedTasks.length === 0) {
        const reason = String(failedTasks[0]?.["reason"] ?? "Operation declined or requires Administrator elevation.");
        throw new Error(reason);
      }
      if (rawObj?.["success"] === false || rawObj?.["Success"] === false) {
        throw new Error(String(rawObj["message"] ?? rawObj["Message"] ?? "Optimization failed."));
      }
      const mappedSteps = taskArr
        ? taskArr.map((t, idx) => {
            const rawStatus = String(t["status"] ?? "").toUpperCase();
            // A task without a reported outcome is never shown as completed.
            const rawOutcome = String(t["outcome"] ?? "not reported").toLowerCase();
            const isAlready = t["alreadyOptimized"] === true || rawStatus === "ALREADY_OPTIMIZED";
            const status = rawOutcome === "failed" ? ("failed" as const) : (["completed", "verified", "success", "alreadyoptimized", "already_optimized"].includes(rawOutcome) && rawStatus !== "NOT_INSTALLED" && rawStatus !== "SKIPPED_BUSY") ? ("completed" as const) : ("skipped" as const);
            let detail = rawStatus;
            if (isAlready) detail = "ALREADY_OPTIMIZED";
            else if (rawStatus === "SKIPPED_BUSY" || String(t["reason"] ?? "").toLowerCase().includes("running") || String(t["reason"] ?? "").toLowerCase().includes("contention")) detail = "SKIPPED_BUSY";
            else if (rawStatus === "NOT_INSTALLED" || String(t["reason"] ?? "").toLowerCase().includes("not installed")) detail = "NOT_INSTALLED";

            return {
              id: String(t["id"] ?? t["taskId"] ?? `${a.id}-${idx}`),
              title: String(t["name"] ?? a.steps[idx]?.t ?? t["taskId"] ?? `Task ${idx + 1}`),
              status,
              reason: typeof t["reason"] === "string" ? t["reason"] : rawOutcome === "not reported" ? "Outcome not reported by the service" : undefined,
              detail,
              alreadyOptimized: isAlready,
            };
          })
        : a.steps.map((s, idx) => ({ id: `${a.id}-${idx}`, title: s.t }));
      const res = normalizeBackendExecutionResult(
        raw,
        a.cat,
        a.title,
        mappedSteps,
        Date.now() - t0,
      );
      setExecResult(res);
      liveScanCoordinator.notifyOptimizationCompleted("dashboard");
      liveScanCoordinator.notifyOptimizationCompleted(a.id);
      const st = runStatus(res);
      const tally = countResults(res.operations);
      if (st === "FAILED") {
        updateInlineExecution(opId, token, {
          phase: "failed",
          statusText: "Failed",
          error: res.error ?? "Execution reported failures.",
          counts: tally,
        });
      } else if (st === "PARTIAL") {
        const reason = res.operations.find((o) => o.status === "skipped" || o.status === "failed")?.reason;
        updateInlineExecution(opId, token, {
          phase: "partial",
          statusText: RUN_STATUS_TITLE[st],
          counts: tally,
          skipReason: reason,
        });
      } else {
        updateInlineExecution(opId, token, {
          phase: "completed",
          statusText: "Completed",
          percent: 100,
          summary: RUN_STATUS_TITLE[st],
          counts: tally,
        });
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      setExecResult({
        module: a.cat,
        title: a.title,
        error: msg,
        durationMs: Date.now() - t0,
        recovery: { available: false, label: "No changes applied" },
        operations: [{ id: a.id, title: a.title, status: "failed", reason: msg }],
      });
      updateInlineExecution(opId, token, {
        phase: "failed",
        statusText: "Failed",
        error: msg,
      });
    } finally {
      setRunningId(null);
    }
  };

  return (
    <section aria-labelledby="eo-quick-title">
      <SectionTitle
        id="eo-quick-title"
        title="QUICK OPTIMIZE"
        guide="dashboard.quick-actions"
        sub="Runs one action right here on the Dashboard"
      />
      <div className="eo-qo-grid">
        {QUICK_OPTIMIZE.map((q) => {
          return (
            <QuickOptimizeCard
              key={q.id}
              action={q}
              connected={connected}
              busyOther={runningId !== null && runningId !== q.id}
              onRun={() => request(q)}
            />
          );
        })}
      </div>
      <p id="eo-quick-busy" className="sr-only">
        Another quick optimization is running. Wait for it to finish.
      </p>

      {/* Card A — High-Risk Confirmation Modal for Permanent Windows Update Disable */}
      <Modal
        open={wuModalOpen}
        onClose={() => {
          if (runningId !== "wu-disable") setWuModalOpen(false);
        }}
        title="Permanent Windows Update Disable?"
        sub="High Risk / Explicit Confirmation Required"
        footer={
          <>
            <Btn variant="quiet" onClick={() => setWuModalOpen(false)}>
              Cancel
            </Btn>
            {(wuStatus?.isDisabled || wuStatus?.partialDriftDetected) && (
              <Btn variant="ghost" onClick={() => void restoreWindowsUpdates()}>
                Restore Windows Update Defaults
              </Btn>
            )}
            <Btn
              variant="danger"
              disabled={!wuAck || wuProbing}
              onClick={() => {
                setWuModalOpen(false);
                if (pendingQuick) void trigger(pendingQuick);
              }}
            >
              Disable Windows Updates
            </Btn>
          </>
        }
      >
        <div className="space-y-3 text-xs leading-relaxed text-muted-foreground">
          <div className="rounded-lg border border-warning/40 bg-warning/10 p-3 text-warning flex items-start gap-2">
            <AlertTriangle aria-hidden="true" className="h-4 w-4 shrink-0 mt-0.5" />
            <span>Disabling automatic Windows Updates stops security patches, cumulative fixes, and Windows updates from installing automatically until you restore them.</span>
          </div>
          {wuProbing ? (
            <p>Inspecting current Windows Update policies, services, and scheduled tasks…</p>
          ) : wuStatus ? (
            <div className="rounded-lg border border-border bg-window p-3 space-y-1">
              <KV k="Live Status" v={wuStatus.isDisabled ? "ALREADY DISABLED" : (wuStatus.state ?? "Active")} />
              <KV k="Summary" v={wuStatus.initialStateSummary || wuStatus.statusReason || "Detected"} />
            </div>
          ) : null}
          <div className="flex items-start gap-2.5 rounded-lg border border-border bg-window px-3 py-2 cursor-pointer" onClick={() => setWuAck(!wuAck)}>
            <Check
              label="I understand that security patches and Windows updates will no longer install automatically."
              on={wuAck}
              onChange={setWuAck}
            />
            <span className="text-xs text-foreground leading-snug">
              I understand that security patches and Windows updates will no longer install automatically.
            </span>
          </div>
        </div>
      </Modal>

      {/* Card B — Two-Step High-Risk Confirmation Modal for Permanent Windows Security Disable */}
      <Modal
        open={secModalOpen}
        onClose={() => {
          if (runningId !== "security-disable") setSecModalOpen(false);
        }}
        title={secStep === 1 ? "Permanent Windows Security Disable — Security Warning" : "Confirm Permanent Windows Security Disable"}
        sub={secStep === 1 ? "Step 1 of 2 · Severe Security Risk" : "Step 2 of 2 · Additional Explicit Confirmation"}
        footer={
          secStep === 1 ? (
            <>
              <Btn variant="quiet" onClick={() => setSecModalOpen(false)}>
                Cancel
              </Btn>
              {(secStatus?.hasBackup || (secStatus?.disabledOrAlreadyCount ?? 0) > 0) && (
                <Btn variant="ghost" onClick={() => void restoreWindowsSecurity()}>
                  Restore Security Defaults
                </Btn>
              )}
              <Btn variant="danger" disabled={!secWarnAck} onClick={() => setSecStep(2)}>
                Continue to Final Confirmation
              </Btn>
            </>
          ) : (
            <>
              <Btn variant="quiet" onClick={() => setSecStep(1)}>
                Back
              </Btn>
              <Btn
                variant="danger"
                disabled={!secFinalAck}
                onClick={() => {
                  setSecModalOpen(false);
                  if (pendingQuick) void trigger(pendingQuick);
                }}
              >
                Disable Windows Security Permanently
              </Btn>
            </>
          )
        }
      >
        {secStep === 1 ? (
          <div className="space-y-3 text-xs leading-relaxed text-muted-foreground">
            <div className="rounded-lg border border-danger/40 bg-danger/10 p-3 text-danger flex items-start gap-2">
              <AlertTriangle aria-hidden="true" className="h-4 w-4 shrink-0 mt-0.5" />
              <span><strong>WARNING:</strong> Disabling Windows Security protections substantially increases exposure to malware, ransomware, malicious downloads, and network attacks. Tamper Protection, organizational policies, Secure Boot, TPM, BitLocker, and UAC are never bypassed.</span>
            </div>
            {secProbing ? (
              <p>Inspecting Microsoft Defender, Firewall, SmartScreen, and Windows Security protections…</p>
            ) : secStatus ? (
              <div className="rounded-lg border border-border bg-window p-3 space-y-1">
                <KV k="Live State" v={secStatus.allComponentsDisabled ? "ALREADY DISABLED" : (secStatus.state ?? "Active")} />
                <KV k="Tamper Protection" v={secStatus.tamperProtectionActive ? "Active (Blocks Defender changes)" : "Off"} />
                <KV k="Component Summary" v={secStatus.summaryMessage || "Detected"} />
              </div>
            ) : null}
            <div className="flex items-start gap-2.5 rounded-lg border border-border bg-window px-3 py-2 cursor-pointer" onClick={() => setSecWarnAck(!secWarnAck)}>
              <Check
                label="I understand that disabling security protections substantially increases exposure to malware, ransomware, malicious downloads, and network attacks."
                on={secWarnAck}
                onChange={setSecWarnAck}
              />
              <span className="text-xs text-foreground leading-snug">
                I understand that disabling security protections substantially increases exposure to malware, ransomware, malicious downloads, and network attacks.
              </span>
            </div>
          </div>
        ) : (
          <div className="space-y-3 text-xs leading-relaxed text-muted-foreground">
            <p>
              This applies backed-up persistent configuration across applicable Microsoft Defender settings, Windows Firewall (Domain/Private/Public), SmartScreen &amp; reputation checks, Network Protection, and Controlled Folder Access, then verifies every component via independent readback.
            </p>
            {secStatus?.components && secStatus.components.length > 0 && (
              <div className="max-h-40 overflow-y-auto rounded-lg border border-border bg-window p-2 space-y-1">
                {secStatus.components.map((c, i) => (
                  <div key={c.id ?? i} className="flex items-center justify-between gap-2 text-[11px]">
                    <span className="truncate">{c.name}</span>
                    <span className="font-mono text-subtle shrink-0">{c.status}</span>
                  </div>
                ))}
              </div>
            )}
            <div className="flex items-start gap-2.5 rounded-lg border border-border bg-window px-3 py-2 cursor-pointer" onClick={() => setSecFinalAck(!secFinalAck)}>
              <Check
                label="Final confirmation: execute Permanent Windows Security Disable now."
                on={secFinalAck}
                onChange={setSecFinalAck}
              />
              <span className="text-xs text-foreground leading-snug">
                Final confirmation: execute Permanent Windows Security Disable now.
              </span>
            </div>
          </div>
        )}
      </Modal>
    </section>
  );
});

function QuickOptimizeCard({
  action: q,
  connected,
  busyOther,
  onRun,
}: {
  action: QuickAction;
  connected: boolean;
  busyOther: boolean;
  onRun: () => void;
}) {
  const Icon = ACTION_ICONS[q.id] ?? Zap;
  const opId = `quick:${q.id}`;
  const state = useInlineExecution(opId, "quick-optimize");
  const active = isInlineActive(state.phase);
  return (
    <div className="eo-quick" data-state={active ? "running" : state.phase !== "idle" ? state.phase : undefined}>
      <button
        type="button"
        onClick={onRun}
        disabled={active || busyOther}
        aria-describedby={busyOther ? "eo-quick-busy" : undefined}
        className="flex w-full flex-1 flex-col text-left"
      >
        <span className="flex w-full items-start justify-between gap-2">
          <span className="eo-quick-icon" aria-hidden="true">
            <Icon className="h-4 w-4" />
          </span>
          {active ? (
            <Loader2 aria-hidden="true" className="h-4 w-4 animate-spin text-cyan" />
          ) : (
            <Play aria-hidden="true" className="eo-quick-arrow h-3.5 w-3.5 text-subtle" />
          )}
        </span>
        <Label className="mt-2 text-[9.5px] text-cyan">{q.cat}</Label>
        <span className="mt-0.5 block text-[13px] font-bold">{q.title}</span>
        <span className="mt-0.5 block flex-1 text-[11px] leading-snug text-muted-foreground">
          {q.desc}
        </span>
        {state.phase === "idle" && (
          <span className="eo-quick-foot">
            <span>{connected ? "Run now" : "Requires backend"}</span>
          </span>
        )}
      </button>
      <InlineOptimizationExecution
        state={state}
        compact
        onDone={() => resetInlineExecution(opId)}
        onRetry={onRun}
      />
    </div>
  );
}
