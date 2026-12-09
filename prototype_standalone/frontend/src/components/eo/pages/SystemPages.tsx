// InputOptimizerView, SystemInfoView, RegistryTweakView, RegistryValuesView, RegistryValuesRamView, GpuRegistryValuesView
import { runLabel } from "@/lib/eo/actionLabel";
import { useEffect, useState, useMemo, useCallback, useRef, type ReactNode } from "react";
import { toast } from "sonner";
import { useOptimizationFlow } from "../useOptimizationFlow";
import type { DetailStatus } from "@/lib/eo/progressModel";
import { AlertCircle, ArrowUpRight, CheckCircle2, Cpu, Gauge, MemoryStick, MousePointer2, RotateCcw, ShieldCheck, SlidersHorizontal, type LucideIcon } from "lucide-react";
import { Link, useNavigate } from "@tanstack/react-router";
import { usePageScan } from "../usePageScan";
import { hasNativeBackend, useIsBackendConnected, isDesktopApp } from "@/lib/eo/nativeBridge";
import { isBackendConnected, reconnectBackend, useFeatureConnection } from "@/lib/eo/connectionStore";
import { assertHostActionSucceeded, sendHostRequest } from "@/lib/eo/hostRpc";
import { liveScanCoordinator } from "@/lib/eo/liveScanCoordinator";
import { parseReadings, type ScanReadings } from "@/lib/eo/dashboardScan";
import { buildRamTierOptions, RAM_TIER_KB_MAP, resolveEligibleRamTier, type RamTierEligibilityOption } from "@/lib/eo/registryValues";
import { updateSharedScanReadings, useSharedTelemetryState } from "@/lib/eo/telemetryStore";
import { isLiveFresh } from "@/lib/eo/v4Telemetry";
import {
  BackLink,
  Badge,
  Bar,
  Btn,
  Card,
  Check,
  CheckRow,
  Chips,
  Cols,
  Details,
  KV,
  Label,
  Modal,
  PageHeader,
  RiskBadge,
  SectionTitle,
  SelectionBar,
  StatTiles,
  SelectMark,
  OptItem,
  OptCatalogSummary,
  OptActionBar,
  OptWorkspace,
  OptMain,
  OptAside,
  OptToolbar,
  OptSearch,
  OptEmptyState,
  matchesOptQuery,
  OptGroupedList,
  optItemState,
  CatalogFilterDropdown,
  normalizeFilterScope,
  whyDisabled,
} from "../kit";
import type { GuideId } from "@/lib/eo/guides";
import { RunModal } from "../RunModal";
import { StatusIndicator } from "../StatusIndicator";
import { PremiumSelect } from "../dropdown";
import { TelemetryConsole } from "../Telemetry";
import { HealthCheck } from "../HealthCheck";
import {
  buildExecutionPlan,
  clampSelection,
  eligibleSelection,
  isSelectable,
  toggleInSet,
} from "@/lib/eo/selection";
import {
  INPUT_CANONICAL_TO_FRONTEND,
  INPUT_ITEMS,
  INPUT_MODES,
  exclusionReason,
  modeSelection,
  parseInputMode,
  type InputItem,
  type InputMode,
} from "@/lib/eo/inputModes";
import { useModedSelection, usePersistedSelection } from "../useSelection";
import { combinedRegistryCount, currentRegistryScan, parseRegistryScan, registryScanLabel, type RegistryScanResult } from "@/lib/eo/registryScan";
import { type Risk } from "@/lib/eo/data";
import { normalizeOptimizationCatalog } from "@/lib/eo/catalogContract";
import { cn } from "@/lib/utils";

/* ───────── INPUT OPTIMIZER (ALL ELIGIBLE default + CUSTOM selection) ───────── */
interface RawInputReportPayload {
  status?: string;
  medianIntervalMs?: number | null;
  p95IntervalMs?: number | null;
  p99IntervalMs?: number | null;
  maxIntervalMs?: number | null;
  longGapCount?: number;
  burstCount?: number;
  effectiveArrivalHz?: number | null;
  appDispatchMeanUs?: number | null;
  totalMouseEvents?: number;
  totalKeyboardEvents?: number;
  perDeviceTimings?: Array<{
    deviceName?: string;
    deviceKind?: string;
    totalEvents?: number;
    devicePollingRateHz?: number | null;
    medianIntervalMs?: number | null;
    stdDevJitterMs?: number | null;
    p99IntervalMs?: number | null;
    summary?: string;
  }>;
  motionStability?: {
    motionMode?: string;
    sampleCount?: number;
    angleSnapScore?: number | null;
    angleSnapSuspected?: boolean;
    stationaryMicroNoiseCount?: number;
    velocitySpikeCount?: number;
    confidence?: string;
    limitations?: string;
    summary?: string;
  } | null;
}

interface AimShakeReportPayload {
  primaryClassification?: string;
  classificationConfidence?: string;
  summary?: string;
  limitations?: string;
  findings?: Array<{
    classification?: string;
    severity?: string;
    confidence?: string;
    summary?: string;
    recommendedAction?: string;
  }>;
}

interface InputLatencyResult {
  isMeasured?: boolean;
  sampleCount?: number;
  averageIntervalMs?: number | null;
  pollingHz?: number | null;
  jitterMs?: number | null;
  timerResolutionMs?: number | null;
  reason?: string | null;
  report?: RawInputReportPayload | null;
  aimShake?: AimShakeReportPayload | null;
}

interface DetectedInputDevice {
  deviceId?: string;
  deviceName?: string;
  deviceType?: string;
  transportType?: string;
  manufacturer?: string;
  vid?: string;
  pid?: string;
  deviceClass?: string;
  deviceInterface?: string;
  rawDevicePath?: string;
  instanceId?: string;
  isPhysical?: boolean;
  isTouchpad?: boolean;
  isInternal?: boolean;
  driverProvider?: string;
  driverVersion?: string;
  hidUsagePage?: number;
  hidUsage?: number;
  hidUsageName?: string;
  deviceStatus?: string;
  usbControllerName?: string;
  usbPowerPolicySummary?: string;
  pollingRateStatus?: string;
}

export interface InputScanResponse {
  items?: Array<{ id?: string; isApplied?: boolean; alreadyOptimized?: boolean }>;
  actions?: Array<{ id?: string; status?: string; Status?: string }>;
  devices?: DetectedInputDevice[];
  timerResolutionMs?: number | null;
  timerMs?: number | null;
  mouseTunedCount?: number;
  keyboardTunedCount?: number;
  mouseDeviceName?: string;
  keyboardDeviceName?: string;
  mouseStatus?: string;
  keyboardStatus?: string;
}

export interface InputCatalogItem {
  id: string;
  name: string;
  cat: string;
  risk: Risk;
  desc?: string;
  done: boolean;
  ineligible?: boolean | undefined;
  isApplied?: boolean;
  reason?: string | undefined;
  currentValue?: string | undefined;
  targetValue?: string | undefined;
  eligibilityState?: string;
}

export function InputOptimizerPage() {
  const connected = useIsBackendConnected();
  const [backendItems, setBackendItems] = useState<InputCatalogItem[] | null>(null);
  const [backendScanned, setBackendScanned] = useState(false);
  const [deviceList, setDeviceList] = useState<DetectedInputDevice[]>([]);
  const [showDeviceDetails, setShowDeviceDetails] = useState(false);
  const [detail, setDetail] = useState<InputCatalogItem | null>(null);
  const [inputView, setInputView] = useState("ACTIONABLE");
  const [inputQuery, setInputQuery] = useState("");
  const [inputProfile, setInputProfile] = useState<"SafeInputStability" | "CompetitiveGaming" | "FrameTimeStability" | "Custom">("CompetitiveGaming");
  const [inputMeta, setInputMeta] = useState<{
    mouse: string;
    mouseStatus?: string;
    keyboard: string;
    keyboardStatus?: string;
    timer: string;
  } | null>(null);
  const scanGenRef = useRef(0);

  const scan = usePageScan("input-optimizer", async () => {
    const currentGen = ++scanGenRef.current;
    if (!hasNativeBackend()) {
      throw new Error("ERROR OPTIMIZER background service disconnected.");
    }
    try {
      const [res, sysScan] = await Promise.all([
        sendHostRequest<Record<string, unknown>>("input:scan", { profile: inputProfile }, 20000),
        sendHostRequest<{ readings?: { latency?: { timerMs?: number | null } } }>("system:scan", undefined, 20000).catch(() => null),
      ]);
      if (currentGen !== scanGenRef.current) return;

      const norm = normalizeOptimizationCatalog(res, "input-optimizer");
      const mappedItems: InputCatalogItem[] = norm.items.map((ni) => ({
        id: ni.id,
        name: ni.name,
        cat: ni.category || "INPUT",
        risk: ni.risk as Risk,
        desc: ni.description || ni.reason || "",
        done: ni.done,
        ineligible: ni.ineligible ? true : undefined,
        isApplied: ni.isApplied,
        reason: ni.reason || ni.applicabilityReason,
        currentValue: ni.currentState,
        targetValue: ni.targetValue,
        eligibilityState: ni.eligibilityState,
      }));

      setBackendItems(mappedItems);
      setBackendScanned(true);

      const rawDevs = (res && typeof res === "object" && (res["devices"] ?? res["Devices"])) as DetectedInputDevice[] | undefined;
      const devices = Array.isArray(rawDevs) ? rawDevs : [];
      setDeviceList(devices);

      const rawTimer = (res && typeof res === "object" && (res["timerResolutionMs"] ?? res["timerMs"] ?? res["TimerResolutionMs"] ?? res["TimerMs"])) as number | undefined;
      const timerVal = typeof rawTimer === "number" ? rawTimer : sysScan?.readings?.latency?.timerMs;

      const rawMouseCount = (res && typeof res === "object" && (res["mouseTunedCount"] ?? res["MouseTunedCount"])) as number | undefined;
      const rawKbCount = (res && typeof res === "object" && (res["keyboardTunedCount"] ?? res["KeyboardTunedCount"])) as number | undefined;

      const mouseCount = typeof rawMouseCount === "number"
        ? rawMouseCount
        : mappedItems.filter((x) => (x.id.startsWith("mouse") || x.id.includes("mou") || x.id.includes("pointer") || x.id.includes("cursor")) && x.done).length;
      const keyboardCount = typeof rawKbCount === "number"
        ? rawKbCount
        : mappedItems.filter((x) => (x.id.startsWith("kb") || x.id.includes("kbd") || x.id.includes("keyboard") || x.id.includes("debounce") || x.id.includes("filter_keys") || x.id.includes("sticky_keys")) && x.done).length;

      const hasMouse = devices.some((d) => d.deviceType === "Mouse" || d.isTouchpad);
      const hasKeyboard = devices.some((d) => d.deviceType === "Keyboard");

      setInputMeta({
        mouse: hasMouse ? `${mouseCount} configured setting(s)` : "No pointing device reported",
        mouseStatus: hasMouse ? "Detected" : devices.length > 0 ? "Not detected" : "Unavailable",
        keyboard: hasKeyboard ? `${keyboardCount} configured setting(s)` : "No keyboard device reported",
        keyboardStatus: hasKeyboard ? "Detected" : devices.length > 0 ? "Not detected" : "Unavailable",
        timer: typeof timerVal === "number" && timerVal > 0 ? `${timerVal.toFixed(2)} ms` : "Unavailable",
      });
    } catch (err) {
      if (currentGen === scanGenRef.current) {
        setBackendScanned(false);
        throw err;
      }
    }
  });

  const handleRefresh = useCallback(() => {
    scanGenRef.current += 1;
    setBackendScanned(false);
    setBackendItems(null);
    setDeviceList([]);
    setInputMeta(null);
    setDetail(null);
    setInputView("ACTIONABLE");
    scan.refresh();
  }, [scan]);

  const items: InputCatalogItem[] = backendItems ?? (backendScanned ? [] : INPUT_ITEMS.map((i) => ({
    id: i.id,
    name: i.title,
    cat: i.group === "advanced" ? "ADVANCED" : "MOUSE",
    risk: i.risk,
    desc: i.desc,
    done: i.done || false,
    ineligible: i.unsupported,
    reason: i.compat,
  })));

  const eligibleItems = useMemo(
    () => items.filter((i): i is InputCatalogItem => Boolean(i && !i.ineligible && !i.done)),
    [items],
  );
  const alreadyOptimizedItems = useMemo(
    () => items.filter((i): i is InputCatalogItem => Boolean(i && i.done && !i.ineligible)),
    [items],
  );
  const ineligibleItems = useMemo(
    () => items.filter((i): i is InputCatalogItem => Boolean(i && i.ineligible)),
    [items],
  );

  const inputSel = useModedSelection<string>("input-optimizer", eligibleItems);
  const { sel, setSel } = inputSel;
  const isCustom = inputSel.mode === "CUSTOM";
  const runItems = useMemo(
    () => (backendScanned ? eligibleItems.filter((i) => sel.has(i.id)) : []),
    [backendScanned, eligibleItems, sel],
  );

  const [testing, setTesting] = useState(false);
  const [testProgress, setTestProgress] = useState(0);
  const [latencyRes, setLatencyRes] = useState<InputLatencyResult | null>(null);
  const [run, setRun] = useState(false);

  useEffect(() => {
    return () => {
      if (hasNativeBackend()) {
        void sendHostRequest("input:latency-cancel", undefined, 3000).catch(() => undefined);
      }
    };
  }, []);

  const runLatencyTest = async (seconds: number) => {
    if (testing) return;
    setTesting(true);
    setTestProgress(5);
    const t0 = Date.now();
    const timer = window.setInterval(() => {
      const pct = Math.min(95, Math.round(((Date.now() - t0) / (seconds * 1000)) * 95));
      setTestProgress(Math.max(5, pct));
    }, 250);
    try {
      const raw = (await sendHostRequest(
        "input:latency-test",
        { durationSeconds: seconds },
        (seconds + 10) * 1000,
      )) as Record<string, unknown> | null;
      const samples = Number(raw?.["samples"] ?? raw?.["sampleCount"] ?? 0);
      const measured = Boolean(raw?.["hasInput"] ?? raw?.["isMeasured"] ?? samples > 0) && samples > 0;
      const avgMs = raw?.["avgIntervalMs"] ?? raw?.["averageIntervalMs"];
      const hzVal = raw?.["pollingHz"];
      const jitVal = raw?.["jitterMs"];
      const timerRes = raw?.["timerResolutionMs"];
      const msgVal = raw?.["message"] ?? raw?.["reason"];
      const normalized: InputLatencyResult = {
        isMeasured: measured,
        sampleCount: samples,
        averageIntervalMs: measured && typeof avgMs === "number" ? avgMs : null,
        pollingHz: measured && typeof hzVal === "number" ? hzVal : null,
        jitterMs: measured && typeof jitVal === "number" ? jitVal : null,
        timerResolutionMs: typeof timerRes === "number" && timerRes > 0 ? timerRes : null,
        reason: typeof msgVal === "string" && msgVal ? msgVal : null,
        report: (raw?.["report"] as RawInputReportPayload | undefined) ?? null,
        aimShake: (raw?.["aimShake"] as AimShakeReportPayload | undefined) ?? null,
      };
      setLatencyRes(normalized);
      setTestProgress(100);
      if (normalized.isMeasured) {
        toast.success(`Input latency measured (${normalized.sampleCount ?? 0} samples)`, {
          description: normalized.pollingHz ? `Estimated polling: ${Math.round(normalized.pollingHz)} Hz` : undefined,
        });
      } else {
        toast.info("NO DATA — No pointer input captured", {
          description: normalized.reason ?? "No pointer movement was captured during sampling. Move your mouse continuously during the test window.",
        });
      }
    } catch (err) {
      toast.error("Input latency test failed", {
        description: err instanceof Error ? err.message : String(err),
      });
    } finally {
      window.clearInterval(timer);
      setTesting(false);
    }
  };

  const normInputView = normalizeFilterScope(inputView);
  const viewPool: InputCatalogItem[] =
    normInputView === "OPTIMIZED"
      ? alreadyOptimizedItems
      : normInputView === "INELIGIBLE"
        ? ineligibleItems
        : normInputView === "ALL"
          ? items
          : eligibleItems; // ACTIONABLE or ELIGIBLE

  const vis = viewPool.filter((i) => matchesOptQuery([i.name, i.id, i.reason], inputQuery));

  const tog = (id: string) => {
    const target = eligibleItems.find((it) => it.id === id);
    if (!target) return;
    setSel((s) => toggleInSet(s, id));
  };

  return (
    <div className="eo-input-page space-y-3">
      <PageHeader
        title="Input Optimizer"
        sub="Pointer, keyboard and timer latency tuning."
        scan={{ ...scan, refresh: handleRefresh }}
      />
      <OptWorkspace>
      <OptMain>
      <Card className="eo-opt-panel eo-opt-main">
        <SectionTitle
          title="Input optimizations"
          guide="input.modes"
          sub={
            backendScanned && deviceList.length > 0
              ? `${deviceList.filter((d) => d.isPhysical !== false).length} input interface(s) identified via Windows PnP Configuration Manager.`
              : "Live input hardware device properties."
          }
          right={
            <Btn
              variant="ghost"
              size="sm"
              onClick={() => setShowDeviceDetails(true)}
              disabled={!backendScanned || deviceList.length === 0}
              disabledReason={!backendScanned ? "Waiting for the desktop service to scan your input devices" : "The desktop service reported no input devices"}
              title="Hardware & HID diagnostic details"
            >
              <MousePointer2 aria-hidden="true" className="h-3.5 w-3.5" />
              Devices
            </Btn>
          }
        />
        <OptToolbar
          search={<OptSearch label="Search input optimizations" value={inputQuery} onChange={setInputQuery} />}
          filters={
            <div className="flex flex-wrap items-center gap-2">
              <div className="eo-opt-filter eo-opt-filter-sm">
                <PremiumSelect
                  label="Input optimization profile"
                  value={inputProfile}
                  onChange={(v) => {
                    const next = v as "SafeInputStability" | "CompetitiveGaming" | "FrameTimeStability" | "Custom";
                    setInputProfile(next);
                    void sendHostRequest<Record<string, unknown>>("input:scan", { profile: next }, 20000)
                      .then(() => scan.refresh())
                      .catch(() => undefined);
                  }}
                  options={[
                    { value: "SafeInputStability", label: "Safe Input Stability" },
                    { value: "CompetitiveGaming", label: "Competitive Gaming" },
                    { value: "FrameTimeStability", label: "Frame-Time Stability" },
                    { value: "Custom", label: "Custom" },
                  ]}
                />
              </div>
              <div className="eo-opt-filter">
                <CatalogFilterDropdown
                  value={inputView}
                  onChange={setInputView}
                  counts={{
                    actionable: backendScanned ? eligibleItems.length : 0,
                    optimized: backendScanned ? alreadyOptimizedItems.length : 0,
                    ineligible: backendScanned ? ineligibleItems.length : 0,
                    all: backendScanned ? items.length : 0,
                  }}
                />
              </div>
            </div>
          }
        />

        <OptActionBar
          selection={
            <SelectionBar
              count={backendScanned ? sel.size : 0}
              total={backendScanned ? inputSel.eligibleCount : 0}
              moded={backendScanned ? inputSel : undefined}
              title="Input Optimizer"
            />
          }
          summary={
            backendScanned && eligibleItems.length === 0 ? (
              <span className="font-medium text-success">Everything is already optimized. No changes are necessary.</span>
            ) : (
              <>
                <span className={cn("font-semibold", isCustom ? "text-cyan" : "text-success")}>
                  {isCustom ? "Custom selection only" : "Eligible optimizations only"}
                </span>
                {backendScanned && inputSel.highRiskSelectedCount > 0 && (
                  <span className="font-semibold text-warning"> · {inputSel.highRiskSelectedCount} high-risk — review before applying</span>
                )}
              </>
            )
          }
          action={
            <Btn
              variant="primary"
              disabled={!backendScanned || scan.scanning || !runItems.length || eligibleItems.length === 0}
              disabledReason={whyDisabled(
                [!backendScanned, "Waiting for the desktop service to scan your input devices"],
                [scan.scanning, "Scan in progress — wait for it to finish"],
                [eligibleItems.length === 0, "Nothing eligible to apply — every reported item is already applied or ineligible"],
                [!runItems.length, "Select at least one optimization to apply"],
              )}
              onClick={() => setRun(true)}
            >
              {runLabel("Input")}
            </Btn>
          }
        />

        {!backendScanned ? (
          <OptEmptyState kind={scan.scanning ? "scanning" : "waiting"}>
            {scan.scanning ? "Analyzing input devices, pointer sampling and system timers…" : "Awaiting input optimization scan from background service."}
          </OptEmptyState>
        ) : vis.length === 0 ? (
          <OptEmptyState kind={(inputView === "ACTIONABLE" || inputView === "ELIGIBLE") && eligibleItems.length === 0 ? "optimal" : "empty"}>
            {(inputView === "ACTIONABLE" || inputView === "ELIGIBLE") && eligibleItems.length === 0
              ? `Everything is already optimized. No changes are necessary.${alreadyOptimizedItems.length > 0 ? ` (${alreadyOptimizedItems.length} verified optimal in Optimized view)` : ""}`
              : inputView === "OPTIMIZED"
                ? "No verified already-optimal input optimizations recorded yet."
                : inputView === "INELIGIBLE"
                  ? "No unsupported or ineligible input optimizations for this hardware configuration."
                  : "No input optimizations match the active search or view filter."}
          </OptEmptyState>
        ) : (
          <OptGroupedList
            label="Input optimizations"
            items={vis.filter((i): i is InputCatalogItem => Boolean(i))}
            groupOf={(i) => i.cat}
            render={(i) => (
              <OptItem
                key={i.id}
                name={i.name}
                purpose={i.reason}
                risk={i.risk}
                state={optItemState(i)}
                selected={sel.has(i.id)}
                onToggle={() => tog(i.id)}
                onDetails={() => setDetail(i)}
              />
            )}
          />
        )}
      </Card>
      <Card className="eo-input-test">
        <SectionTitle
          title="INPUT LATENCY TEST"
          guide="input.test"
          sub="Measures pointer polling timing and system timer stability."
          right={["5 SEC TEST", "10 SEC TEST", "30 SEC TEST"].map((x) => {
            const sec = parseInt(x, 10) || 5;
            return (
              <Btn
                key={x}
                size="sm"
                disabled={testing}
                onClick={() => void runLatencyTest(sec)}
              >
                {x}
              </Btn>
            );
          })}
        />
        {testing && <Bar value={testProgress} className="mb-3" />}
        <StatTiles
          items={[
            { label: "SAMPLES", value: latencyRes ? String(latencyRes.sampleCount ?? 0) : "—" },
            {
              label: "AVG INTERVAL",
              value: !latencyRes
                ? "—"
                : latencyRes.isMeasured && latencyRes.averageIntervalMs != null
                  ? `${latencyRes.averageIntervalMs.toFixed(2)} ms`
                  : "NO DATA",
            },
            {
              label: "FREQUENCY",
              value: !latencyRes
                ? "—"
                : latencyRes.isMeasured && latencyRes.pollingHz != null
                  ? `${Math.round(latencyRes.pollingHz)} Hz`
                  : "NO DATA",
            },
            {
              label: "JITTER",
              value: !latencyRes
                ? "—"
                : latencyRes.isMeasured && latencyRes.jitterMs != null
                  ? `${latencyRes.jitterMs.toFixed(2)} ms`
                  : "NO DATA",
            },
            { label: "TIMER RES",
              value: latencyRes?.timerResolutionMs != null
                ? `${latencyRes.timerResolutionMs.toFixed(2)} ms`
                : inputMeta?.timer ?? "—",
            },
          ]}
        />
        {latencyRes?.isMeasured && latencyRes.report && (
          <div className="mt-3 space-y-2 rounded-lg border border-border/60 bg-window p-3 text-[11px]">
            <div className="flex flex-wrap gap-x-4 gap-y-1 font-mono text-muted-foreground">
              <span>Median: <strong className="text-foreground">{latencyRes.report.medianIntervalMs?.toFixed(2) ?? "—"} ms</strong></span>
              <span>P95: <strong className="text-foreground">{latencyRes.report.p95IntervalMs?.toFixed(2) ?? "—"} ms</strong></span>
              <span>P99: <strong className="text-foreground">{latencyRes.report.p99IntervalMs?.toFixed(2) ?? "—"} ms</strong></span>
              <span>Max: <strong className="text-foreground">{latencyRes.report.maxIntervalMs?.toFixed(2) ?? "—"} ms</strong></span>
              <span>Long Gaps: <strong className="text-foreground">{latencyRes.report.longGapCount ?? 0}</strong></span>
              <span>Bursts: <strong className="text-foreground">{latencyRes.report.burstCount ?? 0}</strong></span>
              <span>Keyboard pkts: <strong className="text-foreground">{latencyRes.report.totalKeyboardEvents ?? 0}</strong></span>
            </div>
            {latencyRes.report.motionStability && (
              <div className="border-t border-border/40 pt-2">
                <div className="flex flex-wrap items-center gap-2">
                  <Badge tone="cyan" className="text-[10px]">
                    {latencyRes.aimShake?.primaryClassification ?? "UNKNOWN"}
                  </Badge>
                  <span className="font-medium text-foreground">
                    Motion &amp; Aim Stability ({latencyRes.report.motionStability.confidence ?? "Low"} confidence)
                  </span>
                  {latencyRes.report.motionStability.angleSnapScore != null && (
                    <span className="font-mono text-muted-foreground">
                      Angle-Snap Index: {latencyRes.report.motionStability.angleSnapScore.toFixed(2)}x
                    </span>
                  )}
                </div>
                <p className="mt-1 text-muted-foreground">{latencyRes.report.motionStability.summary}</p>
                {latencyRes.report.motionStability.limitations && (
                  <p className="mt-0.5 text-[10px] text-muted-foreground/80">{latencyRes.report.motionStability.limitations}</p>
                )}
              </div>
            )}
          </div>
        )}
        <p className="mt-2 text-[10.5px] text-muted-foreground">
          {testing
            ? "Sampling live Win32 WM_INPUT pointer timestamps — move the mouse continuously."
            : latencyRes
              ? latencyRes.isMeasured
                ? `Measured ${latencyRes.sampleCount ?? 0} raw pointer samples via Win32 WM_INPUT + QPC.`
                : `NO DATA: ${latencyRes.reason ?? "No pointer movement was captured during sampling. Latency and jitter were not calculated."}`
              : "Click a test duration above to capture live Win32 raw pointer timing."}
        </p>
        <Details
          inline
          title="Reference timing targets"
          hint="Expected optimization improvement profile"
        >
          <Cols cols="1fr 40px 1fr">
            <div className="rounded-lg border border-border bg-window p-3">
              <Label className="mb-2">DEFAULT WINDOWS BASELINE</Label>
              <KV k="Polling Rate:" v="Hardware-dependent" />
              <KV k="Timer Resolution:" v="15.6 ms" />
              <KV k="Signal Jitter:" v="Baseline" />
            </div>
            <div className="flex items-center justify-center text-cyan">→</div>
            <div className="rounded-lg border border-success/30 bg-window p-3">
              <Label className="mb-2 text-success">OPTIMIZATION TARGET</Label>
              <KV k="Polling Rate:" v="Native device rate" />
              <KV k="Timer Resolution:" v="0.5 ms" />
              <KV k="Signal Jitter:" v="Minimized" />
            </div>
          </Cols>
        </Details>
      </Card>
      </OptMain>
      <OptAside>
        <OptCatalogSummary
          status={
            !connected
              ? { tone: "muted", label: "DISCONNECTED" }
              : scan.scanning
                ? { tone: "warn", label: "SCANNING", active: true }
                : !backendScanned
                  ? { tone: "muted", label: "AWAITING SCAN" }
                  : eligibleItems.length === 0
                    ? { tone: "pos", label: "OPTIMAL" }
                    : { tone: "info", label: `${eligibleItems.length} READY` }
          }
          total={{ label: "Catalog items", value: backendScanned ? items.length : "—" }}
          counts={[
            { label: "Eligible", value: backendScanned ? eligibleItems.length : "—", tone: "cyan" },
            { label: isCustom ? "Custom selected" : "Selected", value: backendScanned ? runItems.length : "—" },
            { label: "Optimized", value: backendScanned ? alreadyOptimizedItems.length : "—", tone: "success" },
            { label: "Ineligible", value: backendScanned ? ineligibleItems.length : "—" },
          ]}
          risk={
            backendScanned
              ? {
                  safe: eligibleItems.filter((i) => i.risk === "SAFE" || i.risk === "LOW").length,
                  medium: eligibleItems.filter((i) => i.risk === "MEDIUM").length,
                  high: eligibleItems.filter((i) => i.risk === "HIGH").length,
                  label: "Eligible risk",
                }
              : undefined
          }
        />
        <Card className="eo-opt-context">
          <SectionTitle title="Device context" />
          <dl className="eo-ctx-list">
            {(
              [

          {
            label: "MOUSE",
            value: backendScanned && latencyRes?.isMeasured && latencyRes.pollingHz
              ? `${Math.round(latencyRes.pollingHz)} Hz Active`
              : (backendScanned && scan.ready ? (inputMeta?.mouseStatus ?? "Detected") : "—"),
            sub: backendScanned && scan.ready && inputMeta
              ? `Hardware Detected · ${inputMeta.mouse}`
              : "Not scanned",
          },
          {
            label: "KEYBOARD",
            value: backendScanned && scan.ready ? (inputMeta?.keyboardStatus ?? "Detected") : "—",
            sub: backendScanned && scan.ready && inputMeta
              ? `Hardware Detected · ${inputMeta.keyboard}`
              : "Not scanned",
          },
          {
            label: "SYSTEM TIMER",
            value: backendScanned && latencyRes?.timerResolutionMs != null
              ? `${latencyRes.timerResolutionMs.toFixed(2)} ms`
              : (backendScanned && scan.ready && inputMeta ? inputMeta.timer : "—"),
            sub: backendScanned && latencyRes?.isMeasured
              ? "Measured during sampling"
              : (backendScanned && scan.ready ? "Measured OS Timer Period (Target: 0.50 ms)" : "Not measured"),
          },
          {
            label: isCustom ? "CUSTOM QUEUED" : "ELIGIBLE QUEUED",
            value: backendScanned ? runItems.length : 0,
            tone: "cyan",
          },
              ] as { label: string; value: ReactNode; sub?: string; tone?: string }[]
            )
              .filter((r) => !r.label.endsWith("QUEUED"))
              .map((r) => (
              <div key={r.label}>
                <dt>{r.label}</dt>
                <dd>
                  <span className={r.tone === "cyan" ? "text-cyan" : undefined}>{r.value}</span>
                  {r.sub && <small title={r.sub}>{r.sub}</small>}
                </dd>
              </div>
            ))}
          </dl>
        </Card>
      </OptAside>
      </OptWorkspace>

      <RunModal
        open={run}
        onClose={() => {
          setRun(false);
          scan.refresh();
        }}
        profile="Input Latency"
        progressKey="input-optimizer"
        count={runItems.length}
        items={runItems.map((i) => ({ id: i.id, title: i.name, risk: i.risk, category: i.cat, description: i.desc }))}
        onCompleteRaw={(raw) => {
          const r = raw && typeof raw === "object" ? (raw as Record<string, unknown>) : null;
          const rawOps = Array.isArray(r?.["operations"]) ? (r["operations"] as Array<Record<string, unknown>>) : [];
          if (rawOps.length > 0) {
            const doneIds = new Set(
              rawOps
                .filter((o) => o["verified"] === true || o["isAlreadyOptimized"] === true || o["alreadyOptimized"] === true)
                .map((o) => String(o["id"] ?? o["canonicalId"] ?? "").toLowerCase())
                .filter(Boolean),
            );
            if (doneIds.size > 0) {
              setSel((prev) => {
                const next = new Set(prev);
                for (const id of [...next]) {
                  if (doneIds.has(id.toLowerCase())) next.delete(id);
                }
                return next;
              });
            }
          }
          scan.refresh();
        }}
        onComplete={() => {
          scan.refresh();
        }}
      />

      <Modal
        open={!!detail}
        onClose={() => setDetail(null)}
        title={detail?.name ?? ""}
        sub={
          detail?.done
            ? (detail?.isApplied ? "Read-only catalog entry · Applied and Verified" : "Read-only catalog entry · Already Optimal")
            : detail?.ineligible
              ? "Read-only catalog entry · Not Actionable"
              : "Input optimization entry"
        }
        footer={<Btn onClick={() => setDetail(null)}>Close</Btn>}
      >
        {detail && (() => {
          const curState = detail.currentValue
            ? `${detail.currentValue} (${detail.eligibilityState ?? "VERIFIED"})`
            : detail.done
              ? (detail.isApplied ? "APPLIED AND VERIFIED" : "ALREADY OPTIMAL (Verified)")
              : (scan.ready ? "PENDING" : "Not scanned yet");
          const appNote = detail.reason ?? (
            scan.ready
              ? `Evaluated (${detail.targetValue ? `Target: ${detail.targetValue}` : "Hardware & Kernel Verified"})`
              : "Evaluated by the background service during scan"
          );
          return (
            <div className="space-y-3">
              <KV k="Category" v={detail.cat} />
              <KV k="Risk classification" v={<RiskBadge risk={detail?.risk} />} />
              <KV k="Verification state" v={curState} />
              {detail.targetValue && <KV k="Desired optimal value" v={detail.targetValue} mono />}
              <KV k="Applicability" v={appNote} />
              <KV k="Restart requirement" v="No" />
              <Details>
                <KV k="Canonical operation identifier" v={detail.id} mono />
                <p className="mt-3 text-xs text-muted-foreground">
                  {detail.done || detail.ineligible
                    ? "Read-only inspection view. This operation cannot be executed in its current state."
                    : "Target state and readback verification are resolved dynamically during execution."}
                </p>
              </Details>
            </div>
          );
        })()}
      </Modal>

      <Modal
        open={showDeviceDetails}
        onClose={() => setShowDeviceDetails(false)}
        title="Input Hardware & HID Instance Diagnostics"
        width="max-w-2xl"
      >
        <div className="space-y-4 text-[12.5px]">
          <p className="text-muted-foreground text-[12px]">
            Human-readable device friendly names resolved from Windows SetupAPI and PnP Configuration Manager properties. Full raw HID instance paths and hardware descriptors are provided below for diagnostic inspection.
          </p>
          <div className="max-h-[380px] overflow-y-auto space-y-2 pr-1">
            {deviceList.map((dev, idx) => (
              <div
                key={dev.deviceId || dev.instanceId || idx}
                className="rounded-lg border border-border/60 bg-muted/20 p-3 space-y-1.5"
              >
                <div className="flex items-center justify-between gap-2">
                  <span className="font-semibold text-foreground text-[13px] flex items-center gap-2">
                    {dev.deviceName || "HID-compatible device"}
                    {dev.isTouchpad && <Badge tone="cyan" className="text-[9px]">TOUCHPAD</Badge>}
                    {dev.isInternal && <Badge tone="muted" className="text-[9px]">INTERNAL</Badge>}
                  </span>
                  <div className="flex items-center gap-1.5">
                    <Badge tone={dev.deviceType === "Mouse" ? "success" : dev.deviceType === "Keyboard" ? "cyan" : "muted"} className="text-[9.5px]">
                      {dev.deviceType?.toUpperCase() ?? "HID"}
                    </Badge>
                    <Badge tone="muted" className="text-[9.5px]">
                      {dev.transportType ?? "USB"}
                    </Badge>
                  </div>
                </div>
                <div className="grid grid-cols-2 sm:grid-cols-3 gap-2 text-[11px] text-muted-foreground pt-1">
                  <div>
                    <span className="text-muted-foreground/70">Manufacturer: </span>
                    <span className="text-foreground/90 font-medium">{dev.manufacturer || "Standard"}</span>
                  </div>
                  <div>
                    <span className="text-muted-foreground/70">Hardware ID: </span>
                    <span className="text-foreground/90 font-mono">
                      {dev.vid ? `VID_${dev.vid} PID_${dev.pid}` : "ACPI / Internal"}
                    </span>
                  </div>
                  <div>
                    <span className="text-muted-foreground/70">Class / Service: </span>
                    <span className="text-foreground/90 font-mono">{dev.deviceClass || dev.deviceType}</span>
                  </div>
                  <div>
                    <span className="text-muted-foreground/70">Driver: </span>
                    <span className="text-foreground/90 font-mono">{dev.driverProvider || "Unknown"} ({dev.driverVersion || "?"})</span>
                  </div>
                  <div>
                    <span className="text-muted-foreground/70">HID Usage / Status: </span>
                    <span className="text-foreground/90 font-mono">{dev.hidUsageName || "HID"} · {dev.deviceStatus || "OK"}</span>
                  </div>
                  <div>
                    <span className="text-muted-foreground/70">USB Controller / Rate: </span>
                    <span className="text-foreground/90 font-mono">{dev.usbControllerName || "Unknown"} · {dev.pollingRateStatus || "UNKNOWN"}</span>
                  </div>
                </div>
                {dev.usbPowerPolicySummary && (
                  <div className="text-[10.5px] text-muted-foreground">USB Power: {dev.usbPowerPolicySummary}</div>
                )}
                {dev.rawDevicePath && (
                  <div className="pt-1.5">
                    <div className="text-[10px] text-muted-foreground/70 mb-0.5">Raw HID Instance Path:</div>
                    <code className="block select-all rounded bg-background/80 px-2 py-1 text-[10.5px] font-mono text-muted-foreground break-all border border-border/40">
                      {dev.rawDevicePath}
                    </code>
                  </div>
                )}
              </div>
            ))}
          </div>
          <div className="flex justify-end pt-2">
            <Btn variant="ghost" size="sm" onClick={() => setShowDeviceDetails(false)}>
              Close
            </Btn>
          </div>
        </div>
      </Modal>
    </div>
  );
}

/* ───────── SYSTEM TELEMETRY ───────── */
export function SystemInfoPage() {
  const connected = useIsBackendConnected();
  const telemetry = useSharedTelemetryState({ subscribe: true });
  const [manualReadings, setManualReadings] = useState<ScanReadings | null>(null);
  const [sysInfo, setSysInfo] = useState<Record<string, unknown> | null>(null);
  const [refreshing, setRefreshing] = useState(false);

  const loadTelemetry = async () => {
    if (!hasNativeBackend()) return;
    setRefreshing(true);
    try {
      const [scanReply, infoReply] = await Promise.all([
        sendHostRequest<{ readings?: unknown }>("system:scan", undefined, 25000).catch(() => null),
        sendHostRequest<Record<string, unknown>>("system:info", undefined, 25000).catch(() => null),
      ]);
      if (scanReply) {
        const rawReadings = scanReply.readings !== undefined ? scanReply.readings : scanReply;
        updateSharedScanReadings(
          rawReadings,
          rawReadings && typeof rawReadings === "object" ? (rawReadings as Record<string, unknown>)["sensors"] : undefined,
          (scanReply as Record<string, unknown>)["timestampUtc"],
        );
        const parsed = parseReadings(rawReadings);
        if (parsed) setManualReadings(parsed);
      }
      if (infoReply) setSysInfo(infoReply);
    } finally {
      setRefreshing(false);
    }
  };

  useEffect(() => {
    const isConn = isBackendConnected() || hasNativeBackend() || isDesktopApp();
    if (isConn) {
      void loadTelemetry();
    }
  }, [connected]);

  const readings =
    (isLiveFresh(telemetry.lastAt, telemetry.now)
      ? (telemetry.effectiveScanResult?.readings ?? telemetry.scanResult?.readings)
      : telemetry.scanResult?.readings) ?? manualReadings;

  const hwRec = (sysInfo?.["hardware"] && typeof sysInfo["hardware"] === "object" ? sysInfo["hardware"] : sysInfo) as Record<string, unknown> | null;
  const gpusArr = Array.isArray(sysInfo?.["gpus"]) ? (sysInfo["gpus"] as Array<Record<string, unknown>>) : [];
  const primaryGpu = gpusArr[0] ?? {};
  const strOr = (v: unknown, fb = "Unavailable") => (typeof v === "string" && v.trim() ? v : fb);
  const ramInstalled = typeof hwRec?.["ramInstalledGb"] === "number" ? (hwRec["ramInstalledGb"] as number) : null;
  const ramReserved = typeof hwRec?.["ramReservedGb"] === "number" ? (hwRec["ramReservedGb"] as number) : null;
  const ramTotal = readings?.ram.totalGb ?? (typeof hwRec?.["ramUsableGb"] === "number" ? (hwRec["ramUsableGb"] as number) : null);
  const ramSubDetail =
    readings?.ram.usedGb != null && ramTotal != null
      ? `${readings.ram.usedGb.toFixed(1)} GB used (${Math.round((readings.ram.usedGb / ramTotal) * 100)}%)${ramReserved != null && ramReserved >= 0.2 ? ` · ${ramReserved.toFixed(1)} GB hw reserved` : ""}`
      : "Awaiting hardware scan";

  return (
    <div className="space-y-4">
      <PageHeader
        title="System Telemetry"
        badges={<Badge tone="cyan">HARDWARE & DIAGNOSTICS</Badge>}
        sub="Live hardware inventory, performance telemetry, and system health diagnostics."
        actions={<Btn loading={refreshing} onClick={() => void loadTelemetry()}>Refresh</Btn>}
      />
      <div className="eo-telemetry-pair-wrap">
        <div className="eo-telemetry-pair">
          <HealthCheck />
          <TelemetryConsole />
        </div>
      </div>
      <Card>
        <SectionTitle
          title="SYSTEM HARDWARE"
          sub={readings ? "Windows hardware inventory" : "Waiting for hardware data"}
        />
        <div className="grid grid-cols-3 gap-x-3.5">
          {[
            [
              "PROCESSOR (CPU)",
              readings?.cpu.model ?? strOr(hwRec?.["cpuName"], "Data unavailable"),
              readings?.cpu.cores && readings?.cpu.threads
                ? `${readings.cpu.cores} cores${readings.cpu.pCores && readings.cpu.eCores ? ` (${readings.cpu.pCores}P+${readings.cpu.eCores}E)` : ""} / ${readings.cpu.threads} threads${readings.cpu.loadPct != null ? ` · ${Math.round(readings.cpu.loadPct)}% load` : ""}`
                : "Awaiting hardware scan",
            ],
            [
              "GRAPHICS (GPU)",
              readings?.gpu.model ?? strOr(primaryGpu["Description"] ?? primaryGpu["description"] ?? primaryGpu["Name"] ?? primaryGpu["name"] ?? hwRec?.["gpuName"], "Data unavailable"),
              readings?.gpu.vramTotalGb != null
                ? `${readings.gpu.vramTotalGb.toFixed(1)} GB VRAM${readings.gpu.vramUsedGb != null ? ` (${readings.gpu.vramUsedGb.toFixed(1)} GB used)` : ""}${readings.gpu.tempC != null ? ` · ${readings.gpu.tempC.toFixed(0)}°C` : ""}`
                : strOr(hwRec?.["gpuDriverVersion"], "Awaiting hardware scan"),
            ],
            [
              "SYSTEM MEMORY",
              ramInstalled != null && ramTotal != null && Math.abs(ramInstalled - ramTotal) >= 0.3
                ? `${ramInstalled.toFixed(1)} GB Installed (${ramTotal.toFixed(1)} GB Usable)`
                : ramTotal != null
                  ? `${ramTotal.toFixed(1)} GB RAM`
                  : "Data unavailable",
              ramSubDetail,
            ],
            [
              "PRIMARY STORAGE",
              readings?.storage.model ?? strOr(hwRec?.["storageModel"], "Data unavailable"),
              readings?.storage.usedGb != null && readings?.storage.totalGb != null
                ? `${Math.max(0, readings.storage.totalGb - readings.storage.usedGb).toFixed(0)} GB free of ${readings.storage.totalGb.toFixed(0)} GB`
                : "Awaiting hardware scan",
            ],
            [
              "WINDOWS OS",
              strOr(hwRec?.["osName"] ?? hwRec?.["osVersion"], "Not detected"),
              hwRec?.["osBuild"] ? `Build ${String(hwRec["osBuild"])}` : "Awaiting hardware scan",
            ],
            [
              "POWER & CHASSIS",
              strOr(hwRec?.["powerPlan"], "Unavailable"),
              strOr(hwRec?.["powerSource"], readings ? "Windows host online" : "Awaiting hardware scan"),
            ],
          ].map(([a, b, c]) => (
            <div key={a} className="min-w-0 border-b border-border py-3">
              <Label className="text-cyan">{a}</Label>
              <div className="mt-2 text-sm font-bold">{b}</div>
              <div className="text-[11.5px] text-muted-foreground">{c}</div>
            </div>
          ))}
        </div>
        <Details inline title="Technical inventory" hint="Architecture, firmware and connectivity">
          <Cols cols="minmax(0, 1fr) minmax(0, 1fr)" gap={14}>
            <div>
              <Label className="mb-2 text-cyan">PROCESSOR (CPU) ARCHITECTURE</Label>
              <KV
                k="Physical Cores / Threads:"
                v={
                  readings?.cpu.cores != null
                    ? `${readings.cpu.cores}${readings.cpu.pCores && readings.cpu.eCores ? ` (${readings.cpu.pCores} P + ${readings.cpu.eCores} E)` : ""} / ${readings.cpu.threads ?? readings.cpu.cores}`
                    : "Unavailable"
                }
              />
              <KV
                k="Base / Max Frequency:"
                v={strOr(hwRec?.["cpuFrequency"] ?? hwRec?.["cpuMaxClock"])}
              />
              <KV k="Level 3 (L3) Cache:" v={strOr(hwRec?.["l3CacheMb"] ? `${String(hwRec["l3CacheMb"])} MB` : hwRec?.["cpuL3Cache"])} />
              <KV
                k="Virtualization (VT-x / AMD-V):"
                v={hwRec?.["virtualizationEnabled"] === true ? "Enabled" : hwRec?.["virtualizationEnabled"] === false ? "Disabled" : "Not detected"}
              />
            </div>
            <div>
              <Label className="mb-2 text-cyan">SYSTEM MEMORY (RAM)</Label>
              <Bar
                value={
                  readings?.ram.usedGb != null && readings?.ram.totalGb
                    ? Math.round((readings.ram.usedGb / readings.ram.totalGb) * 100)
                    : 0
                }
                className="mb-2"
              />
              <KV
                k="Memory Speed & Type:"
                v={readings?.ram.spec ?? strOr(hwRec?.["ramSpec"])}
              />
              <KV k="Channel Mode:" v={strOr(hwRec?.["ramChannels"])} />
              <KV
                k="Available Free RAM:"
                v={
                  readings?.ram.usedGb != null && readings?.ram.totalGb != null
                    ? `${Math.max(0, readings.ram.totalGb - readings.ram.usedGb).toFixed(1)} GB`
                    : "Unavailable"
                }
              />
              <KV k="Virtual Memory Headroom:" v={strOr(hwRec?.["virtualMemoryAvailable"])} />
            </div>
            <div>
              <Label className="mb-2 text-cyan">MOTHERBOARD & FIRMWARE</Label>
              <KV k="Manufacturer & Model:" v={strOr(hwRec?.["motherboard"] ?? hwRec?.["baseBoard"], "Not detected")} />
              <KV k="BIOS Version & Vendor:" v={strOr(hwRec?.["biosVersion"])} />
              <KV k="Firmware Architecture:" v={strOr(hwRec?.["firmwareType"])} />
              <KV k="TPM Hardware Security:" v={hwRec?.["tpmStatus"] ? String(hwRec["tpmStatus"]) : "Unavailable"} />
            </div>
            <div>
              <Label className="mb-2 text-cyan">SECURITY & SYSTEM INTEGRITY</Label>
              <KV k="UEFI Secure Boot:" v={hwRec?.["secureBoot"] === true ? "Enabled" : hwRec?.["secureBoot"] === false ? "Disabled" : "Not detected"} />
              <KV k="TPM 2.0 Cryptography:" v={hwRec?.["tpmEnabled"] === true ? "Enabled" : hwRec?.["tpmEnabled"] === false ? "Disabled" : "Not detected"} />
              <KV k="Microsoft Defender:" v={hwRec?.["defenderEnabled"] === true ? "Active" : hwRec?.["defenderEnabled"] === false ? "Disabled" : "Not detected"} />
              <KV k="Core Isolation (HVCI):" v={hwRec?.["hvciEnabled"] === true ? "Enabled" : hwRec?.["hvciEnabled"] === false ? "Disabled" : "Not detected"} />
            </div>
            <div>
              <Label className="mb-2 text-cyan">POWER & CHASSIS</Label>
              <KV k="Power Source:" v={strOr(hwRec?.["powerSource"])} />
              <KV
                k="Battery Charge & Health:"
                v={strOr(hwRec?.["batteryHealth"], "Desktop / No Battery")}
              />
              <KV k="Active Power Plan:" v={strOr(hwRec?.["powerPlan"])} />
            </div>
            <div>
              <Label className="mb-2 text-cyan">NETWORK & CONNECTIVITY</Label>
              <KV k="Active Interface:" v={strOr(hwRec?.["networkAdapter"], "Not detected")} />
              <KV k="Connection Type / Speed:" v={strOr(hwRec?.["networkSpeed"])} />
              <KV k="IPv4 Address:" v={strOr(hwRec?.["ipv4Address"])} />
            </div>
          </Cols>
        </Details>
      </Card>
    </div>
  );
}

/* ───────── REGISTRY INTELLIGENCE ───────── */
type RegistryTweakRow = {
  id: string;
  name: string;
  description?: string | undefined;
  cat: string;
  risk: Risk;
  state: "OPTIMIZED" | "NOT APPLICABLE" | "PENDING";
  eligibilityState: string;
  isApplied: boolean;
  target?: string | undefined;
  valueType?: string | undefined;
  currentValue?: string | undefined;
  targetValue?: string | undefined;
  reason?: string | undefined;
};

type RegistryBackendCounts = {
  totalCatalogCount: number;
  eligibleCount: number;
  alreadyOptimizedCount: number;
  ineligibleCount: number;
  optimizedCount: number;
};

export function RegistryTweakPage() {
  const connected = useIsBackendConnected();
  const [backendList, setBackendList] = useState<RegistryTweakRow[] | null>(null);
  const [backendCounts, setBackendCounts] = useState<RegistryBackendCounts | null>(null);
  const [lastRunVerifiedCount, setLastRunVerifiedCount] = useState<number>(0);
  const scanGenRef = useRef(0);

  const list = backendList ?? [];

  const regItems = useMemo(
    () =>
      list.map((i) => ({
        id: i.id,
        risk: i?.risk || "LOW",
        done: i.state === "OPTIMIZED",
        unsupported: i.state === "NOT APPLICABLE",
        recommended: true,
      })),
    [list],
  );
  const reg = useModedSelection("registry-tweak", regItems);
  const { sel } = reg;
  const regCustom = reg.mode === "CUSTOM";

  const scan = usePageScan("registry-tweak", async () => {
    const currentGen = ++scanGenRef.current;
    if (!hasNativeBackend()) {
      throw new Error("ERROR OPTIMIZER background service disconnected.");
    }
    try {
      const res = (await sendHostRequest("registry:tweaks-scan", undefined, 25000)) as {
        totalCatalogCount?: number;
        eligibleCount?: number;
        alreadyOptimizedCount?: number;
        ineligibleCount?: number;
        optimizedCount?: number;
        items?: Array<{
          id?: string;
          name?: string;
          description?: string;
          category?: string;
          risk?: string;
          state?: string;
          eligibilityState?: string;
          isApplied?: boolean;
          isApplicable?: boolean;
          target?: string;
          valueType?: string;
          currentValue?: string;
          targetValue?: string;
          reason?: string;
        }>;
        excludedItems?: Array<{
          id?: string;
          name?: string;
          description?: string;
          category?: string;
          risk?: string;
          state?: string;
          eligibilityState?: string;
          isApplied?: boolean;
          isApplicable?: boolean;
          target?: string;
          valueType?: string;
          currentValue?: string;
          targetValue?: string;
          reason?: string;
        }>;
      };
      if (currentGen !== scanGenRef.current) return;
      const norm = normalizeOptimizationCatalog(res, "registry-intelligence");
      const loaded: RegistryTweakRow[] = [];

      for (const ni of norm.items) {
        const st: "OPTIMIZED" | "NOT APPLICABLE" | "PENDING" = ni.isEligible
          ? "PENDING"
          : ni.done
            ? "OPTIMIZED"
            : "NOT APPLICABLE";
        loaded.push({
          id: ni.id,
          name: ni.name,
          description: ni.description || undefined,
          cat: ni.category,
          risk: ni.risk as Risk,
          state: st,
          eligibilityState: ni.eligibilityState,
          isApplied: ni.isApplied,
          target: ni.target,
          valueType: ni.valueType,
          currentValue: ni.currentState,
          targetValue: ni.targetValue,
          reason: ni.reason ?? ni.applicabilityReason,
        });
      }

      const eligibleN = typeof res?.eligibleCount === "number" ? res.eligibleCount : norm.eligibleItems.length;
      const alreadyOptN = typeof res?.alreadyOptimizedCount === "number" ? res.alreadyOptimizedCount : norm.alreadyOptimizedItems.length;
      const ineligibleN = typeof res?.ineligibleCount === "number" ? res.ineligibleCount : norm.ineligibleItems.length;
      const totalN = typeof res?.totalCatalogCount === "number" ? res.totalCatalogCount : loaded.length;
      const appliedN = typeof res?.optimizedCount === "number" ? res.optimizedCount : loaded.filter((i) => i.isApplied).length;

      if (currentGen === scanGenRef.current) {
        setBackendList(loaded);
        setLastRunVerifiedCount(0);
        setBackendCounts({
          totalCatalogCount: totalN,
          eligibleCount: eligibleN,
          alreadyOptimizedCount: alreadyOptN,
          ineligibleCount: ineligibleN,
          optimizedCount: appliedN,
        });
        if (reg.mode !== "CUSTOM") {
          const eligibleIds = loaded.filter((i) => i.state === "PENDING").map((i) => i.id);
          reg.setSel(new Set(eligibleIds));
        } else {
          const eligibleIdSet = new Set(loaded.filter((i) => i.state === "PENDING").map((i) => i.id));
          reg.setSel((currentSel) => new Set([...currentSel].filter((id) => eligibleIdSet.has(id))));
        }
      }
    } catch (err) {
      if (currentGen === scanGenRef.current) {
        setBackendList(null);
        setBackendCounts(null);
        throw err;
      }
    }
  });

  const handleRefresh = useCallback(() => {
    scanGenRef.current += 1;
    setBackendList(null);
    setBackendCounts(null);
    reg.setSel(new Set());
    scan.refresh();
  }, [scan, reg]);
  const [cat, setCat] = useState("ALL");
  const [viewMode, setViewMode] = useState("ACTIONABLE");
  const [regQuery, setRegQuery] = useState("");
  const [detail, setDetail] = useState<RegistryTweakRow | null>(null);
  const [run, setRun] = useState(false);

  const categoryOptions = useMemo(() => {
    const dynamicCats = Array.from(new Set(list.map((i) => i.cat).filter(Boolean))).sort();
    return ["ALL", ...dynamicCats];
  }, [list]);

  useEffect(() => {
    if (cat !== "ALL" && !categoryOptions.includes(cat)) {
      setCat("ALL");
    }
  }, [cat, categoryOptions]);

  const pendingList = list.filter((i) => i.state === "PENDING");
  const optimizedList = list.filter((i) => i.state === "OPTIMIZED");
  const naList = list.filter((i) => i.state === "NOT APPLICABLE");

  const inView = (i: RegistryTweakRow) => (cat === "ALL" || i.cat === cat) && matchesOptQuery([i.name, i.id, i.target, i.reason], regQuery);
  const visPending = pendingList.filter(inView);
  const visOptimized = optimizedList.filter(inView);
  const visNA = naList.filter(inView);
  const normViewMode = normalizeFilterScope(viewMode);
  const visActive =
    normViewMode === "OPTIMIZED"
      ? visOptimized
      : normViewMode === "INELIGIBLE"
        ? visNA
        : normViewMode === "ALL"
          ? [...visPending, ...visOptimized, ...visNA]
          : visPending;

  const summaryTotal = backendCounts?.totalCatalogCount ?? list.length;
  const summaryEligible = backendCounts?.eligibleCount ?? pendingList.length;
  const summaryAlreadyOpt = backendCounts?.alreadyOptimizedCount ?? optimizedList.length;
  const summaryIneligible = backendCounts?.ineligibleCount ?? naList.length;
  const summaryOptimized = Math.max(backendCounts?.optimizedCount ?? 0, lastRunVerifiedCount);
  const applicableN = summaryEligible + summaryAlreadyOpt;

  const eligibleList = pendingList.filter((i) => sel.has(i.id));

  return (
    <div className="eo-registry-intelligence space-y-3">
      <PageHeader
        title="Registry Intelligence"
        sub="Unique registry optimizations not managed by any other engine."
        scan={{ ...scan, refresh: handleRefresh }}
      />

      <OptWorkspace>
      <OptMain>
      <Card className="eo-opt-panel eo-opt-main">
        <SectionTitle
          title="Registry targets"
          badge={backendList ? <span className="eo-opt-count tabular-nums">{visActive.length}</span> : undefined}
          sub={regCustom ? "Custom selection · only selected eligible tweaks are applied." : "Evaluated against your live system registry and hardware by the background service."}
        />
        <OptToolbar
          search={<OptSearch label="Search registry targets" value={regQuery} onChange={setRegQuery} />}
          filters={
            <>
              <div className="eo-opt-filter eo-opt-filter-sm">
                <PremiumSelect
                  label="Registry Category"
                  value={cat}
                  onChange={setCat}
                  options={categoryOptions.map((c) => ({
                    value: c,
                    label: c === "ALL" ? "All categories" : c,
                  }))}
                />
              </div>
              <div className="eo-opt-filter">
                <CatalogFilterDropdown
                  value={viewMode}
                  onChange={setViewMode}
                  counts={{
                    actionable: pendingList.length,
                    optimized: optimizedList.length,
                    ineligible: naList.length,
                    all: list.length,
                  }}
                />
              </div>
            </>
          }
        />
        <OptActionBar
          selection={
            <SelectionBar
              count={backendList ? sel.size : 0}
              total={backendList ? reg.eligibleCount : 0}
              moded={reg}
              title="Registry Intelligence"
            />
          }
          summary={
            backendList && pendingList.length === 0 ? (
              list.length === 0 ? (
                <span className="text-muted-foreground">No unique Registry Intelligence optimizations discovered.</span>
              ) : (
                <span className="font-medium text-success">
                  {naList.length > 0 ? "No eligible registry optimizations require changes." : "Everything is already optimized. No changes are necessary."}
                </span>
              )
            ) : (
              <>
                Verified registry path, value type, backup & readback before reporting success
              </>
            )
          }
          action={
            <Btn
              variant="primary"
              disabled={!backendList || scan.scanning || !sel.size || pendingList.length === 0}
              disabledReason={whyDisabled(
                [!backendList, "Waiting for the desktop service to report registry tweaks"],
                [scan.scanning, "Scan in progress — wait for it to finish"],
                [pendingList.length === 0, "No eligible optimizations require changes"],
                [!sel.size, "Select at least one eligible tweak to apply"],
              )}
              onClick={() => setRun(true)}
            >
              {runLabel("Registry")}
            </Btn>
          }
        />
        {!backendList ? (
          <OptEmptyState kind={scan.scanning ? "scanning" : "waiting"}>
            {scan.scanning ? "Evaluating unique registry states and system compatibility…" : "Awaiting registry scan from background service."}
          </OptEmptyState>
        ) : visActive.length === 0 ? (
          <OptEmptyState kind={normViewMode === "ACTIONABLE" && pendingList.length === 0 && optimizedList.length > 0 && naList.length === 0 ? "optimal" : "empty"}>
            {normViewMode === "ACTIONABLE" && pendingList.length === 0
              ? list.length === 0
                ? "No unique Registry Intelligence optimizations are available on this system."
                : optimizedList.length > 0 && naList.length === 0
                  ? `Everything is already optimized. No changes are necessary. (${optimizedList.length} verified optimal in Optimized view)`
                  : `No eligible Registry Intelligence optimizations are actionable on this machine.${optimizedList.length > 0 ? ` (${optimizedList.length} already optimal)` : ""}${naList.length > 0 ? ` (${naList.length} restricted/ineligible)` : ""}`
              : "No registry optimizations match your active filter."}
          </OptEmptyState>
        ) : (
          <OptGroupedList
            label="Registry targets"
            items={visActive}
            groupOf={(i) => (cat === "ALL" ? i.cat : undefined)}
            render={(i) => (
              <OptItem
                key={i.id}
                name={i.name}
                purpose={i.reason}
                risk={i.risk}
                state={optItemState({
                  done: i.state === "OPTIMIZED",
                  ineligible: i.state === "NOT APPLICABLE",
                  isApplied: i.isApplied,
                  eligibilityState: i.eligibilityState,
                })}
                selected={sel.has(i.id)}
                onToggle={() => reg.toggle(i.id)}
                onDetails={() => setDetail(i)}
              />
            )}
          />
        )}
      </Card>
      </OptMain>

      <OptAside>
        <OptCatalogSummary
          status={
            !connected
              ? { tone: "muted", label: "DISCONNECTED" }
              : scan.scanning
                ? { tone: "warn", label: "SCANNING", active: true }
                : !backendList
                  ? { tone: "muted", label: "AWAITING SCAN" }
                  : summaryEligible === 0
                    ? { tone: "pos", label: "OPTIMAL" }
                    : { tone: "info", label: `${summaryEligible} ELIGIBLE` }
          }
          total={{
            label: "Catalog Items",
            value: backendList ? summaryTotal : "—",
            meta: backendList && scan.ready
              ? `${Math.round((summaryAlreadyOpt / Math.max(1, applicableN)) * 100)}% optimal${summaryOptimized > 0 ? ` · ${summaryOptimized} applied by EO` : ""}`
              : undefined,
          }}
          counts={[
            { label: "Eligible", value: backendList ? summaryEligible : "—", tone: "cyan" },
            { label: regCustom ? "Custom Selected" : "Selected", value: backendList ? sel.size : "—" },
            { label: "Optimized", value: backendList && scan.ready ? summaryAlreadyOpt : "—", tone: "success" },
            { label: "Ineligible", value: backendList && scan.ready ? summaryIneligible : "—" },
          ]}
          risk={
            backendList
              ? {
                  safe: pendingList.filter((i) => i.risk === "SAFE" || i.risk === "LOW").length,
                  medium: pendingList.filter((i) => i.risk === "MEDIUM").length,
                  high: pendingList.filter((i) => i.risk === "HIGH").length,
                  label: "Eligible risk",
                }
              : undefined
          }
        />
      </OptAside>
      </OptWorkspace>

      <Modal
        open={!!detail}
        onClose={() => setDetail(null)}
        title="Optimization transparency details"
        sub={detail?.name}
        footer={<Btn onClick={() => setDetail(null)}>Close</Btn>}
      >
        {detail && (
          <div className="space-y-3">
            <KV k="Purpose & Description:" v={detail.description || detail.name} />
            <KV k="Eligibility Status:" v={detail.reason || detail.eligibilityState} />
            <KV k="Risk:" v={<RiskBadge risk={detail?.risk || "LOW"} />} />
            <Details title="TECHNICAL REGISTRY LOCATION">
              <p className="font-mono text-[11px] text-muted-foreground break-all">
                Optimization ID: {detail.id}
                {detail.target ? (
                  <>
                    <br />
                    Registry Path: {detail.target}
                  </>
                ) : null}
                {detail.valueType ? (
                  <>
                    <br />
                    Value Type: {detail.valueType}
                  </>
                ) : null}
              </p>
            </Details>
            <Cols cols="minmax(0, 1fr) minmax(0, 1fr)" gap={14} className="items-stretch">
              <div className="rounded-lg border border-border bg-window p-3">
                <Label>Current Value</Label>
                <div className="mt-1 font-mono text-xs text-muted-foreground break-all">
                  {detail.currentValue || "Not reported"}
                </div>
              </div>
              <div className="rounded-lg border border-success/30 bg-window p-3">
                <Label className="text-success">Target Value</Label>
                <div className="mt-1 font-mono text-xs break-all">
                  {detail.targetValue || "Optimized"}
                </div>
              </div>
            </Cols>
          </div>
        )}
      </Modal>
      <RunModal
        open={run}
        onClose={() => {
          setRun(false);
          scan.refresh();
        }}
        profile="Registry Intelligence"
        progressKey="registry-intelligence"
        count={eligibleList.length}
        items={eligibleList.filter(Boolean).map((i) => ({ id: i.id, title: i.name, risk: i?.risk || "LOW" }))}
        onComplete={(summary) => {
          if (summary && typeof summary.realChanges === "number" && summary.realChanges > 0) {
            setLastRunVerifiedCount((prev) => prev + summary.realChanges);
          }
          scan.refresh();
        }}
      />
    </div>
  );
}

/* ───────── REGISTRY VALUES (overview host: RAM | GPU) ───────── */
export function RegistryValuesPage() {
  const navigate = useNavigate();
  const connected = useIsBackendConnected();
  const [results, setResults] = useState<{ ram: RegistryScanResult; gpu: RegistryScanResult } | null>(null);
  const connectionVersion = useRef(0);
  useEffect(() => {
    connectionVersion.current++;
    setResults(null);
  }, [connected]);
  const scan = usePageScan("registry-values", async () => {
    setResults(null);
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    const version = connectionVersion.current;
    const [ramRes, gpuRes] = await Promise.all([
      sendHostRequest<unknown>("registry:ram-scan", undefined, 25000),
      sendHostRequest<unknown>("registry:gpu-scan", undefined, 25000),
    ]);
    const next = { ram: parseRegistryScan(ramRes), gpu: parseRegistryScan(gpuRes) };
    if (version === connectionVersion.current && hasNativeBackend()) setResults(next);
  });
  const ram = currentRegistryScan(connected, scan.phase, results?.ram ?? null);
  const gpu = currentRegistryScan(connected, scan.phase, results?.gpu ?? null);
  const scanned = ram !== null && gpu !== null;
  const status = {
    tone: !connected ? "muted" as const : scan.phase === "error" ? "neg" as const : scan.scanning ? "warn" as const : scanned ? "pos" as const : "muted" as const,
    label: registryScanLabel(connected, scan.phase, scanned),
  };
  const families = [
    {
      key: "ram",
      title: "RAM Registry Values",
      description: "Memory management and service host configuration.",
      page: "registry-values-ram",
      summary: ram?.counts,
      icon: MemoryStick,
    },
    {
      key: "gpu",
      title: "GPU Registry Values",
      description: "Hardware-aware graphics scheduling and GPU configuration.",
      page: "gpu-registry-values",
      summary: gpu?.counts,
      icon: Cpu,
    },
  ];

  return (
    <div className="eo-registry-values space-y-3">
      <PageHeader
        title="Registry Values"
        sub="Hardware-aware RAM and GPU registry configuration."
        badges={<StatusIndicator tone={connected ? "pos" : "muted"} size="sm">Backend: {connected ? "Connected" : "Disconnected"}</StatusIndicator>}
        scan={{ ...scan, phase: !connected || (scan.phase === "done" && !scanned) ? "idle" : scan.phase, ready: scanned, scanning: connected && scan.scanning }}
      />
      <StatTiles
        items={[
          { label: "Total registry values", value: combinedRegistryCount(ram?.counts.total, gpu?.counts.total) },
          { label: "Applicable values", value: combinedRegistryCount(ram?.counts.applicable, gpu?.counts.applicable), tone: "cyan" },
          { label: "Hardware-gated values", value: combinedRegistryCount(ram?.counts.hardwareGated, gpu?.counts.hardwareGated) },
          { label: "Restart required", value: combinedRegistryCount(ram?.counts.restart, gpu?.counts.restart), tone: "warning" },
        ]}
      />
      <div className="eo-rv-families">
        {families.map((family) => (
          <Card key={family.key} className="eo-rv-family">
            <div className="eo-rv-family-head">
              <family.icon aria-hidden="true" className="h-5 w-5 shrink-0 text-cyan" />
              <h2 className="eo-card-heading text-foreground">{family.title}</h2>
              <StatusIndicator
                tone={status.tone}
                size="sm"
                active={connected && scan.scanning}
              >
                {status.label}
              </StatusIndicator>
            </div>
            <p className="eo-rv-description">{family.description}</p>
            <div className="eo-rv-family-foot">
              <span className="text-muted-foreground">
                {scanned ? (
                  <>
                    <strong className="font-semibold tabular-nums text-cyan">{family.summary?.applicable ?? "—"}</strong> applicable values
                  </>
                ) : (
                  scan.phase === "error" && connected ? "Scan failed" : "Awaiting system scan"
                )}
              </span>
              <Btn
                size="sm"
                variant="secondary"
                label={`Open ${family.title} full page`}
                onClick={() => navigate({ to: "/$page", params: { page: family.page } })}
              >
                Full Page <ArrowUpRight aria-hidden="true" className="h-3.5 w-3.5" />
              </Btn>
            </div>
          </Card>
        ))}
      </div>
    </div>
  );
}

function parseBackendRamTierOptions(
  raw: Record<string, unknown> | undefined,
  eligibleTierGb: number | null,
  unavailableReason: string,
): RamTierEligibilityOption[] {
  const rawList = raw?.["ramTierOptions"] ?? raw?.["RamTierOptions"];
  if (Array.isArray(rawList) && rawList.length > 0) {
    const parsed: RamTierEligibilityOption[] = [];
    for (const entry of rawList) {
      if (!entry || typeof entry !== "object") continue;
      const o = entry as Record<string, unknown>;
      const tierGb = typeof o["tierGb"] === "number" ? o["tierGb"] : typeof o["TierGb"] === "number" ? o["TierGb"] : null;
      if (!tierGb) continue;
      const isEligible = Boolean(o["isEligible"] ?? o["IsEligible"]);
      const thresholdKb = typeof o["thresholdKb"] === "number"
        ? o["thresholdKb"]
        : typeof o["ThresholdKb"] === "number"
          ? o["ThresholdKb"]
          : (RAM_TIER_KB_MAP[tierGb] ?? tierGb * 1024 * 1024);
      const hexValue = typeof o["hexValue"] === "string"
        ? o["hexValue"]
        : typeof o["HexValue"] === "string"
          ? o["HexValue"]
          : `0x${(thresholdKb >>> 0).toString(16).toUpperCase().padStart(8, "0")}`;
      const label = typeof o["label"] === "string" ? o["label"] : typeof o["Label"] === "string" ? o["Label"] : `${tierGb} GB`;
      const reason = typeof o["reason"] === "string" ? o["reason"] : typeof o["Reason"] === "string" ? o["Reason"] : "";
      parsed.push({
        tierGb,
        label,
        thresholdKb,
        hexValue,
        isEligible,
        eligibilityState: isEligible ? "ELIGIBLE" : "INELIGIBLE",
        reason: reason || (isEligible ? `ELIGIBLE — Matches detected ${tierGb} GB physical RAM.` : "INELIGIBLE"),
      });
    }
    if (parsed.length > 0) return parsed;
  }
  return buildRamTierOptions(eligibleTierGb, unavailableReason);
}

export function RegistryValuesRamPage() {
  const ramFlow = useOptimizationFlow();
  const navigate = useNavigate();
  const connected = useIsBackendConnected();
  const ramConn = useFeatureConnection("ramRegistry");
  const providerReady = connected && ramConn.available;
  const [ram, setRam] = useState<number | null>(null);
  const [detectedRamGb, setDetectedRamGb] = useState<number | null>(null);
  const [eligibleTierGb, setEligibleTierGb] = useState<number | null>(null);
  const [hardwareAvailable, setHardwareAvailable] = useState<boolean>(false);
  const [hardwareReason, setHardwareReason] = useState<string>("Awaiting system scan");
  const [tierOptions, setTierOptions] = useState<RamTierEligibilityOption[]>(() => buildRamTierOptions(null));
  const [selectionRejection, setSelectionRejection] = useState<string | null>(null);
  const [open, setOpen] = useState(false);
  const [restartOpen, setRestartOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [reconnecting, setReconnecting] = useState(false);
  const [readbackDisplay, setReadbackDisplay] = useState<string | null>(null);
  const [svchostCount, setSvchostCount] = useState<string>("—");
  const [svchostMem, setSvchostMem] = useState<string>("—");
  const kb = ram !== null ? (RAM_TIER_KB_MAP[ram] ?? ram * 1024 * 1024) : null;

  const [ramResult, setRamResult] = useState<RegistryScanResult | null>(null);
  const ramConnectionVersion = useRef(0);
  const clearRamState = useCallback(() => {
    setRamResult(null);
    setReadbackDisplay(null);
    setDetectedRamGb(null);
    setEligibleTierGb(null);
    setHardwareAvailable(false);
    setRam(null);
    setSelectionRejection(null);
    setTierOptions(buildRamTierOptions(null));
    setSvchostCount("—");
    setSvchostMem("—");
  }, []);

  useEffect(() => {
    ramConnectionVersion.current++;
    clearRamState();
    if (!connected) {
      setHardwareReason("Backend disconnected.");
    } else if (!ramConn.available) {
      setHardwareReason(ramConn.reason || "HARDWARE DETECTION UNAVAILABLE");
    } else {
      setHardwareReason("Awaiting system scan");
    }
  }, [connected, ramConn.available, ramConn.reason, clearRamState]);

  const loadRamReg = async () => {
    clearRamState();
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    if (!ramConn.available) throw new Error(ramConn.reason || "HARDWARE DETECTION UNAVAILABLE");
    const version = ramConnectionVersion.current;
    const result = parseRegistryScan(await sendHostRequest<unknown>("registry:ram-scan", undefined, 20000));
    if (!hasNativeBackend() || version !== ramConnectionVersion.current) return;
    const entry = result.items.find((item) => item.id === "val.svchost.split_threshold");
    if (!entry) throw new Error("RAM registry scan did not return the Service Host threshold entry.");
    const raw = entry.raw;
    setReadbackDisplay(entry.current ?? null);
    const svcCount = raw?.["svchostCount"] ?? raw?.["SvchostCount"];
    const svcMem = raw?.["svchostMemoryMb"] ?? raw?.["SvchostMemoryMb"];
    const detRam = raw?.["detectedInstalledRamGb"] ?? raw?.["DetectedInstalledRamGb"];
    const rawEligTier = raw?.["eligibleRamTierGb"] ?? raw?.["EligibleRamTierGb"] ?? raw?.["recommendedRamTierGb"] ?? raw?.["RecommendedRamTierGb"];
    const rawHwAvail = raw?.["hardwareDetectionAvailable"] ?? raw?.["HardwareDetectionAvailable"];
    const rawHwStatus = raw?.["hardwareDetectionStatus"] ?? raw?.["HardwareDetectionStatus"];
    const whyApp = (raw?.["whyApplicable"] ?? raw?.["WhyApplicable"] ?? raw?.["statusMessage"] ?? raw?.["StatusMessage"]) as string | undefined;

    if (typeof svcCount === "number" && svcCount > 0) setSvchostCount(String(svcCount));
    if (typeof svcMem === "number" && svcMem > 0) setSvchostMem(`${svcMem.toFixed ? svcMem.toFixed(1) : svcMem} MB`);

    const detNum = typeof detRam === "number" && detRam > 0 ? detRam : null;
    const derivedTier =
      typeof rawEligTier === "number" && rawEligTier > 0
        ? resolveEligibleRamTier(rawEligTier)
        : resolveEligibleRamTier(detNum);
    const hwOk = rawHwAvail === false
      ? false
      : rawHwStatus === "HARDWARE DETECTION UNAVAILABLE"
        ? false
        : derivedTier !== null && detNum !== null;

    if (!hwOk || derivedTier === null) {
      const unavailMsg = whyApp && whyApp.length > 0 ? whyApp : "HARDWARE DETECTION UNAVAILABLE — Installed physical RAM could not be verified.";
      setDetectedRamGb(null);
      setEligibleTierGb(null);
      setHardwareAvailable(false);
      setHardwareReason(unavailMsg);
      setRam(null);
      setTierOptions(parseBackendRamTierOptions(raw, null, unavailMsg));
      setRamResult(result);
      return;
    }

    setDetectedRamGb(detNum);
    setEligibleTierGb(derivedTier);
    setHardwareAvailable(true);
    setHardwareReason(`Matches detected ${derivedTier} GB installed physical RAM.`);
    setRam(derivedTier);
    setSelectionRejection(null);
    setTierOptions(parseBackendRamTierOptions(raw, derivedTier, ""));
    setRamResult(result);
  };
  const scan = usePageScan("registry-values-ram", loadRamReg);
  const currentRam = currentRegistryScan(providerReady, scan.phase, ramResult);
  const ramEntry = currentRam?.items.find((item) => item.id === "val.svchost.split_threshold");
  const ramAvailable =
    providerReady &&
    hardwareAvailable &&
    eligibleTierGb !== null &&
    ram !== null &&
    ramEntry?.applicable === true &&
    ramEntry.diagnosticOnly !== true;
  const splitKbRaw = ramEntry?.raw?.["currentSplitThresholdKb"] ?? ramEntry?.raw?.["CurrentSplitThresholdKb"];
  const currentSplitKb = typeof splitKbRaw === "number" ? splitKbRaw : null;
  const ramMismatch = !hardwareAvailable || eligibleTierGb === null || ram === null || ram !== eligibleTierGb;
  const ramAlreadyOptimal = ramAvailable && !ramMismatch && kb !== null && currentSplitKb !== null && currentSplitKb === kb;
  const ramHasBackup = Boolean(ramEntry?.raw?.["hasBackup"] ?? ramEntry?.raw?.["HasBackup"]);

  const handleSelectRam = (nextValue: string) => {
    const requested = Number(nextValue);
    if (!hardwareAvailable || eligibleTierGb === null) {
      const msg = "HARDWARE DETECTION UNAVAILABLE — Cannot select RAM tier without verified physical RAM.";
      setSelectionRejection(msg);
      toast.error("Hardware detection unavailable", { description: msg });
      return;
    }
    if (!Number.isFinite(requested) || requested !== eligibleTierGb) {
      const msg = `${requested} GB is INELIGIBLE — Selected RAM size must match installed physical RAM (${eligibleTierGb} GB). Retained ${eligibleTierGb} GB.`;
      setSelectionRejection(msg);
      setRam(eligibleTierGb);
      toast.warning("Ineligible RAM tier rejected", { description: msg });
      return;
    }
    setSelectionRejection(null);
    setRam(eligibleTierGb);
  };

  const handleReconnectRam = async () => {
    setReconnecting(true);
    try {
      clearRamState();
      await reconnectBackend();
      scan.refresh();
    } finally {
      setReconnecting(false);
    }
  };

  const applyRamValue = async (report: (id: string, status: DetailStatus, message?: string) => void) => {
    if (!ramAvailable || ram === null || kb === null || ram !== eligibleTierGb) {
      const errMsg = !hardwareAvailable || eligibleTierGb === null
        ? "HARDWARE DETECTION UNAVAILABLE — Physical RAM size could not be verified."
        : `Selected RAM size must match installed physical RAM (${eligibleTierGb} GB).`;
      report("val.svchost.split_threshold", "failed", errMsg);
      toast.error("RAM selection blocked", { description: errMsg });
      return { status: "Failed" as const, error: errMsg };
    }
    setBusy(true);
    try {
      const res = (await sendHostRequest("registry:ram-apply", { id: "val.svchost.split_threshold", kb, ramGb: ram }, 20000)) as {
        success?: boolean;
        message?: string;
        verified?: boolean;
        item?: { currentValueDisplay?: string };
      };
      assertHostActionSucceeded(res, "Failed to apply RAM registry value.");
      if (res?.verified === false) {
        throw new Error(res.message ?? "RAM registry write could not be confirmed by read-back.");
      }
      await loadRamReg();
      liveScanCoordinator.invalidate("registry-values");
      report("val.svchost.split_threshold", "completed", res?.message);
      toast.success("RAM registry threshold applied", { description: res?.message ?? "Verified via registry readback." });
      return { status: "Completed" as const, message: res?.message };
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      report("val.svchost.split_threshold", "failed", msg);
      toast.error("Failed to apply RAM registry value", { description: msg });
      return { status: "Failed" as const, error: msg };
    } finally {
      setBusy(false);
    }
  };

  const requestRamApply = () => {
    ramFlow.request({
      title: "RAM REGISTRY OPTIMIZATION",
      description: "Set the Service Host split threshold strictly for verified installed physical RAM.",
      icon: <Gauge />,
      category: "RAM Registry",
      progressKey: "registry-values-ram",
      operations: [{
        id: "val.svchost.split_threshold",
        name: kb !== null && ram !== null
          ? `Service Host split threshold · ${kb} KB (${ram} GB)`
          : "Service Host split threshold",
        category: "RAM Registry",
        description: "SvcHostSplitThresholdInKB",
      }],
      safety: [
        { label: "Readback", value: "Value read back after writing" },
        { label: "Restore", value: "Restore previous" },
        { label: "Restart", value: "Needed to take effect", tone: "warn" },
      ],
      blockedReason: !connected
        ? "Connect the desktop service"
        : !ramConn.available
          ? ramConn.reason
          : !hardwareAvailable || eligibleTierGb === null
            ? "HARDWARE DETECTION UNAVAILABLE — Physical RAM size must be detected before applying."
            : ramMismatch
              ? `Selected RAM size must match installed physical RAM (${eligibleTierGb} GB)`
              : !ramAvailable
                ? "Awaiting an applicable system scan"
                : ramAlreadyOptimal
                  ? "Current registry value already matches the detected physical RAM threshold"
                  : null,
      run: (report) => applyRamValue(report),
    });
  };

  const restoreRamValue = async () => {
    setBusy(true);
    try {
      const res = (await sendHostRequest("registry:ram-revert", { id: "val.svchost.split_threshold" }, 20000)) as {
        success?: boolean;
        message?: string;
        item?: { currentValueDisplay?: string };
      };
      assertHostActionSucceeded(res, "Failed to restore RAM registry default.");
      await loadRamReg();
      liveScanCoordinator.invalidate("registry-values");
      toast.success("Previous registry value restored", { description: res?.message ?? "Restored snapshot." });
    } catch (err) {
      toast.error("Restore failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(false);
    }
  };

  const hardwareUnavailableState =
    connected && (!ramConn.available || scan.phase === "error" || (currentRam !== null && !hardwareAvailable));

  return (
    <div className="space-y-4">
      {ramFlow.modals}
      <PageHeader
        back={
          <BackLink
            label="Registry Values"
            onClick={() => navigate({ to: "/$page", params: { page: "registry-values" } })}
          />
        }
        title="RAM Registry Values"
        badges={
          <StatusIndicator tone={providerReady && hardwareAvailable ? "pos" : "neg"} size="sm">
            {!connected
              ? "Backend: Disconnected"
              : !ramConn.available || (currentRam !== null && !hardwareAvailable)
                ? "HARDWARE DETECTION UNAVAILABLE"
                : "Backend: Connected"}
          </StatusIndicator>
        }
        sub="Configure the Service Host split threshold strictly for your detected installed physical RAM."
        scan={{ ...scan, phase: !providerReady || (scan.phase === "done" && !currentRam) ? "idle" : scan.phase, ready: currentRam !== null && hardwareAvailable, scanning: providerReady && scan.scanning }}
      />
      {(!connected || !ramConn.available || (providerReady && scan.phase === "error") || (currentRam !== null && !hardwareAvailable)) && (
        <Card className="flex flex-wrap items-center justify-between gap-3 border-danger/35 bg-danger/5">
          <div className="min-w-0 flex-1">
            <div className="flex items-center gap-2 text-xs font-semibold text-danger">
              <AlertCircle className="h-4 w-4 shrink-0" />
              {!connected
                ? "Background service is disconnected"
                : hardwareUnavailableState
                  ? "HARDWARE DETECTION UNAVAILABLE"
                  : "RAM Registry scan failed"}
            </div>
            <p className="mt-1 text-xs text-muted-foreground">
              {!connected
                ? "Connect the background service to verify installed physical RAM."
                : !ramConn.available
                  ? ramConn.reason
                  : (scan.error ?? hardwareReason)}
            </p>
          </div>
          <div className="flex shrink-0 items-center gap-2">
            <Btn size="sm" variant="secondary" loading={reconnecting} onClick={() => void handleReconnectRam()}>
              Reconnect
            </Btn>
            <Btn size="sm" variant="ghost" disabled={!connected || scan.scanning} onClick={() => scan.refresh()}>
              Retry Scan
            </Btn>
          </div>
        </Card>
      )}
      <Card className="flex items-center justify-between">
        <div>
          <Label>TARGET VALUE</Label>
          <div className="mt-1 text-sm font-semibold">Service Host split threshold</div>
        </div>
        <Btn size="sm" variant="ghost" onClick={() => setOpen(true)}>
          Details
        </Btn>
      </Card>
      <Cols cols="minmax(0, 1fr) minmax(0, 1fr)" gap={14} className="items-stretch">
        <Card>
          <SectionTitle title="INSTALLED PHYSICAL RAM TIER" guide="ram.size" />
          <p className="mt-1 mb-3 text-xs text-muted-foreground">
            Locked to the exact physical RAM capacity reported by Windows hardware telemetry.
          </p>
          <div className="flex flex-wrap items-center gap-2.5">
            <div className="min-w-[180px] flex-1">
              <PremiumSelect
                label="Installed RAM size"
                disabled={!currentRam || !hardwareAvailable || eligibleTierGb === null}
                display={currentRam && hardwareAvailable && ram !== null ? `${ram} GB · ELIGIBLE` : "HARDWARE DETECTION UNAVAILABLE"}
                value={ram !== null ? String(ram) : ""}
                onChange={handleSelectRam}
                options={tierOptions.map((o) => ({
                  value: String(o.tierGb),
                  label: o.label,
                  hint: o.reason,
                  badge: (
                    <Badge tone={o.isEligible ? "success" : "danger"}>
                      {o.eligibilityState}
                    </Badge>
                  ),
                }))}
              />
            </div>
            {currentRam && hardwareAvailable && eligibleTierGb !== null && ram !== null ? (
              <div className="flex items-center gap-1.5">
                <Badge tone="cyan">
                  {`DETECTED: ${eligibleTierGb} GB · SELECTED: ${ram} GB`}
                </Badge>
                <Badge tone="success">ELIGIBLE</Badge>
              </div>
            ) : (
              <Badge tone={hardwareUnavailableState ? "danger" : "muted"}>
                {hardwareUnavailableState ? "HARDWARE DETECTION UNAVAILABLE" : "Awaiting system scan"}
              </Badge>
            )}
          </div>
          {selectionRejection && (
            <p
              role="alert"
              className="mt-2.5 rounded-md border border-danger/35 bg-danger/10 px-2.5 py-1.5 text-[11px] font-medium text-danger"
            >
              {selectionRejection}
            </p>
          )}
          <div className="mt-3 rounded-lg border border-border bg-window p-3">
            <Label className="mb-1">TARGET CONFIGURATION</Label>
            <KV k="Detected Physical RAM:" v={currentRam && detectedRamGb ? `${detectedRamGb} GB` : hardwareUnavailableState ? "HARDWARE DETECTION UNAVAILABLE" : "—"} mono />
            <KV k="Hex Value:" v={currentRam && hardwareAvailable && kb !== null ? `0x${(kb >>> 0).toString(16).toUpperCase().padStart(8, "0")}` : "—"} mono />
            <KV k="Decimal KB:" v={currentRam && hardwareAvailable && kb !== null ? kb.toLocaleString() : "—"} mono />
            <KV k="Formula:" v={currentRam && hardwareAvailable && ram !== null ? `${ram} GB × 1024 × 1024` : "—"} mono />
          </div>
        </Card>
        <Card>
          <SectionTitle title="CURRENT REGISTRY STATE" />
          <p className="mt-1 mb-3 text-xs text-muted-foreground">
            {currentRam
              ? (hardwareAvailable ? "Windows registry scan response." : hardwareReason)
              : connected && scan.phase === "error"
                ? "Registry scan failed."
                : "Awaiting system scan"}
          </p>
          <div className="rounded-lg border border-border bg-window p-3">
            <Label className="mb-1">READBACK VALUE</Label>
            <KV k="Hex Value:" v={currentRam && readbackDisplay ? readbackDisplay.split(" ")[0] : "—"} mono />
            <KV k="Decimal KB:" v={currentRam ? readbackDisplay ?? "—" : "—"} mono />
          </div>
          <div className="mt-3">
            <StatTiles
              items={[
                { label: "SERVICE HOST INSTANCES", value: currentRam ? svchostCount : "—" },
                { label: "MEMORY USAGE", value: currentRam ? svchostMem : "—" },
              ]}
            />
          </div>
        </Card>
      </Cols>
      <Card className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap gap-2">
          <Btn
            variant="primary"
            disabled={busy || !ramAvailable || ramMismatch || ramAlreadyOptimal}
            disabledReason={whyDisabled(
              [!connected, "Connect the desktop service"],
              [!ramConn.available, ramConn.reason],
              [!hardwareAvailable || eligibleTierGb === null, "HARDWARE DETECTION UNAVAILABLE — Physical RAM must be detected"],
              [ramMismatch && eligibleTierGb !== null, `Selected RAM size must match installed physical RAM (${eligibleTierGb} GB)`],
              [!ramAvailable, "Awaiting an applicable system scan"],
              [ramAlreadyOptimal, "Current registry value is already optimal for detected physical RAM"],
              [busy, "Registry operation is running"],
            )}
            loading={busy}
            onClick={requestRamApply}
          >
            {ramAlreadyOptimal ? "Already Optimal" : "Apply RAM Value"}
          </Btn>
          <Btn
            disabled={busy || !ramAvailable || !ramHasBackup}
            disabledReason={whyDisabled(
              [!providerReady, ramConn.reason],
              [!hardwareAvailable, "HARDWARE DETECTION UNAVAILABLE — Physical RAM must be verified before restoring"],
              [!ramAvailable, "Awaiting an applicable system scan"],
              [!ramHasBackup, "No pre-optimization RAM registry backup snapshot exists yet"],
              [busy, "Registry operation is running"],
            )}
            onClick={() => void restoreRamValue()}
          >
            Restore RAM Default
          </Btn>
          <Btn
            variant="ghost"
            disabled={!connected || scan.scanning}
            onClick={() => {
              setSelectionRejection(null);
              scan.refresh();
            }}
          >
            Refresh hardware scan
          </Btn>
        </div>
        <Btn variant="ghost" disabled={!ramAvailable} disabledReason="A verified applicable hardware scan is required" onClick={() => setRestartOpen(true)}>
          Schedule restart
        </Btn>
      </Card>
      <Modal
        open={restartOpen}
        onClose={() => setRestartOpen(false)}
        title="Schedule Windows Restart"
        sub="Service Host split threshold changes require a system reboot to apply to all svchost processes."
        footer={
          <>
            <Btn variant="ghost" onClick={() => setRestartOpen(false)}>Cancel</Btn>
            <Btn
              variant="danger"
              onClick={async () => {
                setRestartOpen(false);
                try {
                  await sendHostRequest("system:schedule-restart", { confirmed: true, delaySeconds: 60, reason: "Apply Service Host split threshold" }, 10000);
                  toast.success("Windows restart scheduled in 60 seconds");
                } catch (err) {
                  toast.error("Restart scheduling failed", { description: err instanceof Error ? err.message : String(err) });
                }
              }}
            >
              Confirm restart in 60s
            </Btn>
          </>
        }
      >
        <p className="text-xs text-muted-foreground">
          Windows will shut down and restart in 60 seconds. Save open work before confirming.
        </p>
      </Modal>
      <Modal
        open={open}
        onClose={() => setOpen(false)}
        title="Technical value specification"
        footer={<Btn onClick={() => setOpen(false)}>Close details</Btn>}
      >
        {[
          ["Registry Path", "HKLM\\SYSTEM\\CurrentControlSet\\Control"],
          ["Value Name", "SvcHostSplitThresholdInKB"],
          ["Value Type", "REG_DWORD"],
          ["What It Controls", "Changes the configured Service Host split threshold."],
          ["Detected Physical RAM", currentRam && detectedRamGb ? `${detectedRamGb} GB` : hardwareUnavailableState ? "HARDWARE DETECTION UNAVAILABLE" : "—"],
          ["Selected RAM Mapping", currentRam && hardwareAvailable && ram !== null ? `${ram} GB` : "—"],
          ["Target Value", currentRam && hardwareAvailable && kb !== null ? `${kb.toLocaleString()} KB` : "—"],
          ["Backup State", currentRam ? (ramHasBackup ? "Previous value backed up" : "No backup saved yet") : "—"],
          ["Restart Requirement", ramEntry?.restartRequired === null || ramEntry?.restartRequired === undefined ? "—" : ramEntry.restartRequired ? "Yes" : "No"],
          ["Verification State", ramEntry?.verification ?? "—"],
        ].map(([k, v]) => (
          <div
            key={k}
            className="grid border-b border-border py-2 text-[12.5px]"
            style={{ gridTemplateColumns: "160px 1fr" }}
          >
            <span className="text-muted-foreground">{k}</span>
            <span className="font-mono text-[11.5px]">{v}</span>
          </div>
        ))}
      </Modal>
    </div>
  );
}

export function GpuRegistryValuesPage() {
  const navigate = useNavigate();
  const connected = useIsBackendConnected();
  const gpuFlow = useOptimizationFlow();
  const [policy, setPolicy] = useState("Recommended");
  const [gpuHw, setGpuHw] = useState<{
    vendorName?: string;
    name?: string;
    driverVersion?: string;
    driverDate?: string;
    wddmVersion?: string;
    windowsVersion?: string;
    vendorType?: string;
  } | null>(null);
  const [gpuResult, setGpuResult] = useState<RegistryScanResult | null>(null);
  const [idMap, setIdMap] = useState<
    Record<
      string,
      {
        id: string;
        currentValueDisplay?: string | undefined;
        targetValueDisplay?: string | undefined;
        registryPath?: string | undefined;
        risk?: string | undefined;
        restartRequired?: boolean | undefined;
        verificationMethod?: string | undefined;
      }
    >
  >({});
  const [busy, setBusy] = useState(false);

  const gpuConnectionVersion = useRef(0);
  useEffect(() => {
    gpuConnectionVersion.current++;
    setGpuResult(null);
    setGpuHw(null);
    setIdMap({});
  }, [connected, policy]);
  const scan = usePageScan("gpu-registry-values", async () => {
    setGpuResult(null);
    setGpuHw(null);
    setIdMap({});
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    const version = gpuConnectionVersion.current;
    const result = parseRegistryScan(await sendHostRequest<unknown>("registry:gpu-scan", { profile: policy }, 25000));
    if (!hasNativeBackend() || version !== gpuConnectionVersion.current) return;
    const nextMap: typeof idMap = {};
    for (const item of result.items) {
      nextMap[item.id] = {
        id: item.id,
        currentValueDisplay: item.current ?? undefined,
        targetValueDisplay: item.target ?? undefined,
        registryPath: item.path ?? undefined,
        risk: item.risk ?? undefined,
        restartRequired: item.restartRequired ?? undefined,
        verificationMethod: item.verification ?? undefined,
      };
    }
    const hardware = result.hardware;
    const nextHardware: NonNullable<typeof gpuHw> = {};
    for (const key of ["vendorName", "name", "driverVersion", "driverDate", "wddmVersion", "windowsVersion", "vendorType"] as const) {
      const value = hardware?.[key];
      if (typeof value === "string") nextHardware[key] = value;
    }
    setGpuHw(hardware ? nextHardware : null);
    setIdMap(nextMap);
    setGpuResult(result);
  });
  const currentGpu = currentRegistryScan(connected, scan.phase, gpuResult);
  const isGpuItemEligible = useCallback(
    (item: NonNullable<typeof currentGpu>["items"][number]) =>
      item.applicable === true &&
      item.diagnosticOnly !== true &&
      item.alreadyOptimized !== true &&
      (item.canApply !== null ? item.canApply === true : true),
    [],
  );
  const eligibleGpuItems = useMemo(
    () => (currentGpu?.items ?? []).filter(isGpuItemEligible),
    [currentGpu, isGpuItemEligible],
  );
  const liveGpuItems = useMemo(
    () =>
      eligibleGpuItems.map((item) => ({
        id: item.id,
        risk: (["SAFE", "LOW", "MEDIUM", "HIGH", "PROTECTED", "UNKNOWN"] as string[]).includes(item.risk ?? "") ? (item.risk as Risk) : ("UNKNOWN" as const),
        unsupported: false,
      })),
    [eligibleGpuItems],
  );
  // Each profile policy keeps its own selection; only genuinely eligible items are selectable.
  const gpu = useModedSelection(`gpu:${policy}`, liveGpuItems);
  const { sel, setSel } = gpu;
  const [detail, setDetail] = useState<string | null>(null);
  const groups = useMemo(() => {
    const grouped = new Map<string, string[]>();
    for (const item of eligibleGpuItems) {
      const category = item.category ?? "GPU Registry Values";
      const ids = grouped.get(category) ?? [];
      ids.push(item.id);
      grouped.set(category, ids);
    }
    return Array.from(grouped, ([name, items]) => ({ name, items }));
  }, [eligibleGpuItems]);

  const resolveGpuItemId = (id: string): string => idMap[id]?.id ?? id;

  const applyGpuIds = async (labels: string[], report?: (id: string, status: DetailStatus, message?: string) => void) => {
    if (!labels.length) return { ok: 0, failed: 0, lastErr: "" };
    setBusy(true);
    let okCount = 0;
    let failCount = 0;
    let lastErr = "";
    for (const label of labels) {
      try {
        const res = (await sendHostRequest("registry:gpu-apply", { id: resolveGpuItemId(label), profile: policy }, 20000)) as {
          success?: boolean;
          Success?: boolean;
          message?: string;
          Message?: string;
        };
        if (res?.success === true || res?.Success === true) {
          okCount++;
          report?.(label, "completed");
        } else {
          failCount++;
          lastErr = res?.message ?? res?.Message ?? "Registry write declined";
          report?.(label, "failed", lastErr);
        }
      } catch (err) {
        failCount++;
        lastErr = err instanceof Error ? err.message : String(err);
        report?.(label, "failed", lastErr);
      }
    }
    setBusy(false);
    if (okCount > 0 && failCount === 0) {
      toast.success(`Applied ${okCount} GPU registry optimization${okCount === 1 ? "" : "s"}`);
      scan.refresh();
    } else if (okCount > 0 && failCount > 0) {
      toast.warning(`Applied ${okCount} of ${okCount + failCount} GPU registry settings`, {
        description: lastErr || `${failCount} item(s) failed or require elevation.`,
      });
      scan.refresh();
    } else if (lastErr) {
      toast.error("GPU registry optimization failed", { description: lastErr });
    }
    return { ok: okCount, failed: failCount, lastErr };
  };

  const requestGpuApply = (labels: string[]) => {
    if (!labels.length) return;
    gpuFlow.request({
      title: "GPU REGISTRY OPTIMIZATION",
      description: `Apply ${labels.length} GPU registry value${labels.length === 1 ? "" : "s"} for the ${policy} policy.`,
      icon: <Gauge />,
      category: "GPU Registry",
      progressKey: "gpu-registry-values",
      operations: labels.map((l) => ({ id: l, name: l, category: "GPU Registry", description: idMap[l]?.registryPath ? `Registry path: ${idMap[l]?.registryPath}` : undefined })),
      safety: [
        { label: "Order", value: "One value at a time" },
        { label: "Restore", value: "Per value from Details" },
        { label: "Administrator", value: "May be required" },
      ],
      blockedReason: !connected
        ? "Connect the desktop service to change GPU registry values"
        : !currentGpu || labels.some((id) => {
            const match = currentGpu.items.find((item) => item.id === id);
            return !match || !isGpuItemEligible(match);
          })
          ? "Awaiting an eligible GPU optimization scan"
          : null,
      run: async (report) => {
        const r = await applyGpuIds(labels, report);
        return { status: r.ok === 0 && r.failed > 0 ? "Failed" : r.failed > 0 ? "Completed with warnings" : "Completed", error: r.ok === 0 && r.lastErr ? r.lastErr : undefined };
      },
    });
  };

  const detectedGroups = groups;
  const currentHardware = currentGpu ? gpuHw : null;
  const gpuName = currentHardware?.name ?? currentHardware?.vendorName ?? null;

  return (
    <div className="eo-gpu-page space-y-3">
      {gpuFlow.modals}
      <PageHeader
        back={
          <BackLink
            label="Registry Values"
            onClick={() => navigate({ to: "/$page", params: { page: "registry-values" } })}
          />
        }
        title="GPU Registry Values"
        badges={<StatusIndicator tone={connected ? "pos" : "muted"} size="sm">Backend: {connected ? "Connected" : "Disconnected"}</StatusIndicator>}
        sub="Hardware-aware GPU optimization and configuration."
        scan={{ ...scan, phase: !connected || (scan.phase === "done" && !currentGpu) ? "idle" : scan.phase, ready: currentGpu !== null, scanning: connected && scan.scanning }}
      />
      <OptWorkspace>
        <OptMain>
          <Card className="eo-opt-panel eo-opt-main">
            <SectionTitle title="GPU optimizations" guide="gpu.groups" />
            <OptActionBar
              label="Profile, selection and apply"
              selection={
                <div className="eo-gpu-controls">
                  <div className="eo-gpu-policy">
                    <PremiumSelect
                      size="sm"
                      label="GPU profile policy"
                      value={policy}
                      onChange={setPolicy}
                      options={["Recommended", "Performance", "Conservative"]}
                    />
                  </div>
                  {currentGpu ? <SelectionBar
                    count={currentGpu ? sel.size : 0}
                    total={gpu.eligibleCount}
                    onAll={gpu.selectAll}
                    onClear={() => setSel(new Set())}
                    allLabel="Select all applicable"
                    moded={gpu}
                    title="GPU Registry Values"
                  /> : <span className="text-xs text-muted-foreground">Awaiting system scan</span>}
                </div>
              }
              action={
                <Btn
                  variant="primary"
                  disabled={!connected || !currentGpu || !sel.size || busy}
                  disabledReason={whyDisabled(
                    [!connected, "Connect the desktop service"],
                    [!currentGpu, "Awaiting system scan"],
                    [busy, "GPU optimization is already running"],
                    [!sel.size, "Select at least one optimization to apply"],
                  )}
                  loading={busy}
                  onClick={() => requestGpuApply(Array.from(sel))}
                >
                  Apply GPU Values
                </Btn>
              }
            />
            {detectedGroups.length === 0 ? (
              <OptEmptyState kind={scan.scanning ? "scanning" : "empty"}>
                {connected && scan.scanning ? "Scanning registry values…" : connected && scan.phase === "error" ? "Registry scan failed." : currentGpu ? "No registry entries returned." : "Awaiting system scan"}
              </OptEmptyState>
            ) : (
              <div role="group" aria-label="GPU optimizations" className="eo-opt-groups eo-gpu-groups">
                {detectedGroups.map((g) => (
                  <section key={g.name} className="eo-opt-group eo-gpu-group" aria-label={g.name}>
                    <h3 className="eo-opt-group-head">
                      <span>{g.name}</span>
                      <span className="tabular-nums">{g.items.length}</span>
                    </h3>
                    <div className="eo-opt-grid">
                      {g.items.map((i) => currentGpu?.items.find((item) => item.id === i)?.applicable === null ? (
                        <div key={i} className="eo-opt">
                          <span className="eo-opt-body"><span className="eo-opt-name">{currentGpu.items.find((item) => item.id === i)?.name ?? i}</span></span>
                          <span className="eo-opt-side">
                            <StatusIndicator tone="muted" size="sm">Eligibility not reported</StatusIndicator>
                            <RiskBadge risk={idMap[i]?.risk ?? "Not reported"} />
                            <Btn size="sm" variant="ghost" label={`Details: ${currentGpu.items.find((item) => item.id === i)?.name ?? i}`} onClick={() => setDetail(i)}><SlidersHorizontal aria-hidden="true" className="h-3.5 w-3.5" /></Btn>
                          </span>
                        </div>
                      ) : (
                        <OptItem
                          key={i}
                          name={currentGpu?.items.find((item) => item.id === i)?.name ?? i}
                          risk={idMap[i]?.risk ?? "Not reported"}
                          state={currentGpu?.items.find((item) => item.id === i)?.applicable === true ? "eligible" : "ineligible"}
                          selected={sel.has(i)}
                          onToggle={() => setSel((s) => toggleInSet(s, i))}
                          onDetails={() => setDetail(i)}
                        />
                      ))}
                    </div>
                  </section>
                ))}
              </div>
            )}
          </Card>
        </OptMain>
        <OptAside>
          <OptCatalogSummary
            title="GPU summary"
            status={{ tone: !connected ? "muted" : scan.phase === "error" ? "neg" : scan.scanning ? "info" : currentGpu ? "pos" : "muted", label: registryScanLabel(connected, scan.phase, currentGpu !== null), active: connected && scan.scanning }}
            total={{ label: "Eligible optimizations", value: currentGpu ? eligibleGpuItems.length : "—", meta: gpuName ?? undefined }}
            counts={[
              { label: "Selected", value: currentGpu ? sel.size : "—", tone: "cyan" },
              { label: "Groups", value: currentGpu ? detectedGroups.length : "—" },
            ]}
          />
          <Card className="eo-gpu-hw">
            <Details inline title="Graphics hardware" hint={currentHardware ? "Reported" : "Not scanned"}>
              <KV k="GPU" v={gpuName ?? "—"} />
              <KV k="Driver" v={currentHardware ? `${currentHardware.driverVersion ?? "—"} (${currentHardware.driverDate ?? "—"})` : "—"} />
              <KV k="WDDM" v={currentHardware?.wddmVersion ?? "—"} />
              <KV k="Windows" v={currentHardware?.windowsVersion ?? "—"} />
            </Details>
            <Details inline title="GPU diagnostic configuration" hint="Read-only">
              <p className="text-xs text-muted-foreground">Read-only diagnostic values. Never written.</p>
            </Details>
          </Card>
        </OptAside>
      </OptWorkspace>
      <Modal
        open={!!detail && !!currentGpu}
        onClose={() => setDetail(null)}
        title="GPU registry optimization"
        sub={detail ?? ""}
        footer={
          <>
            <Btn
              variant="primary"
              disabled={busy || (() => {
                const match = currentGpu?.items.find((item) => item.id === detail);
                return !match || !isGpuItemEligible(match);
              })()}
              disabledReason="The scan must report this value as eligible and not already optimal"
              onClick={() => {
                const d = detail ?? "GPU registry optimization";
                setDetail(null);
                requestGpuApply([d]);
              }}
            >
              Apply
            </Btn>
            <Btn
              disabled={busy || !currentGpu}
              disabledReason="A successful system scan is required"
              onClick={async () => {
                if (!detail) return;
                setBusy(true);
                try {
                  const res = await sendHostRequest("registry:gpu-revert", { id: resolveGpuItemId(detail), profile: policy }, 20000);
                  assertHostActionSucceeded(res, "GPU registry restore failed");
                  toast.success(`Restored ${detail}`);
                  setDetail(null);
                  scan.refresh();
                } catch (err) {
                  toast.error("GPU registry restore failed", { description: err instanceof Error ? err.message : String(err) });
                } finally {
                  setBusy(false);
                }
              }}
            >
              Restore GPU Defaults
            </Btn>
            <Btn variant="ghost" onClick={() => setDetail(null)}>
              Close
            </Btn>
          </>
        }
      >
        {(() => {
          const itemMeta = detail ? idMap[detail] : undefined;
          const resolvedId = detail ? resolveGpuItemId(detail) : "GPU.*";
          const hwDesc = gpuHw
            ? `${gpuHw.name ?? gpuHw.vendorName ?? "GPU"}${gpuHw.driverVersion ? ` · Driver ${gpuHw.driverVersion}` : ""}`
            : "Awaiting GPU scan";
          const curVal = itemMeta?.currentValueDisplay ?? "—";
          const tgtVal = itemMeta?.targetValueDisplay ?? "—";
          return (
            <>
              <Label className="mb-1 text-cyan">TECHNICAL SPECIFICATION</Label>
              <KV k="Optimization ID:" v={resolvedId} mono />
              <KV k="Registry Path:" v={itemMeta?.registryPath ?? "—"} mono />
              <KV k="Hardware & Driver:" v={hwDesc} />
              <Label className="mt-4 mb-1 text-cyan">VALUE STATES</Label>
              <Cols cols="minmax(0, 1fr) minmax(0, 1fr)" gap={14} className="items-stretch">
                <div className="rounded-lg border border-border bg-window p-3 text-sm text-muted-foreground">
                  Current Value: {curVal}
                </div>
                <div className="rounded-lg border border-success/30 bg-window p-3 text-sm">
                  Target: {tgtVal}
                </div>
              </Cols>
              <Label className="mt-4 mb-1 text-cyan">SAFETY & VERIFICATION</Label>
              <KV k="Risk Classification:" v={itemMeta?.risk ?? "—"} />
              <KV k="Restart Required:" v={itemMeta?.restartRequired === undefined ? "—" : itemMeta.restartRequired ? "Yes" : "No"} />
              <KV k="Verification Method:" v={itemMeta?.verificationMethod ?? "—"} />
            </>
          );
        })()}
      </Modal>
    </div>
  );
}
