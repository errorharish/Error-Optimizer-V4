// Auto Optimize — scheduler store shared by the Dashboard panel, the Auto Optimize page, and
// the title-bar chip.
import { useEffect, useSyncExternalStore } from "react";
import { toast } from "sonner";
import { hasNativeBackend, isDesktopApp } from "@/lib/eo/nativeBridge";
import { isBackendConnected, reconnectBackend, subscribeConnection } from "@/lib/eo/connectionStore";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { getSettingsSnapshot, refreshSettingsFromHost, registerAutoOptimizeSyncHook, setSettings, subscribeSettings } from "./settingsStore";
import {
  DEFAULT_CONFIG,
  nextRunAt,
  planRun,
  sanitizeConfig,
  summarizeOutcomes,
  taskById,
  validateCustomInterval,
  type AutoConfig,
  type AutoTaskScanInfo,
  type RunSummary,
  type TaskOutcome,
  type Trigger,
} from "@/lib/eo/autoOptimize";

export interface RunItem {
  taskId: string;
  name: string;
  state: "Pending" | "Running" | TaskOutcome;
  status?: string;
  result?: string;
  discovered?: boolean;
  eligible?: boolean;
  started?: boolean;
  completed?: boolean;
  changesApplied?: boolean;
  reclaimedBytes?: number;
  filesDeleted?: number;
  itemsProcessed?: number;
  itemsSkipped?: number;
  beforeState?: string;
  afterState?: string;
  readbackVerified?: boolean;
  failureReason?: string;
  note?: string;
}
export interface ActiveRun {
  id: string | number;
  trigger: Trigger;
  startedAt: number;
  completedTasks: number;
  totalTasks: number;
  currentTaskId: string | null;
  currentTaskName: string | null;
  items: RunItem[];
}
export type HistoryEntry =
  | {
      kind: "run";
      id: number;
      at: number;
      trigger: Trigger;
      summary: RunSummary;
      items: RunItem[];
      durationMs: number;
    }
  | {
      kind: "event";
      id: number;
      at: number;
      title: string;
      detail: string;
      tone: "muted" | "warning" | "cyan";
    };

/** on = app open · background = UI closed, background service keeps scheduling ·
 *  app-closed = UI closed, suspended until next launch · pc-off = Windows shut down. */
export type Power = "on" | "background" | "app-closed" | "pc-off";

export interface AutoState {
  loaded: boolean;
  config: AutoConfig;
  nextAt: number | null;
  /** Remaining time captured when paused, restored on resume. */
  pausedRemaining: number | null;
  lastRunAt: number | null;
  run: ActiveRun | null;
  queued: boolean;
  applying: boolean;
  lastError: string | null;
  schedulerActive: boolean;
  schedulerOwner: string;
  schedulerHeartbeatUtc: number | null;
  suspendedByClose: boolean;
  unavailableFeatures: string[];
  taskScanInfo: Record<string, AutoTaskScanInfo>;
  scanningTasks: boolean;
  pendingRecyclePrompt: boolean;
  lastScheduledRun: HistoryEntry | null;
  lastManualRun: HistoryEntry | null;
  history: HistoryEntry[];
  power: Power;
  /** Simulated only in non-desktop browser preview mode. */
  openBrowsers: string[];
}

const KEY = "eo.autoOptimize.v1";
const HISTORY_MAX = 40;

const INITIAL: AutoState = {
  loaded: false,
  config: DEFAULT_CONFIG,
  nextAt: null,
  pausedRemaining: null,
  lastRunAt: null,
  run: null,
  queued: false,
  applying: false,
  lastError: null,
  schedulerActive: false,
  schedulerOwner: "Stopped",
  schedulerHeartbeatUtc: null,
  suspendedByClose: false,
  unavailableFeatures: [],
  taskScanInfo: {},
  scanningTasks: false,
  pendingRecyclePrompt: false,
  lastScheduledRun: null,
  lastManualRun: null,
  history: [],
  power: "on",
  openBrowsers: [],
};

let state: AutoState = INITIAL;

let settingsSubscribed = false;
function ensureSettingsSubscription() {
  if (settingsSubscribed || typeof window === "undefined") return;
  settingsSubscribed = true;
  subscribeSettings(() => {
    const cur = getSettingsSnapshot();
    if (!hasNativeBackend() && !isDesktopApp() && state.loaded && state.config.enabled !== cur.autoOptimizationEnabled) {
      const nextCfg = { ...state.config, enabled: cur.autoOptimizationEnabled };
      set({
        config: nextCfg,
        nextAt: cur.autoOptimizationEnabled && !state.config.paused ? nextRunAt(Date.now(), nextCfg.intervalMin) : null,
        pausedRemaining: !cur.autoOptimizationEnabled ? null : state.pausedRemaining,
        queued: false,
      });
    }
  });
}
const listeners = new Set<() => void>();
let seq = 1;
let stepTimer: ReturnType<typeof setTimeout> | null = null;
let ticker: ReturnType<typeof setInterval> | null = null;

function set(patch: Partial<AutoState> | ((s: AutoState) => Partial<AutoState>)) {
  state = { ...state, ...(typeof patch === "function" ? patch(state) : patch) };
  if (state.loaded) {
    try {
      const { config, nextAt, pausedRemaining, lastRunAt, history, openBrowsers } = state;
      window.localStorage.setItem(
        KEY,
        JSON.stringify({ config, nextAt, pausedRemaining, lastRunAt, history, openBrowsers }),
      );
    } catch {
      /* storage unavailable — keep in memory */
    }
  }
  listeners.forEach((l) => l());
}

const subscribe = (l: () => void) => {
  listeners.add(l);
  return () => listeners.delete(l);
};

function addHistory(e: HistoryEntry) {
  set((s) => ({ history: [e, ...s.history].slice(0, HISTORY_MAX) }));
}
function event(title: string, detail: string, tone: "muted" | "warning" | "cyan" = "muted") {
  addHistory({ kind: "event", id: seq++, at: Date.now(), title, detail, tone });
}

const scheduling = (s: AutoState) =>
  s.config.enabled && !s.config.paused && (s.power === "on" || s.power === "background");

function formatBytesShort(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "";
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB freed`;
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB freed`;
  return `${Math.max(1, Math.round(bytes / 1024))} KB freed`;
}

function mapBackendTaskState(outStr: string): RunItem["state"] {
  if (outStr === "Running") return "Running";
  if (outStr === "Pending") return "Pending";
  if (outStr === "Skipped") return "Skipped";
  if (outStr === "Failed") return "Failed";
  if (outStr === "Cancelled") return "Cancelled";
  if (outStr === "Not run") return "Not run";
  return "Completed";
}

function mapTaskRecord(o: Record<string, unknown>, id: string, name: string, outStr: string, defaultNote = ""): RunItem {
  const outcome = mapBackendTaskState(outStr) as TaskOutcome;
  const rawBytes = typeof o["bytesReclaimed"] === "number" ? o["bytesReclaimed"] : o["reclaimedBytes"];
  const reclaimedBytes = typeof rawBytes === "number" ? rawBytes : 0;
  const rawFiles = o["filesDeleted"];
  const filesDeleted = typeof rawFiles === "number" ? rawFiles : 0;
  const itemsProcessed = typeof o["itemsProcessed"] === "number" ? o["itemsProcessed"] : filesDeleted;
  const itemsSkipped = typeof o["itemsSkipped"] === "number" ? o["itemsSkipped"] : 0;
  const statusStr = typeof o["status"] === "string" ? o["status"] : "";
  const resultStr = typeof o["result"] === "string" && o["result"] ? o["result"] : statusStr;
  const beforeState = typeof o["beforeState"] === "string" ? o["beforeState"] : "";
  const afterState = typeof o["afterState"] === "string" ? o["afterState"] : "";
  const failureReason = typeof o["failureReason"] === "string" ? o["failureReason"] : "";
  const readbackVerified = typeof o["readbackVerified"] === "boolean" ? o["readbackVerified"] : undefined;
  const changesApplied = typeof o["changesApplied"] === "boolean" ? o["changesApplied"] : undefined;
  const discovered = typeof o["discovered"] === "boolean" ? o["discovered"] : undefined;
  const eligible = typeof o["eligible"] === "boolean" ? o["eligible"] : undefined;
  const started = typeof o["started"] === "boolean" ? o["started"] : undefined;
  const completed = typeof o["completed"] === "boolean" ? o["completed"] : undefined;
  const bytesText = formatBytesShort(reclaimedBytes);
  const reason = typeof o["reason"] === "string" ? o["reason"] : defaultNote;
  const noteText = [reason || failureReason, bytesText].filter(Boolean).join(" · ");
  return {
    taskId: id,
    name,
    state: outcome,
    ...(statusStr ? { status: statusStr } : {}),
    ...(resultStr ? { result: resultStr } : {}),
    ...(discovered !== undefined ? { discovered } : {}),
    ...(eligible !== undefined ? { eligible } : {}),
    ...(started !== undefined ? { started } : {}),
    ...(completed !== undefined ? { completed } : {}),
    ...(changesApplied !== undefined ? { changesApplied } : {}),
    ...(reclaimedBytes > 0 ? { reclaimedBytes } : {}),
    ...(filesDeleted > 0 ? { filesDeleted } : {}),
    ...(itemsProcessed > 0 ? { itemsProcessed } : {}),
    ...(itemsSkipped > 0 ? { itemsSkipped } : {}),
    ...(beforeState ? { beforeState } : {}),
    ...(afterState ? { afterState } : {}),
    ...(readbackVerified !== undefined ? { readbackVerified } : {}),
    ...(failureReason ? { failureReason } : {}),
    ...(noteText ? { note: noteText } : {}),
  };
}

export function mapBackendHistoryEntry(entry: Record<string, unknown>, fallbackId: number): HistoryEntry {
  const rawTasks = Array.isArray(entry["tasks"]) ? entry["tasks"] : [];
  const items: RunItem[] = rawTasks.map((t) => {
    const o = (t && typeof t === "object" ? t : {}) as Record<string, unknown>;
    const id = typeof o["id"] === "string" ? o["id"] : "task";
    const meta = taskById(id);
    const outStr = typeof o["outcome"] === "string" ? o["outcome"] : "Completed";
    return mapTaskRecord(o, id, meta?.name ?? id, outStr);
  });
  const totalBytesRaw = entry["totalReclaimedBytes"];
  const totalReclaimedBytes = typeof totalBytesRaw === "number"
    ? totalBytesRaw
    : items.reduce((sum, item) => sum + (item.reclaimedBytes ?? 0), 0);
  const summary = summarizeOutcomes(items.map((i) => i.state as TaskOutcome), totalReclaimedBytes);
  const rawTs = entry["timestampUtc"];
  const atMs = typeof rawTs === "string" ? Date.parse(rawTs) : Date.now();
  const rawTrig = entry["trigger"];
  const rawDur = entry["durationMs"];
  return {
    kind: "run",
    id: fallbackId,
    at: Number.isFinite(atMs) ? atMs : Date.now(),
    trigger: (typeof rawTrig === "string" ? rawTrig : "Manual") as Trigger,
    summary,
    items,
    durationMs: typeof rawDur === "number" ? rawDur : 0,
  };
}

function mapActiveRun(raw: unknown): ActiveRun | null {
  if (!raw || typeof raw !== "object") return null;
  const r = raw as Record<string, unknown>;
  const rawItems = Array.isArray(r["items"]) ? r["items"] : [];
  const items: RunItem[] = rawItems.map((it) => {
    const o = (it && typeof it === "object" ? it : {}) as Record<string, unknown>;
    const id = typeof o["taskId"] === "string" ? o["taskId"] : "task";
    const meta = taskById(id);
    const outStr = typeof o["state"] === "string" ? o["state"] : "Pending";
    const name = typeof o["name"] === "string" && o["name"] ? o["name"] : (meta?.name ?? id);
    const noteStr = typeof o["note"] === "string" ? o["note"] : "";
    return mapTaskRecord(o, id, name, outStr, noteStr);
  });
  const startedRaw = r["startedAtUtc"];
  const startedMs = typeof startedRaw === "string" ? Date.parse(startedRaw) : Date.now();
  return {
    id: typeof r["runId"] === "string" ? r["runId"] : seq++,
    trigger: (typeof r["trigger"] === "string" ? r["trigger"] : "Manual") as Trigger,
    startedAt: Number.isFinite(startedMs) ? startedMs : Date.now(),
    completedTasks: typeof r["completedTasks"] === "number" ? r["completedTasks"] : items.filter((i) => i.state !== "Pending" && i.state !== "Running").length,
    totalTasks: typeof r["totalTasks"] === "number" ? r["totalTasks"] : items.length,
    currentTaskId: typeof r["currentTaskId"] === "string" ? r["currentTaskId"] : null,
    currentTaskName: typeof r["currentTaskName"] === "string" ? r["currentTaskName"] : null,
    items,
  };
}

function applyBackendSnapshot(snap: unknown) {
  if (!snap || typeof snap !== "object") return;
  const s = snap as Record<string, unknown>;
  const config = sanitizeConfig((s["config"] as Partial<AutoConfig>) ?? state.config);
  const rawHist = Array.isArray(s["history"]) ? s["history"] : [];
  const mappedHist: HistoryEntry[] = rawHist
    .map((h, i) => mapBackendHistoryEntry((h as Record<string, unknown>) ?? {}, rawHist.length - i))
    .slice(0, HISTORY_MAX);
  seq = Math.max(seq, mappedHist.reduce((m, h) => Math.max(m, h.id), 0) + 1);
  const lastSchedRaw = s["lastScheduledRun"];
  const lastManRaw = s["lastManualRun"];
  const lastScheduledRun =
    lastSchedRaw && typeof lastSchedRaw === "object"
      ? mapBackendHistoryEntry(lastSchedRaw as Record<string, unknown>, seq++)
      : mappedHist.find((h) => h.kind === "run" && h.trigger === "Schedule") ?? null;
  const lastManualRun =
    lastManRaw && typeof lastManRaw === "object"
      ? mapBackendHistoryEntry(lastManRaw as Record<string, unknown>, seq++)
      : mappedHist.find((h) => h.kind === "run" && h.trigger === "Manual") ?? null;
  const nextRaw = s["nextRunUtc"];
  const lastRaw = s["lastRunUtc"];
  const hbRaw = s["schedulerHeartbeatUtc"];
  const nextAtMs = typeof nextRaw === "string" ? Date.parse(nextRaw) : null;
  const lastAtMs = typeof lastRaw === "string" ? Date.parse(lastRaw) : null;
  const hbMs = typeof hbRaw === "string" ? Date.parse(hbRaw) : null;
  const suspended = Boolean(s["suspendedByClose"]) || s["status"] === "Suspended";
  const mappedActiveRun = Boolean(s["isRunning"]) ? mapActiveRun(s["activeRun"]) ?? state.run : null;
  const rawUnavail = Array.isArray(s["unavailableFeatures"]) ? s["unavailableFeatures"].filter((x): x is string => typeof x === "string") : [];

  set({
    loaded: true,
    config,
    nextAt: config.enabled && !config.paused && !suspended && nextAtMs && Number.isFinite(nextAtMs) ? nextAtMs : null,
    lastRunAt: lastAtMs && Number.isFinite(lastAtMs) ? lastAtMs : state.lastRunAt,
    queued: Boolean(s["queued"]),
    run: mappedActiveRun,
    schedulerActive: typeof s["schedulerActive"] === "boolean" ? s["schedulerActive"] : (config.enabled && !config.paused),
    schedulerOwner: typeof s["schedulerOwner"] === "string" ? s["schedulerOwner"] : "Unknown",
    schedulerHeartbeatUtc: hbMs && Number.isFinite(hbMs) ? hbMs : state.schedulerHeartbeatUtc,
    suspendedByClose: suspended,
    lastError: typeof s["lastError"] === "string" && s["lastError"] ? s["lastError"] : null,
    unavailableFeatures: rawUnavail,
    power: suspended ? "app-closed" : (config.closeBehavior === "background" && config.enabled ? "background" : "on"),
    lastScheduledRun,
    lastManualRun,
    history: mappedHist.length > 0 || rawHist.length === 0 ? mappedHist : state.history,
  });
}

async function refreshBackendState(): Promise<boolean> {
  if (!hasNativeBackend()) return false;
  try {
    const snap = await sendHostRequest("auto:get-state", undefined, 15000);
    applyBackendSnapshot(snap);
    return true;
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    set({
      schedulerActive: false,
      schedulerOwner: isBackendConnected() ? "Unavailable" : "Disconnected",
      lastError: msg,
    });
    return false;
  }
}

async function scanTasksFromBackend(): Promise<void> {
  if (!hasNativeBackend()) return;
  set({ scanningTasks: true });
  try {
    const res = await sendHostRequest<AutoTaskScanInfo[]>("auto:scan", undefined, 20000);
    if (Array.isArray(res)) {
      const next: Record<string, AutoTaskScanInfo> = {};
      for (const item of res) {
        if (item && typeof item.id === "string") next[item.id] = item;
      }
      set({ taskScanInfo: next, scanningTasks: false });
      return;
    }
  } catch {
    /* preserve prior scan info if scan failed */
  }
  set({ scanningTasks: false });
}

/* ── Run engine ── */
async function startRun(trigger: Trigger, recycleConfirmed = false) {
  if (!hasNativeBackend()) {
    toast.error("Backend connection required", {
      description: "Scheduled and manual Auto Optimize runs require the ERROR OPTIMIZER background service.",
    });
    return;
  }
  if (state.run) return;
  const selectedTasks = planRun(state.config, trigger, new Set<string>());
  if (!selectedTasks.length) {
    event("Run skipped", "No maintenance tasks are selected.", "warning");
    return;
  }

  const runId = `pending-${seq++}`;
  const startedAt = Date.now();
  const pendingItems: RunItem[] = selectedTasks.map((p) => ({
    taskId: p.task.id,
    name: p.task.name,
    state: "Pending",
  }));
  set({
    lastError: null,
    pendingRecyclePrompt: false,
    run: {
      id: runId,
      trigger,
      startedAt,
      completedTasks: 0,
      totalTasks: pendingItems.length,
      currentTaskId: null,
      currentTaskName: "Starting...",
      items: pendingItems,
    },
  });

  try {
    const res = (await sendHostRequest(
      "auto:run-now",
      {
        trigger,
        tasks: state.config.tasks,
        recycleConfirmed,
      },
      120000,
    )) as { entry?: Record<string, unknown>; state?: unknown };

    if (res?.state) applyBackendSnapshot(res.state);

    const mapped = res?.entry ? mapBackendHistoryEntry(res.entry, seq++) : null;

    set({ run: null, queued: false, lastRunAt: Date.now() });
    if (mapped && mapped.kind === "run") {
      if (!res?.state) addHistory(mapped);
      toast(`Auto Optimize · ${mapped.summary.status}`, {
        description: `${mapped.summary.completed} completed · ${mapped.summary.skipped} skipped${mapped.summary.failed ? ` · ${mapped.summary.failed} failed` : ""}.`,
      });
    }
    await scanTasksFromBackend();
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    set({ run: null, queued: false, lastError: msg });
    event("Auto Optimize run failed", msg, "warning");
    toast.error("Auto Optimize failed", { description: msg });
  }
}

function finish(cancelReason?: string) {
  if (stepTimer) clearTimeout(stepTimer);
  stepTimer = null;
  if (hasNativeBackend()) {
    void sendHostRequest("auto:cancel", undefined, 10000).then((snap) => {
      applyBackendSnapshot(snap);
    }).catch((err) => {
      set({ lastError: err instanceof Error ? err.message : String(err) });
    });
  }
  const run = state.run;
  if (!run) return;
  const items: RunItem[] = run.items.map((i) =>
    i.state === "Running"
      ? { ...i, state: "Cancelled", note: cancelReason ?? "Cancelled" }
      : i.state === "Pending"
        ? { ...i, state: "Not run", note: cancelReason ?? "Cancelled before it started" }
        : i,
  );
  const summary = summarizeOutcomes(items.map((i) => i.state as TaskOutcome));
  set({ run: null, queued: false });
  if (!hasNativeBackend()) {
    addHistory({
      kind: "run",
      id: typeof run.id === "number" ? run.id : seq++,
      at: Date.now(),
      trigger: run.trigger,
      summary,
      items,
      durationMs: Date.now() - run.startedAt,
    });
  }
}

let lastPollAt = 0;
function tick() {
  if (!hasNativeBackend()) return;
  if (!isBackendConnected()) return;
  const now = Date.now();
  const s = state;
  // Fast poll when a scheduled run is active or just crossed its scheduled timestamp
  const fastPoll = Boolean(s.run) || (s.config.enabled && !s.config.paused && !s.suspendedByClose && s.nextAt !== null && now >= s.nextAt - 1000);
  const pollIntervalMs = fastPoll ? 1500 : 15000;
  if (now - lastPollAt >= pollIntervalMs) {
    lastPollAt = now;
    void refreshBackendState();
  }
}

/* ── Boot: load persisted state & attach service event listeners ── */
let connSubAttached = false;
let webviewSubAttached = false;
function boot() {
  if (!connSubAttached && typeof window !== "undefined") {
    connSubAttached = true;
    subscribeConnection(() => {
      if (isBackendConnected()) {
        lastPollAt = Date.now();
        void refreshBackendState();
        void scanTasksFromBackend();
      } else if (isDesktopApp()) {
        set({
          run: null,
          applying: false,
          schedulerActive: false,
          schedulerOwner: "Disconnected",
        });
      }
    });
  }
  if (!webviewSubAttached && typeof window !== "undefined") {
    webviewSubAttached = true;
    registerAutoOptimizeSyncHook(async () => {
      if (hasNativeBackend()) await refreshBackendState();
    });
    window.addEventListener("eo:sync-auto-optimize", () => {
      if (hasNativeBackend()) {
        void refreshBackendState();
      }
    });
    const webview = (window as unknown as {
      chrome?: { webview?: { addEventListener: (t: string, cb: (e: { data: unknown }) => void) => void } };
    })?.chrome?.webview;
    if (webview && typeof webview.addEventListener === "function") {
      webview.addEventListener("message", (ev: { data: unknown }) => {
        try {
          const raw = typeof ev.data === "string" ? JSON.parse(ev.data) : ev.data;
          if (!raw || typeof raw !== "object") return;
          const msg = raw as Record<string, unknown>;
          if (msg["event"] === "auto:progress" && msg["state"]) {
            applyBackendSnapshot(msg["state"]);
          } else if (msg["event"] === "global-config:changed" && msg["autoOptState"]) {
            applyBackendSnapshot(msg["autoOptState"]);
          }
        } catch { }
      });
    }
  }
  if (state.loaded || typeof window === "undefined") return;
  if (isDesktopApp()) {
    state = {
      ...INITIAL,
      loaded: false,
    };
  } else {
    let saved: Partial<AutoState> & { config?: Partial<AutoConfig> } = {};
    try {
      saved = JSON.parse(window.localStorage.getItem(KEY) ?? "{}");
    } catch {
      saved = {};
    }
    const config = sanitizeConfig(saved.config);
    const history = Array.isArray(saved.history) ? saved.history.slice(0, HISTORY_MAX) : [];
    seq = history.reduce((m, h) => Math.max(m, h.id), 0) + 1;
    state = {
      ...INITIAL,
      loaded: true,
      config,
      history,
      lastRunAt: typeof saved.lastRunAt === "number" ? saved.lastRunAt : null,
      pausedRemaining: typeof saved.pausedRemaining === "number" ? saved.pausedRemaining : null,
      nextAt: typeof saved.nextAt === "number" ? saved.nextAt : null,
      openBrowsers: Array.isArray(saved.openBrowsers) ? saved.openBrowsers : [],
    };
  }
  listeners.forEach((l) => l());
  if (!ticker) ticker = setInterval(tick, 1000);
  if (hasNativeBackend()) {
    lastPollAt = Date.now();
    void refreshBackendState();
    void scanTasksFromBackend();
  }
}

let autoMutationQueue: Promise<unknown> = Promise.resolve();
function enqueueAutoMutation<T>(task: () => Promise<T>): Promise<T> {
  const next = autoMutationQueue.catch(() => undefined).then(task);
  autoMutationQueue = next;
  return next;
}

function saveAndVerifyWithBackend(nextCfg: AutoConfig): Promise<{ ok: boolean; error?: string }> {
  const cfg = sanitizeConfig(nextCfg);
  const iv = validateCustomInterval(cfg.intervalMin, "minutes");
  if (!iv.ok) {
    set({ lastError: iv.error });
    return Promise.resolve({ ok: false, error: iv.error });
  }
  if (cfg.enabled && !cfg.tasks.length) {
    const err = "Select at least one maintenance task before enabling Auto Optimize.";
    set({ lastError: err });
    return Promise.resolve({ ok: false, error: err });
  }

  if (!hasNativeBackend()) {
    if (isDesktopApp()) {
      const err = "Background scheduler service is disconnected. Reconnect before saving.";
      set({ lastError: err });
      return Promise.resolve({ ok: false, error: err });
    }
    const prev = state.config;
    const resched =
      cfg.enabled &&
      !cfg.paused &&
      (!prev.enabled || prev.intervalMin !== cfg.intervalMin || prev.paused);
    set({
      loaded: true,
      config: cfg,
      lastError: null,
      schedulerActive: cfg.enabled && !cfg.paused,
      schedulerOwner: cfg.enabled ? "Preview" : "Stopped",
      nextAt: cfg.enabled && !cfg.paused ? (resched ? nextRunAt(Date.now(), cfg.intervalMin) : state.nextAt) : null,
      pausedRemaining: cfg.paused ? state.pausedRemaining : null,
    });
    return Promise.resolve({ ok: true });
  }

  return enqueueAutoMutation(async () => {
    set({ applying: true, lastError: null });
    try {
      const res = await sendHostRequest("auto:save-config", cfg, 15000);
      applyBackendSnapshot(res);

      // Explicitly read back both canonical Auto Optimize state & canonical Settings store
      const readOk = await refreshBackendState();
      await refreshSettingsFromHost().catch(() => false);
      if (typeof window !== "undefined") {
        window.dispatchEvent(new CustomEvent("eo:sync-settings"));
      }

      if (!readOk || state.config.enabled !== cfg.enabled) {
        const err = "Backend state verification mismatch after saving Auto Optimize configuration.";
        set({ applying: false, lastError: err });
        return { ok: false, error: err };
      }

      // Config save alone does not prove scheduler is active when enabled
      if (state.config.enabled && !state.config.paused && !state.suspendedByClose && !state.schedulerActive) {
        const err = "Configuration saved, but Windows Service scheduler is unavailable.";
        set({ applying: false, lastError: err });
        return { ok: false, error: err };
      }

      set({ applying: false });
      return { ok: true };
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      await refreshBackendState().catch(() => false);
      set({ applying: false, lastError: msg });
      return { ok: false, error: msg };
    }
  });
}

/* ── Public actions ── */
export const autoOptimize = {
  async saveAndApply(next: AutoConfig): Promise<{ ok: boolean; error?: string }> {
    return saveAndVerifyWithBackend(next);
  },
  async setEnabled(enabled: boolean, baseCfg?: AutoConfig): Promise<{ ok: boolean; error?: string }> {
    const cfg = { ...(baseCfg ?? state.config), enabled, paused: false };
    const r = await saveAndVerifyWithBackend(cfg);
    if (r.ok) {
      if (enabled) {
        toast.success("Auto Optimize enabled", {
          description: `Scheduled every ${cfg.intervalMin} min via background service.`,
        });
      } else {
        toast.info("Auto Optimize disabled");
      }
    } else {
      toast.error(enabled ? "Failed to enable Auto Optimize" : "Failed to disable Auto Optimize", {
        description: r.error ?? "Backend error",
      });
    }
    return r;
  },
  saveConfig(next: AutoConfig) {
    void saveAndVerifyWithBackend(next).then((r) => {
      if (!r.ok && r.error) {
        toast.error("Configuration failed", { description: r.error });
      }
    });
  },
  /** Starts the schedule only (never runs maintenance now). */
  enable(): boolean {
    if (!state.config.tasks.length) {
      toast.error("Auto Optimize could not be enabled", {
        description: "Select at least one maintenance task first.",
      });
      return false;
    }
    const nextCfg = { ...state.config, enabled: true, paused: false };
    if (!hasNativeBackend() && !isDesktopApp()) {
      void setSettings({ autoOptimizationEnabled: true });
      set({
        loaded: true,
        config: nextCfg,
        schedulerActive: true,
        schedulerOwner: "Preview",
        nextAt: nextRunAt(Date.now(), nextCfg.intervalMin),
        pausedRemaining: null,
        lastError: null,
      });
      event("Auto Optimize enabled", "Schedule armed in preview mode.", "cyan");
      return true;
    }
    if (!hasNativeBackend()) {
      const err = "Background service is disconnected.";
      set({ lastError: err });
      toast.error("Auto Optimize unavailable", { description: err });
      return false;
    }
    void autoOptimize.setEnabled(true, nextCfg);
    return true;
  },
  disable() {
    const nextCfg = { ...state.config, enabled: false, paused: false };
    if (!hasNativeBackend() && !isDesktopApp()) {
      void setSettings({ autoOptimizationEnabled: false });
      set({
        loaded: true,
        config: nextCfg,
        schedulerActive: false,
        schedulerOwner: "Stopped",
        nextAt: null,
        pausedRemaining: null,
        queued: false,
      });
      event("Auto Optimize disabled", "No further maintenance is scheduled.");
      return;
    }
    void autoOptimize.setEnabled(false, nextCfg);
  },
  pause() {
    if (!hasNativeBackend()) {
      if (isDesktopApp()) return;
      set((s) => ({
        config: { ...s.config, paused: true },
        pausedRemaining: s.nextAt ? Math.max(0, s.nextAt - Date.now()) : null,
        nextAt: null,
      }));
      return;
    }
    set({ applying: true, lastError: null });
    void sendHostRequest("auto:pause", { paused: true }, 15000)
      .then((snap) => {
        applyBackendSnapshot(snap);
        set({ applying: false });
      })
      .catch((err) => {
        const msg = err instanceof Error ? err.message : String(err);
        set({ applying: false, lastError: msg });
        toast.error("Pause failed", { description: msg });
      });
  },
  resume() {
    if (!hasNativeBackend()) {
      if (isDesktopApp()) return;
      set((s) => ({
        config: { ...s.config, paused: false },
        nextAt: Date.now() + (s.pausedRemaining ?? s.config.intervalMin * 60_000),
        pausedRemaining: null,
      }));
      return;
    }
    set({ applying: true, lastError: null });
    void sendHostRequest("auto:pause", { paused: false }, 15000)
      .then((snap) => {
        applyBackendSnapshot(snap);
        set({ applying: false });
      })
      .catch((err) => {
        const msg = err instanceof Error ? err.message : String(err);
        set({ applying: false, lastError: msg });
        toast.error("Resume failed", { description: msg });
      });
  },
  runNow(recycleConfirmed?: boolean) {
    const needsPrompt =
      recycleConfirmed === undefined &&
      state.config.tasks.includes("recycle-bin") &&
      state.config.recycleConfirm;
    if (needsPrompt) {
      set({ pendingRecyclePrompt: true });
      return;
    }
    void startRun("Manual", Boolean(recycleConfirmed));
  },
  dismissRecyclePrompt() {
    set({ pendingRecyclePrompt: false });
  },
  cancel() {
    finish("Cancelled by you");
  },
  clearHistory() {
    if (!hasNativeBackend()) {
      if (isDesktopApp()) return;
      set({ history: [] });
      return;
    }
    void sendHostRequest("auto:clear-history", undefined, 15000)
      .then(applyBackendSnapshot)
      .catch((err) => toast.error("Clear history failed", { description: err instanceof Error ? err.message : String(err) }));
  },
  refresh() {
    void refreshBackendState();
    void scanTasksFromBackend();
  },
  reconnect() {
    void reconnectBackend().then((ok) => {
      if (ok) {
        void refreshBackendState();
        void scanTasksFromBackend();
      }
    });
  },
  setOpenBrowsers(list: string[]) {
    if (isDesktopApp()) return;
    set({ openBrowsers: list });
  },
  /* Non-desktop browser preview helpers (no-op in desktop mode) */
  simulateLaunch() {
    if (isDesktopApp()) return;
    set({ power: "on" });
  },
  simulateClose() {
    if (isDesktopApp()) return;
    set({ power: "app-closed" });
  },
  simulateWindowsStartup() {
    if (isDesktopApp()) return;
  },
  simulateShutdown() {
    if (isDesktopApp()) return;
  },
};

/** Mount once (in the Shell) so the scheduler starts on page load, whichever page opens first. */
export function useAutoOptimizeBoot() {
  useEffect(() => {
    boot();
    return undefined;
  }, []);
}

export function useAutoOptimize(): AutoState {
  useEffect(() => boot(), []);
  return useSyncExternalStore(
    subscribe,
    () => state,
    () => INITIAL,
  );
}

/* ── 1-second clock for countdowns (only subscribed components re-render) ── */
const clockListeners = new Set<() => void>();
let clock: ReturnType<typeof setInterval> | null = null;
let nowSec = typeof window === "undefined" ? 0 : Math.floor(Date.now() / 1000);
function subscribeClock(l: () => void) {
  clockListeners.add(l);
  if (!clock) {
    const fresh = Math.floor(Date.now() / 1000);
    if (fresh !== nowSec) {
      nowSec = fresh;
      queueMicrotask(l);
    }
    clock = setInterval(() => {
      nowSec = Math.floor(Date.now() / 1000);
      clockListeners.forEach((f) => f());
    }, 1000);
  }
  return () => {
    clockListeners.delete(l);
    if (!clockListeners.size && clock) {
      clearInterval(clock);
      clock = null;
    }
  };
}
/** Current time in ms, refreshed every second; 0 during server render. */
export function useNow() {
  const s = useSyncExternalStore(
    subscribeClock,
    () => nowSec,
    () => 0,
  );
  return s * 1000;
}
