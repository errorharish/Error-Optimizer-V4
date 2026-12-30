import {
  createContext,
  useContext,
  useState,
  useRef,
  useEffect,
  useCallback,
  useMemo,
  type ReactNode,
} from "react";
import {
  initialState,
  renamedPlans,
  validateOperation,
  requiresConfirmation,
  canRunAuto,
  configurationSnapshot,
  type DemoState,
  type Operation,
  type Activity,
  createTelemetry,
  advanceTelemetry,
  type TelemetryState,
} from "@/lib/demo";
import { Dialog, DialogContent, DialogTitle, DialogDescription } from "@/components/ui/dialog";
import { ShieldAlert, ShieldCheck, Check, X, ArrowUpRight, RotateCw } from "lucide-react";
import { isDesktopApp } from "@/lib/eo/nativeBridge";
import { parseHostMessageData, postHostFireAndForget, sendHostRequest } from "@/lib/eo/hostRpc";
import {
  ensureBackendHandshake,
  useConnectionState,
  type ConnectionSnapshot,
} from "@/lib/eo/connectionStore";

export interface DesktopHealthCategory {
  name: string;
  score: number;
  status: string;
  healthLabel: string;
  evidence: string;
}

export interface DesktopContextState {
  isDesktop: boolean;
  connection: ConnectionSnapshot;
  hardware: Record<string, unknown> | null;
  health: {
    score: number | null;
    summary: string | null;
    checkedAt: string | null;
    categories: DesktopHealthCategory[];
  };
  autoState: {
    enabled: boolean;
    paused: boolean;
    status: string;
    isRunning: boolean;
    intervalMin: number;
    tasks: string[];
    autoBackup: boolean;
    nextRunUtc: string | null;
    lastRunUtc: string | null;
    doneCount: number;
    failedCount: number;
  };
  refreshSystemInfo: () => Promise<void>;
  refreshAutoState: () => Promise<void>;
  refreshSettings: () => Promise<void>;
  applyAutoSnapshot: (res: Record<string, unknown>) => void;
}

export function applyBackendSettingsToState(prev: DemoState, res: Record<string, unknown>): DemoState {
  const uiTheme = typeof res["uiTheme"] === "string" ? res["uiTheme"] : undefined;
  const uiAccent = typeof res["uiAccent"] === "string" ? res["uiAccent"] : undefined;
  return {
    ...prev,
    auto: {
      ...prev.auto,
      enabled:
        typeof res["autoOptimizationEnabled"] === "boolean"
          ? res["autoOptimizationEnabled"]
          : prev.auto.enabled,
    },
    settings: {
      ...prev.settings,
      ...(uiTheme !== undefined ? { themeLight: uiTheme === "Light" } : {}),
      ...(uiAccent !== undefined
        ? {
            accentNeutral: uiAccent === "Neutral",
            accentSage: uiAccent === "Sage",
          }
        : {}),
      "Animations & Motions":
        typeof res["uiAnimations"] === "boolean" ? res["uiAnimations"] : !!prev.settings["Animations & Motions"],
      "Start with Windows":
        typeof res["startWithWindows"] === "boolean"
          ? res["startWithWindows"]
          : !!prev.settings["Start with Windows"],
      "Start Minimized":
        typeof res["startMinimized"] === "boolean"
          ? res["startMinimized"]
          : !!prev.settings["Start Minimized"],
      "AI Optimization":
        typeof res["aiOptimizationEnabled"] === "boolean"
          ? res["aiOptimizationEnabled"]
          : typeof res["aiEnabled"] === "boolean"
            ? res["aiEnabled"]
            : !!prev.settings["AI Optimization"],
      "Confirm Medium Risk":
        typeof res["confirmMedium"] === "boolean"
          ? res["confirmMedium"]
          : !!prev.settings["Confirm Medium Risk"],
      "Confirm High Risk":
        typeof res["confirmHigh"] === "boolean"
          ? res["confirmHigh"]
          : !!prev.settings["Confirm High Risk"],
      "Automatic Transactional Backup":
        typeof res["autoBackup"] === "boolean"
          ? res["autoBackup"]
          : !!prev.settings["Automatic Transactional Backup"],
      "Emulator Debloater Safe Mode Only":
        typeof res["emulatorDebloaterSafeModeOnly"] === "boolean"
          ? res["emulatorDebloaterSafeModeOnly"]
          : !!prev.settings["Emulator Debloater Safe Mode Only"],
      "Allow Emulator Advanced Uninstall":
        typeof res["emulatorAdvancedUninstallEnabled"] === "boolean"
          ? res["emulatorAdvancedUninstallEnabled"]
          : !!prev.settings["Allow Emulator Advanced Uninstall"],
    },
  };
}

const POWER_PLAN_GUIDS: Record<string, string> = {
  balanced: "381b4222-f694-41f0-9685-ff5bb260df2e",
  high: "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
  high_performance: "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
  ultimate: "e9a42b02-d5df-448d-aa00-03f14749eb61",
  ultimate_performance: "e9a42b02-d5df-448d-aa00-03f14749eb61",
  saver: "a1841308-3541-4fab-bc81-f71556f20b4a",
  power_saver: "a1841308-3541-4fab-bc81-f71556f20b4a",
  ai_max: "a1b00003-e0e0-4000-8000-000000000001",
  ai_battery: "a1b00002-e0e0-4000-8000-000000000002",
};

const OP_COMMAND_MAP: Record<string, { command: string; payload?: unknown }> = {
  "telemetry-refresh": { command: "system:info" },
  "telemetry-scan": { command: "system:scan" },
  "auto-run": { command: "auto:run-now" },
  "startup-refresh": { command: "startup:scan" },
  "network-refresh": { command: "network:scan" },
  "network-diagnostics": { command: "network:diagnostics" },
  "dns-flush": { command: "network:flush-dns" },
  "restart-uefi": { command: "bios:reboot-uefi", payload: { confirmed: true } },
  "nexus-0": { command: "oneclick:execute" },
  "nexus-1": { command: "input:apply" },
  "nexus-2": { command: "registry:tweaks-apply" },
  "nexus-3": { command: "apex:execute" },
  "nexus-4": { command: "core-optimization:execute" },
  "nexus-5": { command: "registry:gpu-batch-apply", payload: { batch: true, selectedIds: [] } },
  "nexus-6": { command: "tier:execute", payload: { tierId: "bios_safe" } },
  "nexus-7": { command: "debloat:unified-execute" },
  "nexus-8": { command: "network:apply-quick" },
  "nexus-9": { command: "tools:execute", payload: { toolId: "standby-memory", id: "standby-memory", name: "Clear Standby Memory", confirmed: true } },
  "nexus-10": { command: "storage:run-cleanup", payload: { categoryIds: ["temp-files", "temp-appdata"], categories: ["temp-files", "temp-appdata"] } },
  "nexus-11": { command: "storage:run-cleanup", payload: { categoryIds: ["browser-cache", "thumbnail-cache", "shader-cache"], categories: ["browser-cache", "thumbnail-cache", "shader-cache"] } },
  "nexus-12": { command: "debloat:wu-disable", payload: { confirmed: true } },
  "nexus-13": { command: "security:disable", payload: { confirmed: true, warningAcknowledged: true } },
  "tool-Network-1": { command: "network:flush-dns" },
  "tool-Advanced-1": { command: "bios:reboot-uefi", payload: { confirmed: true } },
  "ram-tier-apply": { command: "registry:ram-apply" },
  "ram-tier-reset": { command: "registry:ram-revert" },
  "ram-scan": { command: "registry:ram-scan" },
  "ram-restart": { command: "system:schedule-restart", payload: { confirmed: true, delaySeconds: 60 } },
  "storage-clean": { command: "storage:run-cleanup" },
  "file-delete": { command: "storage:delete-files" },
  "apps-refresh": { command: "debloat:apps-scan" },
  "app-uninstall": { command: "debloat:apps-uninstall" },
  "custom-connect": { command: "emulator-debloater:connect-custom" },
  "detect-emulator": { command: "emulator-debloater:detect" },
  "connect-default": { command: "emulator-debloater:connect-scan" },
  "restart-adb": { command: "emulator-debloater:restart-adb" },
  devices: { command: "emulator-debloater:list-devices" },
  "bulk-disable": { command: "emulator-debloater:safe-debloat" },
  "bulk-uninstall": { command: "emulator-debloater:advanced-uninstall" },
  "emulator-tweaks": { command: "emulator-debloater:perf-apply" },
  "fps-boost": { command: "emulator-debloater:ff-boost-apply" },
  "ai-refresh": { command: "workload:discover" },
  "workload-scan": { command: "workload:discover" },
  "restore-balanced": { command: "power:restore-balanced" },
  "create-plan": { command: "power:create-ai-max" },
  "create-ai-battery": { command: "power:create-ai-battery" },
  "create-ai-max": { command: "power:create-ai-max" },
  "process-scan": { command: "ai-process-killer:scan" },
  "process-clean": { command: "ai-process-killer:run-cleanup" },
  "restore-all": { command: "backup:restore-full" },
  "backup-refresh": { command: "backup:list" },
  "license-update-check": { command: "update:check" },
  "recover-defaults": { command: "settings:reset-defaults" },
};

function pushHist(arr: number[], val: number): number[] {
  const next = [...arr.slice(1), Math.round(val * 10) / 10];
  return next.length > 0 ? next : [val];
}
export interface Job {
  progress: number;
  stage: string;
  detail: string;
  status: "running" | "completed" | "failed";
  note?: string;
  targets?: string[];
}
interface Request {
  op: Operation;
  done?: () => void;
  payload?: unknown;
  onResult?: (res: unknown) => void;
}
interface Engine {
  state: DemoState;
  update: (fn: (s: DemoState) => DemoState) => void;
  jobs: Record<string, Job>;
  run: (op: Operation, done?: () => void, payload?: unknown, onResult?: (res: unknown) => void) => void;
  dismiss: (id: string) => void;
  hydrated: boolean;
  reset: () => void;
  desktop: DesktopContextState;
}
const Context = createContext<Engine | null>(null);
export function useDemo() {
  const ctx = useContext(Context);
  if (!ctx) throw new Error("Demo provider required");
  return ctx;
}

export interface TelemetryAvailability {
  cpu: boolean;
  memory: boolean;
  gpu: boolean;
  storage: boolean;
  cpuTemperature: boolean;
  gpuTemperature: boolean;
  storageTemperature: boolean;
}

interface TelemetryEngine {
  telemetry: TelemetryState;
  playing: boolean;
  toggle: () => void;
  ramTotalGb: number | null;
  uptimeSeconds: number | null;
  available: TelemetryAvailability;
}
const TelemetryContext = createContext<TelemetryEngine | null>(null);
export function useTelemetry() {
  const ctx = useContext(TelemetryContext);
  if (!ctx) throw new Error("Telemetry provider required");
  return ctx;
}
function emptyDesktopTelemetry(): TelemetryState {
  return {
    cpu: { value: 0, history: [] },
    memory: { value: 0, history: [] },
    gpu: { value: 0, history: [] },
    storage: { value: 0, history: [] },
    cpuTemperature: { value: 0, history: [] },
    gpuTemperature: { value: 0, history: [] },
    storageTemperature: { value: 0, history: [] },
  };
}
function pushLiveHist(arr: number[], val: number): number[] {
  const rounded = Math.round(val * 10) / 10;
  return [...arr, rounded].slice(-24);
}
/** One shared timer feeds both telemetry pages; it is stopped for reduced-motion visitors. */
function TelemetryProvider({ children }: { children: ReactNode }) {
  const desktop = isDesktopApp();
  const [telemetry, setTelemetry] = useState<TelemetryState>(() =>
    desktop ? emptyDesktopTelemetry() : createTelemetry(),
  );
  const [playing, setPlaying] = useState(false);
  const [ramTotalGb, setRamTotalGb] = useState<number | null>(null);
  const [uptimeSeconds, setUptimeSeconds] = useState<number | null>(null);
  const [available, setAvailable] = useState<TelemetryAvailability>(() => ({
    cpu: !desktop,
    memory: !desktop,
    gpu: !desktop,
    storage: !desktop,
    cpuTemperature: !desktop,
    gpuTemperature: !desktop,
    storageTemperature: !desktop,
  }));
  useEffect(() => {
    const reduced = window.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches ?? false;
    setPlaying(!reduced);
  }, []);
  useEffect(() => {
    if (desktop) {
      const wv = window.chrome?.webview as
        | {
            addEventListener?: (t: "message", h: (e: { data: unknown }) => void) => void;
            removeEventListener?: (t: "message", h: (e: { data: unknown }) => void) => void;
          }
        | undefined;
      const onMsg = (ev: { data: unknown }) => {
        const msg = parseHostMessageData(ev.data);
        if (!msg || msg["type"] !== "telemetry") return;
        const num = (obj: unknown, k: string) =>
          obj && typeof obj === "object" && typeof (obj as Record<string, unknown>)[k] === "number"
            ? ((obj as Record<string, unknown>)[k] as number)
            : null;
        const cpu = num(msg["cpu"], "loadPct");
        const ramUsed = num(msg["ram"], "usedGb");
        const ramTotal = num(msg["ram"], "totalGb");
        const gpu = num(msg["gpu"], "loadPct");
        const disk = num(msg["ssd"], "activePct");
        const rawCpuT = num(msg["cpu"], "tempC");
        const rawGpuT = num(msg["gpu"], "tempC");
        const rawDiskT = num(msg["ssd"], "tempC");
        const cpuT = rawCpuT !== null && rawCpuT > 0 ? rawCpuT : null;
        const gpuT = rawGpuT !== null && rawGpuT > 0 ? rawGpuT : null;
        const diskT = rawDiskT !== null && rawDiskT > 0 ? rawDiskT : null;
        if (ramTotal !== null && ramTotal > 0) setRamTotalGb(ramTotal);
        if (typeof msg["uptimeSeconds"] === "number" && msg["uptimeSeconds"] >= 0) {
          setUptimeSeconds(msg["uptimeSeconds"]);
        }
        setAvailable({
          cpu: cpu !== null,
          memory: ramUsed !== null,
          gpu: gpu !== null,
          storage: disk !== null,
          cpuTemperature: cpuT !== null,
          gpuTemperature: gpuT !== null,
          storageTemperature: diskT !== null,
        });
        setTelemetry((cur) => ({
          ...cur,
          cpu: cpu !== null ? { ...cur.cpu, value: cpu, history: pushLiveHist(cur.cpu.history, cpu) } : cur.cpu,
          memory:
            ramUsed !== null
              ? { ...cur.memory, value: ramUsed, history: pushLiveHist(cur.memory.history, ramUsed) }
              : cur.memory,
          gpu: gpu !== null ? { ...cur.gpu, value: gpu, history: pushLiveHist(cur.gpu.history, gpu) } : cur.gpu,
          storage:
            disk !== null ? { ...cur.storage, value: disk, history: pushLiveHist(cur.storage.history, disk) } : cur.storage,
          cpuTemperature:
            cpuT !== null
              ? { ...cur.cpuTemperature, value: cpuT, history: pushLiveHist(cur.cpuTemperature.history, cpuT) }
              : cur.cpuTemperature,
          gpuTemperature:
            gpuT !== null
              ? { ...cur.gpuTemperature, value: gpuT, history: pushLiveHist(cur.gpuTemperature.history, gpuT) }
              : cur.gpuTemperature,
          storageTemperature:
            diskT !== null
              ? { ...cur.storageTemperature, value: diskT, history: pushLiveHist(cur.storageTemperature.history, diskT) }
              : cur.storageTemperature,
        }));
      };
      wv?.addEventListener?.("message", onMsg);
      return () => wv?.removeEventListener?.("message", onMsg);
    }
    if (!playing) return;
    const timer = setInterval(() => setTelemetry((current) => advanceTelemetry(current)), 1200);
    return () => clearInterval(timer);
  }, [playing, desktop]);
  const toggle = useCallback(() => setPlaying((current) => !current), []);
  const telemetryValue = useMemo(
    () => ({ telemetry, playing, toggle, ramTotalGb, uptimeSeconds, available }),
    [telemetry, playing, toggle, ramTotalGb, uptimeSeconds, available],
  );
  return (
    <TelemetryContext.Provider value={telemetryValue}>
      {children}
    </TelemetryContext.Provider>
  );
}
export function DemoProvider({ children }: { children: ReactNode }) {
  const [state, setState] = useState<DemoState>(initialState);
  const [jobs, setJobs] = useState<Record<string, Job>>({});
  const [hydrated, setHydrated] = useState(false);
  const [pending, setPending] = useState<Request | null>(null);
  const connection = useConnectionState();
  const [hardware, setHardware] = useState<Record<string, unknown> | null>(null);
  const [health, setHealth] = useState<{
    score: number | null;
    summary: string | null;
    checkedAt: string | null;
    categories: DesktopHealthCategory[];
  }>({ score: null, summary: null, checkedAt: null, categories: [] });
  const [autoState, setAutoState] = useState({
    enabled: false,
    paused: false,
    status: "Disabled",
    isRunning: false,
    intervalMin: 30,
    tasks: ["temp-windows", "temp-user", "mem-standby"],
    autoBackup: true,
    nextRunUtc: null as string | null,
    lastRunUtc: null as string | null,
    doneCount: 0,
    failedCount: 0,
  });

  const refreshSystemInfo = useCallback(async () => {
    if (!isDesktopApp()) return;
    const [infoRes, healthRes] = await Promise.allSettled([
      sendHostRequest<Record<string, unknown>>("system:info"),
      sendHostRequest<Record<string, unknown>>("system:health", undefined, 30000),
    ]);
    if (infoRes.status === "fulfilled" && infoRes.value) {
      const info = infoRes.value;
      const hw =
        info["hardware"] && typeof info["hardware"] === "object"
          ? (info["hardware"] as Record<string, unknown>)
          : info;
      setHardware(hw);
    }
    if (healthRes.status === "fulfilled" && healthRes.value) {
      const h = healthRes.value;
      const score =
        typeof h["overallScore"] === "number"
          ? h["overallScore"]
          : typeof h["OverallScore"] === "number"
            ? h["OverallScore"]
            : null;
      const summary =
        typeof h["overallHealthText"] === "string"
          ? h["overallHealthText"]
          : typeof h["OverallHealthText"] === "string"
            ? h["OverallHealthText"]
            : null;
      const rawCats = Array.isArray(h["categories"])
        ? h["categories"]
        : Array.isArray(h["Categories"])
          ? h["Categories"]
          : [];
      const categories: DesktopHealthCategory[] = rawCats
        .filter((c): c is Record<string, unknown> => !!c && typeof c === "object")
        .map((c) => ({
          name: String(c["name"] ?? c["Name"] ?? "Subsystem"),
          score: typeof c["score"] === "number" ? c["score"] : typeof c["Score"] === "number" ? c["Score"] : 0,
          status: String(c["status"] ?? c["Status"] ?? "Measured"),
          healthLabel: String(c["healthLabel"] ?? c["HealthLabel"] ?? "OPTIMAL"),
          evidence: String(c["evidence"] ?? c["Evidence"] ?? ""),
        }));
      setHealth({ score, summary, checkedAt: new Date().toISOString(), categories });
      if (score !== null) {
        setState((s) => ({ ...s, score }));
      }
    }
  }, []);

  const applyAutoSnapshot = useCallback((res: Record<string, unknown>) => {
    if (!res || typeof res !== "object") return;
    const cfg =
      typeof res["config"] === "object" && res["config"] !== null
        ? (res["config"] as Record<string, unknown>)
        : res;
    const history = Array.isArray(res["history"]) ? (res["history"] as Array<Record<string, unknown>>) : [];
    const doneCount = history.reduce(
      (acc, entry) => acc + (typeof entry?.["completed"] === "number" ? entry["completed"] : 0),
      0,
    );
    const failedCount = history.reduce(
      (acc, entry) => acc + (typeof entry?.["failed"] === "number" ? entry["failed"] : 0),
      0,
    );
    const enabled = cfg["enabled"] === true;
    const paused = cfg["paused"] === true;
    const isRunning = res["isRunning"] === true;
    const status =
      typeof res["status"] === "string" && res["status"].trim()
        ? res["status"]
        : isRunning
          ? "Running"
          : !enabled
            ? "Disabled"
            : paused
              ? "Paused"
              : "Enabled";
    const next = {
      enabled,
      paused,
      status,
      isRunning,
      intervalMin: typeof cfg["intervalMin"] === "number" ? cfg["intervalMin"] : 30,
      tasks: Array.isArray(cfg["tasks"]) ? (cfg["tasks"] as string[]) : ["mem-standby", "temp-windows", "browser-edge"],
      autoBackup: cfg["autoBackup"] !== false,
      nextRunUtc: typeof res["nextRunUtc"] === "string" ? res["nextRunUtc"] : null,
      lastRunUtc: typeof res["lastRunUtc"] === "string" ? res["lastRunUtc"] : null,
      doneCount,
      failedCount,
    };
    setAutoState(next);
    setState((s) => ({
      ...s,
      auto: {
        ...s.auto,
        enabled: next.enabled,
        paused: next.paused,
        interval: next.intervalMin * 60,
        next: next.nextRunUtc ?? "",
        last: next.lastRunUtc ?? "",
        tasks: next.tasks,
        autoBackup: next.autoBackup,
      },
    }));
  }, []);

  const refreshAutoState = useCallback(async () => {
    if (!isDesktopApp()) return;
    try {
      const res = await sendHostRequest<Record<string, unknown>>("auto:get-state");
      if (res && typeof res === "object") {
        applyAutoSnapshot(res);
      }
    } catch {
      // keep state
    }
  }, []);

  const refreshSettings = useCallback(async () => {
    if (!isDesktopApp()) return;
    try {
      const res = await sendHostRequest<Record<string, unknown>>("settings:get");
      if (res && typeof res === "object") {
        setState((prev) => applyBackendSettingsToState(prev, res));
      }
    } catch {
      // keep existing state when settings:get is temporarily unavailable
    }
  }, []);

  useEffect(() => {
    if (!isDesktopApp()) return;
    void ensureBackendHandshake().then((snap) => {
      if (snap.phase === "CONNECTED") {
        void refreshSystemInfo();
        void refreshAutoState();
        void refreshSettings();
        postHostFireAndForget("telemetry:subscribe", { intervalMs: 1500 });
      }
    });
  }, [refreshSystemInfo, refreshAutoState, refreshSettings]);

  // Keep Auto Optimize countdown, status, and execution history synced with the background scheduler.
  useEffect(() => {
    if (!isDesktopApp() || connection.phase !== "CONNECTED") return;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const scheduleNextPoll = () => {
      if (cancelled) return;
      let delayMs = 15000;
      if (autoState.isRunning) {
        delayMs = 2000;
      } else if (autoState.enabled && !autoState.paused && autoState.nextRunUtc) {
        const msUntil = Date.parse(autoState.nextRunUtc) - Date.now();
        if (Number.isFinite(msUntil)) {
          delayMs = msUntil <= 0 ? 2000 : Math.max(1000, Math.min(15000, msUntil + 750));
        }
      }
      timer = setTimeout(() => {
        void refreshAutoState().finally(() => {
          scheduleNextPoll();
        });
      }, delayMs);
    };
    scheduleNextPoll();
    return () => {
      cancelled = true;
      if (timer !== null) clearTimeout(timer);
    };
  }, [
    connection.phase,
    autoState.enabled,
    autoState.paused,
    autoState.isRunning,
    autoState.nextRunUtc,
    refreshAutoState,
  ]);
  const stateRef = useRef(state);
  stateRef.current = state;
  const locks = useRef(new Set<string>());
  const timers = useRef(new Set<ReturnType<typeof setInterval>>());
  const operationTimers = useRef(new Map<string, ReturnType<typeof setInterval>>());
  const scheduledRun = useRef(false);
  const opener = useRef<HTMLElement | null>(null);
  const update = useCallback((fn: (s: DemoState) => DemoState) => setState(fn), []);
  useEffect(() => {
    try {
      const raw = localStorage.getItem("error-optimizer-demo-v4");
      if (raw) {
        const data = JSON.parse(raw) as Partial<DemoState>;
        if (data.auto && data.settings && Array.isArray(data.activity))
          setState({
            ...initialState,
            ...data,
            // Settings added since the state was saved keep their defaults.
            settings: { ...initialState.settings, ...data.settings },
            power: renamedPlans[data.power ?? ""] ?? data.power ?? initialState.power,
            auto: { ...initialState.auto, ...data.auto, next: "" },
          });
      }
    } catch {
      /* Safely fall back to default demo configuration. */
    }
    setHydrated(true);
  }, []);
  useEffect(() => {
    if (!hydrated) return;
    const flush = () => {
      try {
        localStorage.setItem("error-optimizer-demo-v4", JSON.stringify(stateRef.current));
      } catch {
        /* Browser storage may be unavailable; the current session remains usable. */
      }
    };
    const timer = setTimeout(flush, 250);
    window.addEventListener("pagehide", flush);
    return () => {
      clearTimeout(timer);
      window.removeEventListener("pagehide", flush);
    };
  }, [state, hydrated]);
  useEffect(
    () => () => {
      timers.current.forEach((timer) => clearInterval(timer));
      timers.current.clear();
      operationTimers.current.clear();
      locks.current.clear();
    },
    [],
  );
  const log = useCallback((op: Operation, status: Activity["status"], detail: string) => {
    setState((s) => ({
      ...s,
      activity: [
        { id: crypto.randomUUID(), name: op.name, time: new Date().toISOString(), status, detail },
        ...s.activity,
      ].slice(0, 100),
    }));
  }, []);
  const execute = useCallback(
    (request: Request) => {
      const { op, done, payload, onResult } = request;
      if (locks.current.has(op.id)) return;
      if (isDesktopApp()) {
        locks.current.add(op.id);
        const scope = op.targets ? { targets: op.targets } : {};
        setJobs((j) => ({
          ...j,
          [op.id]: {
            progress: 20,
            stage: "Executing",
            detail: "Running via Windows backend…",
            status: "running",
            ...scope,
          },
        }));
        void (async () => {
          try {
            let res: Record<string, unknown>;
            const extractPlanItems = (plan: Record<string, unknown> | undefined) => {
              const raw =
                plan?.["actions"] ??
                plan?.["items"] ??
                plan?.["operations"] ??
                plan?.["candidates"];
              return Array.isArray(raw) ? (raw as Array<Record<string, unknown>>) : [];
            };
            const isSelectableItem = (it: Record<string, unknown>) =>
              it["eligible"] !== false &&
              it["isEligible"] !== false &&
              it["isSelectable"] !== false &&
              it["isApplied"] !== true &&
              it["alreadyOptimized"] !== true &&
              it["canOptimizeDirectly"] !== false;

            if (op.id === "nexus-0") {
              const plan = await sendHostRequest<Record<string, unknown>>("oneclick:discover", undefined, 30000);
              const selectedIds = extractPlanItems(plan)
                .filter(isSelectableItem)
                .map((it) => String(it["id"] ?? it["itemId"] ?? ""))
                .filter(Boolean);
              res =
                selectedIds.length === 0
                  ? {
                      success: true,
                      status: "ALREADY_OPTIMIZED",
                      message: "All 1-Click optimizations are already applied or ineligible.",
                    }
                  : await sendHostRequest<Record<string, unknown>>("oneclick:execute", { selectedIds }, 60000);
            } else if (op.id === "nexus-2") {
              const scan = await sendHostRequest<Record<string, unknown>>("registry:tweaks-scan", undefined, 30000);
              const ids = extractPlanItems(scan)
                .filter(isSelectableItem)
                .map((it) => String(it["id"] ?? it["itemId"] ?? ""))
                .filter(Boolean);
              res =
                ids.length === 0
                  ? {
                      success: true,
                      status: "ALREADY_OPTIMIZED",
                      message: "All eligible Registry Intelligence entries are already optimal.",
                    }
                  : await sendHostRequest<Record<string, unknown>>("registry:tweaks-apply", { ids }, 60000);
            } else if (op.id === "nexus-6") {
              const scan = await sendHostRequest<Record<string, unknown>>("tier:scan", { tierId: "bios_safe" }, 30000);
              const selectedItemIds = extractPlanItems(scan)
                .filter(isSelectableItem)
                .map((it) => String(it["id"] ?? it["itemId"] ?? ""))
                .filter(Boolean);
              res =
                selectedItemIds.length === 0
                  ? {
                      success: true,
                      status: "ALREADY_OPTIMIZED",
                      message: "All BIOS Safe items are already optimal or ineligible.",
                    }
                  : await sendHostRequest<Record<string, unknown>>("tier:execute", { tierId: "bios_safe", selectedItemIds }, 60000);
            } else if (op.id === "nexus-7") {
              const scan = await sendHostRequest<Record<string, unknown>>("debloat:unified-scan", undefined, 30000);
              const selectedItemIds = extractPlanItems(scan)
                .filter(isSelectableItem)
                .map((it) => String(it["id"] ?? it["itemId"] ?? ""))
                .filter(Boolean);
              res =
                selectedItemIds.length === 0
                  ? {
                      success: true,
                      status: "ALREADY_OPTIMIZED",
                      message: "No eligible debloat items require removal.",
                    }
                  : await sendHostRequest<Record<string, unknown>>("debloat:unified-execute", { selectedItemIds }, 60000);
            } else {
              const mapping = OP_COMMAND_MAP[op.id] ?? OP_COMMAND_MAP[op.name];
              const isPowerApply = op.id.startsWith("activate-plan:");
              const cmd =
                mapping?.command ??
                (isPowerApply
                  ? "power:apply"
                  : op.id.startsWith("tool-")
                    ? "tools:execute"
                    : op.id.startsWith("restore-tx-")
                      ? "backup:restore-transaction"
                      : op.id.startsWith("restore-")
                        ? "backup:restore-snapshot"
                        : op.id);
              const powerKey = isPowerApply ? op.id.slice("activate-plan:".length) : "";
              const reqPayload =
                payload ??
                (isPowerApply
                  ? { guid: POWER_PLAN_GUIDS[powerKey.toLowerCase()] ?? powerKey, key: powerKey }
                  : undefined) ??
                mapping?.payload ??
                (op.id.startsWith("tool-")
                  ? { toolId: op.name, id: op.id, name: op.name, confirmed: true }
                  : op.targets
                    ? { targets: op.targets }
                    : undefined);
              const timeoutMs =
                cmd === "emulator-debloater:perf-apply"
                  ? 180000
                  : cmd === "emulator-debloater:safe-debloat" ||
                      cmd === "emulator-debloater:advanced-uninstall" ||
                      cmd === "emulator-debloater:ff-boost-apply" ||
                      cmd === "emulator-debloater:connect-scan" ||
                      cmd === "emulator-debloater:connect-custom"
                    ? 120000
                    : cmd === "emulator-debloater:detect" ||
                        cmd === "emulator-debloater:list-devices" ||
                        cmd === "emulator-debloater:restart-adb" ||
                        cmd === "emulator-debloater:ff-boost-inspect"
                      ? 15000
                      : 60000;
              const isEmuCmd = cmd.startsWith("emulator-debloater:");
              const wv = isEmuCmd
                ? (window.chrome?.webview as
                    | {
                        addEventListener?: (t: "message", h: (e: { data: unknown }) => void) => void;
                        removeEventListener?: (t: "message", h: (e: { data: unknown }) => void) => void;
                      }
                    | undefined)
                : undefined;
              const onProgress = (ev: { data: unknown }) => {
                const msg = parseHostMessageData(ev.data);
                if (!msg || msg["event"] !== "emulator-debloater:progress") return;
                const pct = typeof msg["percent"] === "number" ? Math.min(99, Math.max(5, msg["percent"])) : undefined;
                const statusText = typeof msg["status"] === "string" && msg["status"] ? msg["status"] : undefined;
                setJobs((j) => {
                  const cur = j[op.id];
                  if (!cur || cur.status !== "running") return j;
                  return {
                    ...j,
                    [op.id]: {
                      ...cur,
                      ...(pct !== undefined ? { progress: pct } : {}),
                      ...(statusText ? { detail: statusText } : {}),
                    },
                  };
                });
              };
              wv?.addEventListener?.("message", onProgress);
              try {
                res = await sendHostRequest<Record<string, unknown>>(cmd, reqPayload, timeoutMs);
              } finally {
                wv?.removeEventListener?.("message", onProgress);
              }
              if (cmd === "tools:execute") {
                const jobId = typeof res?.["jobId"] === "string" ? res["jobId"] : "";
                let jobState = String(res?.["state"] ?? res?.["State"] ?? "").toUpperCase();
                if (jobId && (jobState === "RUNNING" || jobState === "QUEUED" || jobState === "PENDING")) {
                  const deadline = Date.now() + 60000;
                  while (Date.now() < deadline && (jobState === "RUNNING" || jobState === "QUEUED" || jobState === "PENDING")) {
                    await new Promise((r) => setTimeout(r, 250));
                    const polled = await sendHostRequest<Record<string, unknown>>("tools:job-status", { jobId }, 15000);
                    res = polled;
                    jobState = String(polled?.["state"] ?? polled?.["State"] ?? "").toUpperCase();
                  }
                }
              }
            }
            const statusToken = String(
              res?.["status"] ??
                res?.["Status"] ??
                res?.["resultState"] ??
                res?.["ResultState"] ??
                res?.["state"] ??
                res?.["State"] ??
                "",
            ).toUpperCase();
            const failedToken =
              statusToken === "FAILED" ||
              statusToken === "ABORTED" ||
              statusToken === "ERROR" ||
              statusToken === "BLOCKED" ||
              statusToken === "REQUIRES_ADMIN" ||
              statusToken === "CANCELLED" ||
              statusToken === "NOT_APPLICABLE" ||
              statusToken === "UNSUPPORTED";
            const ok =
              !failedToken &&
              res?.["success"] !== false &&
              res?.["Success"] !== false &&
              res?.["ok"] !== false &&
              res?.["abortedDueToSafety"] !== true &&
              res?.["requiresConfirmation"] !== true &&
              res?.["alreadyRunning"] !== true &&
              !res?.["error"] &&
              !res?.["Error"];
            const detail =
              (typeof res?.["message"] === "string" && res["message"]) ||
              (typeof res?.["Message"] === "string" && res["Message"]) ||
              (typeof res?.["connectionMessage"] === "string" && res["connectionMessage"]) ||
              (typeof res?.["abortReason"] === "string" && res["abortReason"]) ||
              (typeof res?.["summary"] === "string" && res["summary"]) ||
              (typeof res?.["summaryMessage"] === "string" && res["summaryMessage"]) ||
              (typeof res?.["stopReason"] === "string" && res["stopReason"]) ||
              (typeof res?.["error"] === "string" && res["error"]) ||
              (typeof res?.["Error"] === "string" && res["Error"]) ||
              (ok ? "Completed and verified." : "Operation did not succeed.");
            setJobs((j) => ({
              ...j,
              [op.id]: {
                progress: 100,
                stage: ok ? "Completed" : "Failed",
                detail,
                status: ok ? "completed" : "failed",
                note: detail,
                ...scope,
              },
            }));
            log(op, ok ? "Completed" : "Failed", detail);
            if (op.id === "telemetry-scan" || op.id === "telemetry-refresh") await refreshSystemInfo();
            if (op.id === "auto-run") {
              await refreshAutoState();
              await refreshSystemInfo();
            }
            if (ok) done?.();
            onResult?.(res);
          } catch (err) {
            const detail = err instanceof Error ? err.message : "Operation failed.";
            setJobs((j) => ({
              ...j,
              [op.id]: { progress: 100, stage: "Failed", detail, status: "failed", ...scope },
            }));
            log(op, "Failed", detail);
          } finally {
            locks.current.delete(op.id);
          }
        })();
        return;
      }
      const error = validateOperation(op, stateRef.current);
      if (error) {
        setJobs((j) => ({
          ...j,
          [op.id]: { progress: 0, stage: "Validation failed", detail: error, status: "failed" },
        }));
        log(op, "Failed", error);
        return;
      }
      locks.current.add(op.id);
      const scope = op.targets ? { targets: op.targets } : {};
      setJobs((j) => ({
        ...j,
        [op.id]: {
          progress: 0,
          stage: "Validating",
          detail: "Checking eligibility and dependencies…",
          status: "running",
          ...scope,
        },
      }));
      if (op.risk !== "Low" && stateRef.current.settings["Automatic Transactional Backup"]) {
        setState((s) => ({
          ...s,
          backups: [
            {
              id: crypto.randomUUID(),
              name: `Before ${op.name}`,
              time: new Date().toISOString(),
              type: "Transactional",
              snapshot: { ...s.startup },
              configuration: configurationSnapshot(s),
            },
            ...s.backups,
          ],
        }));
      }
      let progress = 0;
      const timer = setInterval(() => {
        progress += 20;
        if (progress >= 100) {
          clearInterval(timer);
          timers.current.delete(timer);
          operationTimers.current.delete(op.id);
          locks.current.delete(op.id);
          if (op.id === "auto-run") scheduledRun.current = false;
          // Conditions can change mid-run, such as the emulator disconnecting.
          const late = validateOperation(op, stateRef.current);
          if (late) {
            setJobs((j) => ({
              ...j,
              [op.id]: { progress: 100, stage: "Failed", detail: late, status: "failed" },
            }));
            log(op, "Failed", late);
            return;
          }
          const detail = `Demo completed. ${op.success ?? "Eligible targets verified."} No changes were made to your PC.`;
          setJobs((j) => ({
            ...j,
            [op.id]: {
              progress: 100,
              stage: "Completed",
              detail,
              status: "completed",
              note: op.success ?? "Demo only · PC unchanged",
              ...scope,
            },
          }));
          log(op, "Completed", detail);
          try {
            done?.();
          } catch {
            setJobs((j) => ({
              ...j,
              [op.id]: {
                progress: 100,
                stage: "Failed",
                detail: "The demo result could not be applied. Please try again.",
                status: "failed",
              },
            }));
            log(op, "Failed", "Result could not be applied.");
          }
        } else
          setJobs((j) => ({
            ...j,
            [op.id]: {
              progress,
              stage: progress < 40 ? "Validating" : "Running",
              detail: progress < 40 ? "Validating targets" : "Applying simulated changes",
              status: "running",
              ...scope,
            },
          }));
      }, 350);
      timers.current.add(timer);
      operationTimers.current.set(op.id, timer);
    },
    [log, refreshSystemInfo, refreshAutoState],
  );
  const run = useCallback(
    (op: Operation, done?: () => void, payload?: unknown, onResult?: (res: unknown) => void) => {
      if (locks.current.has(op.id)) return;
      if (!isDesktopApp()) {
        const error = validateOperation(op, stateRef.current);
        if (error) {
          execute({ op });
          return;
        }
      }
      const request: Request = {
        op,
        ...(done ? { done } : {}),
        ...(payload !== undefined ? { payload } : {}),
        ...(onResult ? { onResult } : {}),
      };
      if (requiresConfirmation(op.risk)) {
        opener.current = document.activeElement as HTMLElement | null;
        setPending(request);
      } else execute(request);
    },
    [execute],
  );
  const autoBusy = jobs["auto-run"]?.status === "running";
  useEffect(() => {
    if (isDesktopApp()) return;
    const current = stateRef.current;
    if (!hydrated || !canRunAuto(current, autoBusy)) {
      if (
        scheduledRun.current &&
        (!current.auto.enabled || current.auto.paused) &&
        locks.current.has("auto-run")
      ) {
        const timer = operationTimers.current.get("auto-run");
        if (timer) {
          clearInterval(timer);
          timers.current.delete(timer);
          operationTimers.current.delete("auto-run");
        }
        locks.current.delete("auto-run");
        scheduledRun.current = false;
        setJobs((j) => {
          const copy = { ...j };
          delete copy["auto-run"];
          return copy;
        });
      }
      if (current.auto.next) setState((s) => ({ ...s, auto: { ...s.auto, next: "" } }));
      return;
    }
    const due = new Date(Date.now() + current.auto.interval * 1000).toISOString();
    setState((s) => ({ ...s, auto: { ...s.auto, next: due } }));
    const timer = setInterval(() => {
      if (!canRunAuto(stateRef.current, locks.current.has("auto-run"))) return;
      scheduledRun.current = true;
      execute({
        op: {
          id: "auto-run",
          name: "Auto Optimization",
          description: "Selected low-risk maintenance tasks",
          risk: "Low",
          group: "Automation",
        },
        done: () =>
          setState((s) => ({
            ...s,
            score: Math.min(99, s.score + 1),
            auto: { ...s.auto, last: new Date().toISOString(), next: "" },
          })),
      });
    }, current.auto.interval * 1000);
    return () => clearInterval(timer);
  }, [
    hydrated,
    state.auto.enabled,
    state.auto.paused,
    state.auto.interval,
    state.auto.tasks.length,
    autoBusy,
    execute,
  ]);
  const dismiss = useCallback(
    (id: string) =>
      setJobs((j) => {
        const copy = { ...j };
        delete copy[id];
        return copy;
      }),
    [],
  );
  const reset = useCallback(() => {
    timers.current.forEach((timer) => clearInterval(timer));
    timers.current.clear();
    operationTimers.current.clear();
    scheduledRun.current = false;
    locks.current.clear();
    setJobs({});
    setPending(null);
    setState(structuredClone(initialState));
    if (isDesktopApp()) {
      void refreshSettings();
      void refreshAutoState();
      void refreshSystemInfo();
    }
  }, [refreshSettings, refreshAutoState, refreshSystemInfo]);
  const desktop: DesktopContextState = useMemo(
    () => ({
      isDesktop: isDesktopApp(),
      connection,
      hardware,
      health,
      autoState,
      refreshSystemInfo,
      refreshAutoState,
      refreshSettings,
      applyAutoSnapshot,
    }),
    [
      connection,
      hardware,
      health,
      autoState,
      refreshSystemInfo,
      refreshAutoState,
      refreshSettings,
      applyAutoSnapshot,
    ],
  );
  const contextValue = useMemo(
    () => ({ state, update, jobs, run, dismiss, hydrated, reset, desktop }),
    [state, update, jobs, run, dismiss, hydrated, reset, desktop],
  );
  return (
    <Context.Provider value={contextValue}>
      <TelemetryProvider>{children}</TelemetryProvider>
      <Dialog
        open={!!pending}
        onOpenChange={(open) => {
          if (!open) setPending(null);
        }}
      >
        <DialogContent
          className="confirmation"
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            opener.current?.focus();
          }}
        >
          <div className="modal-icon">
            <ShieldAlert size={25} />
          </div>
          <DialogTitle>Confirm {pending?.op.name}</DialogTitle>
          <DialogDescription>
            {desktop.isDesktop
              ? `This is a ${pending?.op.risk.toLowerCase()}-risk Windows operation. Review the affected targets before continuing.`
              : `This is a simulated ${pending?.op.risk.toLowerCase()}-risk operation. Review the affected demo targets before continuing.`}
          </DialogDescription>
          <div className="confirmation-info">
            <b>{pending?.op.name}</b>
            <p>{pending?.op.description}</p>
            {pending?.op.details ? (
              <dl className="confirmation-details">
                {pending.op.details.map(([k, v]) => (
                  <div key={k}>
                    <dt>{k}</dt>
                    <dd>{v}</dd>
                  </div>
                ))}
              </dl>
            ) : (
              <p>
                {desktop.isDesktop
                  ? `Affected targets: eligible ${pending?.op.group.toLowerCase()} settings.`
                  : `Affected targets: eligible simulated ${pending?.op.group.toLowerCase()} settings.`}
              </p>
            )}
            <p>
              {pending?.op.warning ??
                (pending?.op.risk === "High"
                  ? "Warning: this operation could disable critical protections or remove applications on a real PC."
                  : "Some settings may affect application behavior. A recovery record is recommended.")}
            </p>
            <span className="green">
              <ShieldCheck size={14} />{" "}
              {desktop.isDesktop
                ? "Protected by SafetyKernel · Transactional backup active."
                : "No actual Windows changes will occur."}
            </span>
          </div>
          <div className="actions">
            <button onClick={() => setPending(null)}>Cancel</button>
            <button
              className={pending?.op.danger ? "danger" : "primary"}
              onClick={() => {
                if (pending) execute(pending);
                setPending(null);
              }}
            >
              {pending?.op.confirmLabel ?? "Confirm operation"}
            </button>
          </div>
        </DialogContent>
      </Dialog>
    </Context.Provider>
  );
}
export function RunButton({
  op,
  label = "Optimize",
  done,
  disabled = false,
  showResult = false,
  optimization = false,
  payload,
  onResult,
}: {
  op: Operation;
  label?: ReactNode;
  done?: () => void;
  disabled?: boolean;
  showResult?: boolean;
  /** Chooses optimization wording, never invents measurable progress. */
  optimization?: boolean;
  payload?: unknown;
  onResult?: (res: unknown) => void;
}) {
  const { jobs, run, desktop } = useDemo();
  const job = jobs[op.id];
  const [flash, setFlash] = useState<"completed" | "failed" | null>(null);
  useEffect(() => {
    if (!job || job.status === "running") {
      setFlash(null);
      return;
    }
    setFlash(job.status);
    const timer = setTimeout(() => setFlash(null), 2400);
    return () => clearTimeout(timer);
  }, [job]);
  const running = job?.status === "running";
  const phase = running ? "running" : (flash ?? "ready");
  const rawAction = optimization
    ? { running: "Demo optimizing…", completed: "Demo optimized", refresh: false }
    : actionFeedback(op.name);
  const action = desktop.isDesktop
    ? {
        ...rawAction,
        running: rawAction.running.replace(/\s*demo\s*/gi, " ").trim(),
        completed: rawAction.completed.replace(/\s*demo\s*/gi, " ").trim(),
      }
    : rawAction;
  // All states share one grid cell and reserve their space before the run starts.
  const states = [
    {
      id: "ready",
      content: (
        <>
          {label}
          {action.refresh ? (
            <RotateCw size={14} aria-hidden="true" />
          ) : (
            <ArrowUpRight size={14} aria-hidden="true" />
          )}
        </>
      ),
    },
    {
      id: "running",
      content: (
        <>
          {action.refresh ? (
            <RotateCw size={14} className="action-spin" aria-hidden="true" />
          ) : (
            <span className="spinner" aria-hidden="true" />
          )}
          {action.running}
        </>
      ),
    },
    {
      id: "completed",
      content: (
        <>
          <Check size={14} aria-hidden="true" />
          {action.completed}
        </>
      ),
    },
    {
      id: "failed",
      content: (
        <>
          <X size={14} aria-hidden="true" />
          {desktop.isDesktop ? "Failed" : "Demo failed"}
        </>
      ),
    },
  ];
  return (
    <div className={`execution ${showResult ? "show-result" : ""}`}>
      <button
        type="button"
        className={`operation-button ${optimization ? "" : "action-button"}`}
        data-interaction={optimization ? "optimization" : "action"}
        data-testid={`operation-${op.id}`}
        data-state={phase}
        disabled={running || disabled}
        aria-busy={running}
        title={job?.status === "failed" ? job.detail : op.name}
        onClick={() => run(op, done, payload, onResult)}
      >
        <span className="operation-states">
          {states.map((state) => (
            <span key={state.id} data-active={state.id === phase} aria-hidden={state.id !== phase}>
              {state.content}
            </span>
          ))}
        </span>
      </button>
      <div className={`result-line ${job?.status === "failed" ? "warning" : ""}`} role="status">
        {job?.status === "completed" ? job.note : job?.status === "failed" ? job.detail : ""}
      </div>
    </div>
  );
}

/** Cleanup, removal, disable and read-only check operations are not optimizations, wherever they are listed. */
export const isOptimization = (op: Operation) =>
  !/^(tool|bulk)-/.test(op.id) && !/clean|debloat|disable|bios safe/i.test(op.name);

/** Short, purpose-specific demo feedback, without timer-derived percentages. */
function actionFeedback(name: string) {
  // Leading verbs come first: the rest of these names is a record or plan name.
  if (/^restore/i.test(name))
    return { running: "Demo restoring…", completed: "Demo restored", refresh: false };
  if (/^activate/i.test(name))
    return { running: "Demo activating…", completed: "Demo activated", refresh: false };
  if (/^create power plan/i.test(name))
    return { running: "Demo creating…", completed: "Demo plan created", refresh: false };
  if (/^list/i.test(name))
    return { running: "Demo listing…", completed: "Demo list ready", refresh: false };
  if (/schedule/i.test(name))
    return { running: "Demo scheduling…", completed: "Demo scheduled", refresh: false };
  if (/debloat/i.test(name))
    return { running: "Demo debloating…", completed: "Demo debloated", refresh: false };
  if (/updates/i.test(name))
    return { running: "Checking updates…", completed: "Demo check done", refresh: false };
  if (/scan|health check|diagnostic/i.test(name))
    return { running: "Demo scanning…", completed: "Demo scan done", refresh: false };
  if (/refresh/i.test(name))
    return { running: "Refreshing…", completed: "Demo refreshed", refresh: true };
  if (/backup/i.test(name))
    return { running: "Demo backing up…", completed: "Demo backup saved", refresh: false };
  if (/restart adb/i.test(name))
    return { running: "Restarting demo ADB…", completed: "Demo ADB restarted", refresh: false };
  if (/connect/i.test(name))
    return { running: "Demo connecting…", completed: "Demo connected", refresh: false };
  if (/detect emulator/i.test(name))
    return { running: "Demo detecting…", completed: "Demo detected", refresh: false };
  if (/report/i.test(name))
    return { running: "Generating report…", completed: "Demo report ready", refresh: false };
  if (/dns/i.test(name))
    return { running: "Demo flushing DNS…", completed: "Demo DNS flushed", refresh: false };
  if (/delete|uninstall/i.test(name))
    return { running: "Demo removing…", completed: "Demo removed", refresh: false };
  if (/disable/i.test(name))
    return { running: "Demo disabling…", completed: "Demo disabled", refresh: false };
  if (/clean|cache/i.test(name))
    return { running: "Demo cleaning…", completed: "Demo cleanup done", refresh: false };
  if (/network|winsock/i.test(name))
    return { running: "Demo network reset…", completed: "Demo reset done", refresh: false };
  if (/restart|reboot/i.test(name))
    return { running: "Demo restarting…", completed: "Demo restart done", refresh: false };
  if (/repair|checker|bios safe/i.test(name))
    return { running: "Demo checking…", completed: "Demo check done", refresh: false };
  return { running: "Demo applying…", completed: "Demo action done", refresh: false };
}
