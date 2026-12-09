// Saved Settings & Control Center preferences (startup, AI policies, performance, safety, logs,
// motion), shared by every V3 + V4 page. Themes live in themeStore.
//
// Engine-owned keys (SERVICE_KEYS) are never changed optimistically: a change is sent to the
// engine, read back, and only the read-back value is shown. `useConfigVerification` says whether
// the engine has reported its configuration this session; until it has, the UI must show the
// value as unknown, never the cached or default value.
import { useSyncExternalStore } from "react";
import { toast } from "sonner";
import { hasNativeBackend } from "@/lib/eo/nativeBridge";
import { isBackendConnected, subscribeConnection } from "@/lib/eo/connectionStore";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import {
  DEFAULT_SETTINGS,
  SERVICE_KEYS,
  isStaleReply,
  readBackMismatch,
  restoreDefaults,
  type ConfigVerification,
  type SaveStatus,
  sanitizeSettings,
  type AppSettings,
  type AiFeature,
  type SettingsCategory,
  type Suite,
} from "@/lib/eo/settings";

export const SETTINGS_KEY = "eo-settings-v1";
let state: AppSettings = DEFAULT_SETTINGS;
let hydrated = false;
let backendHydrated = false;
let connSubAttached = false;
let webviewSubAttached = false;
const listeners = new Set<() => void>();

/* ── Verification: has the engine reported its configuration this session? ── */
let verification: ConfigVerification = "disconnected";
const verifyListeners = new Set<() => void>();
function setVerification(v: ConfigVerification) {
  if (verification === v) return;
  verification = v;
  verifyListeners.forEach((l) => l());
}
export const getConfigVerification = () => verification;
export function useConfigVerification(): ConfigVerification {
  return useSyncExternalStore(
    (l) => {
      hydrate();
      verifyListeners.add(l);
      return () => verifyListeners.delete(l);
    },
    () => verification,
    () => "disconnected" as ConfigVerification,
  );
}

/* ── Save status: every change bumps editSeq; a host reply older than the latest change
 * never overwrites it, and only the latest save decides saved / failed. */
let editSeq = 0;
let saveStatus: { status: SaveStatus; at: number | null; error: string | null } = { status: "idle", at: null, error: null };
const saveListeners = new Set<() => void>();
function setSaveStatus(status: SaveStatus, error: string | null = null) {
  saveStatus = { status, at: status === "saving" ? saveStatus.at : Date.now(), error };
  saveListeners.forEach((l) => l());
}
export function useSettingsSaveStatus() {
  return useSyncExternalStore(
    (l) => {
      saveListeners.add(l);
      return () => saveListeners.delete(l);
    },
    () => saveStatus,
    () => saveStatus,
  );
}

/** Saves to this device; false when storage refused (the value then lasts only this session). */
function persist(next: AppSettings): boolean {
  try {
    window.localStorage.setItem(SETTINGS_KEY, JSON.stringify(next));
    return true;
  } catch {
    return false;
  }
}

/** Applies a configuration the engine reported; this is the only path that marks values verified. */
function applyHostConfig(raw: unknown) {
  const host = sanitizeSettings(raw);
  // Keys this app owns stay as the user set them on this device.
  const next = { ...state };
  for (const k of SERVICE_KEYS) (next as Record<string, unknown>)[k] = host[k];
  state = next;
  persist(state);
  listeners.forEach((l) => l());
  setVerification("verified");
}

function attachWebviewListener() {
  if (webviewSubAttached || typeof window === "undefined") return;
  webviewSubAttached = true;
  window.addEventListener("eo:sync-settings", () => {
    if (hasNativeBackend() || isBackendConnected()) {
      void refreshSettingsFromHost();
    }
  });
  const webview = (window as unknown as { chrome?: { webview?: { addEventListener: (t: string, cb: (e: { data: unknown }) => void) => void } } })?.chrome?.webview;
  if (webview && typeof webview.addEventListener === "function") {
    webview.addEventListener("message", (event: { data: unknown }) => {
      try {
        const raw = typeof event.data === "string" ? JSON.parse(event.data) : event.data;
        if (!raw || typeof raw !== "object") return;
        const msg = raw as Record<string, unknown>;
        if (msg["event"] === "global-config:changed" && msg["config"]) applyHostConfig(msg["config"]);
        else if (msg["event"] === "settings:changed" && msg["settings"]) applyHostConfig(msg["settings"]);
      } catch {}
    });
  }
}

export async function refreshSettingsFromHost(): Promise<boolean> {
  if (!hasNativeBackend() && !isBackendConnected()) return false;
  const seq = editSeq;
  setVerification("checking");
  try {
    const raw = await readHostConfig();
    if (isStaleReply(seq, editSeq)) return false;
    applyHostConfig(raw);
    backendHydrated = true;
    return true;
  } catch {
    backendHydrated = false;
    if (!isStaleReply(seq, editSeq)) setVerification("failed");
    return false;
  }
}

/** Reads the engine configuration (global-config, else the older settings contract if unsupported). */
async function readHostConfig(): Promise<unknown> {
  try {
    const res = await sendHostRequest("global-config:get", undefined, 10000);
    if (res && typeof res === "object") return (res as Record<string, unknown>)["config"] ?? res;
    throw new Error("Empty configuration reply");
  } catch (err) {
    const msg = err instanceof Error ? err.message : "";
    if (!/unknown|unsupported|not found/i.test(msg)) {
      throw err;
    }
    const res = await sendHostRequest("settings:get", undefined, 10000);
    if (res && typeof res === "object") return res;
    throw new Error("The system engine returned no configuration.");
  }
}

function syncSettingsFromHost() {
  if (backendHydrated || (!hasNativeBackend() && !isBackendConnected())) return;
  backendHydrated = true;
  const seq = editSeq;
  setVerification("checking");
  void readHostConfig()
    .then((raw) => {
      if (isStaleReply(seq, editSeq)) return; // a newer change re-reads on its own
      applyHostConfig(raw);
    })
    .catch(() => {
      backendHydrated = false;
      if (isStaleReply(seq, editSeq)) return;
      setVerification("failed");
    });
}

function hydrate() {
  if (typeof window === "undefined") return;
  attachWebviewListener();
  if (!connSubAttached) {
    connSubAttached = true;
    subscribeConnection(() => {
      if (isBackendConnected()) {
        if (verification === "disconnected") setVerification("unchecked");
        syncSettingsFromHost();
      } else if (!hasNativeBackend()) {
        backendHydrated = false;
        setVerification("disconnected");
      }
    });
  }
  if (!hydrated) {
    hydrated = true;
    try {
      const raw = window.localStorage.getItem(SETTINGS_KEY);
      if (raw) state = sanitizeSettings(JSON.parse(raw));
    } catch {
      state = DEFAULT_SETTINGS;
    }
    if ((hasNativeBackend() || isBackendConnected()) && verification === "disconnected") {
      setVerification("unchecked");
    }
  }
  if (hasNativeBackend() || isBackendConnected()) {
    syncSettingsFromHost();
  }
}

function commitLocal(next: AppSettings): boolean {
  state = next;
  const ok = persist(next);
  listeners.forEach((l) => l());
  return ok;
}

const errText = (e: unknown, fallback: string) => (e instanceof Error && e.message ? e.message : fallback);

/** Optional callback registered by autoOptimizeStore so Auto Optimize toggles resolve only after backend scheduler state is read back too. */
let autoOptimizeSyncHook: (() => Promise<void>) | null = null;
export function registerAutoOptimizeSyncHook(fn: (() => Promise<void>) | null) {
  autoOptimizeSyncHook = fn;
}

/** FIFO queue preventing overlapping or out-of-order IPC settings mutations. */
let serviceSaveQueue: Promise<unknown> = Promise.resolve();
function enqueueServiceSave(task: () => Promise<boolean>): Promise<boolean> {
  const run = serviceSaveQueue.catch(() => false).then(task);
  serviceSaveQueue = run;
  return run;
}

/**
 * Sends an engine action, then reads the configuration back. The UI changes only to the
 * read-back value; `expected` lists what the engine should now report.
 */
function sendAndVerify(send: () => Promise<unknown>, expected: () => Partial<AppSettings>): Promise<boolean> {
  return enqueueServiceSave(async () => {
    const seq = ++editSeq;
    setSaveStatus("saving");
    try {
      const res = await send();
      if (res && typeof res === "object" && (res as { success?: unknown }).success === false) {
        const m = (res as { message?: unknown; error?: unknown }).message ?? (res as { error?: unknown }).error;
        throw new Error(typeof m === "string" && m ? m : "The system engine rejected the change.");
      }
    } catch (e) {
      const msg = errText(e, "The system engine did not accept the change.");
      if (!isStaleReply(seq, editSeq)) {
        setSaveStatus("error", msg);
        toast.error("Failed to save setting", { description: msg });
      }
      return false;
    }
    const want = expected();
    let raw: unknown;
    try {
      raw = await readHostConfig();
    } catch (e) {
      if (isStaleReply(seq, editSeq)) return false;
      const msg = `Sent, but the change could not be read back: ${errText(e, "no reply")}`;
      setVerification("failed");
      setSaveStatus("error", msg);
      toast.error("Settings readback failed", { description: msg });
      return false;
    }
    if (isStaleReply(seq, editSeq)) return false;
    applyHostConfig(raw);
    const off = readBackMismatch(want, sanitizeSettings(raw));
    if (off.length) {
      const msg = `The engine reported a different value after saving (${off.join(", ")}).`;
      setSaveStatus("error", msg);
      toast.error("Settings verification mismatch", { description: msg });
      return false;
    }
    if ("autoOptimizationEnabled" in want || "policies" in want) {
      try {
        await autoOptimizeSyncHook?.();
      } catch { }
      if (typeof window !== "undefined") {
        window.dispatchEvent(new CustomEvent("eo:sync-auto-optimize"));
      }
    }
    setSaveStatus("saved");
    return true;
  });
}

function splitPatch(patch: Partial<AppSettings>) {
  const service: Partial<AppSettings> = {};
  const local: Partial<AppSettings> = {};
  for (const [k, v] of Object.entries(patch)) {
    const bucket = (SERVICE_KEYS as readonly string[]).includes(k) ? service : local;
    (bucket as Record<string, unknown>)[k] = v;
  }
  return { service, local };
}

export function setSettings(patch: Partial<AppSettings>): Promise<boolean> {
  hydrate();
  const { service, local } = splitPatch(patch);
  const localOk = Object.keys(local).length ? commitLocal({ ...state, ...local }) : true;
  if (!Object.keys(service).length) {
    if (Object.keys(local).length) {
      if (localOk) setSaveStatus("local");
      else setSaveStatus("error", "This device refused to save the setting; it applies until the app closes.");
    }
    return Promise.resolve(localOk);
  }
  if (!hasNativeBackend()) {
    // No engine: remembered on this device only and shown as unverified everywhere.
    commitLocal({ ...state, ...service });
    ++editSeq;
    setSaveStatus("local");
    return Promise.resolve(false);
  }
  return sendAndVerify(
    () => {
      const payload = service;
      return sendHostRequest("global-config:save", payload, 10000).catch((err) => {
        const msg = err instanceof Error ? err.message : "";
        if (/unknown|unsupported|not found/i.test(msg)) {
          return sendHostRequest("settings:save", payload, 10000);
        }
        throw err;
      });
    },
    () => service,
  );
}

async function hostToggle(
  key: "autoOptimizationEnabled" | "aiOptimizationEnabled",
  type: string,
  extra: (v: boolean) => Partial<AppSettings>,
): Promise<boolean> {
  hydrate();
  const next = !state[key];
  if (!hasNativeBackend()) {
    commitLocal({ ...state, [key]: next, ...extra(next) });
    ++editSeq;
    setSaveStatus("local");
    return state[key];
  }
  let reported: boolean | null = null;
  await sendAndVerify(
    async () => {
      const res = await sendHostRequest<Record<string, unknown>>(type, undefined, 10000);
      if (res && typeof res[key] === "boolean") reported = res[key] as boolean;
      return res;
    },
    () => ({ [key]: reported ?? next }),
  );
  return state[key];
}

export function toggleAutoOptimization(): Promise<boolean> {
  return hostToggle("autoOptimizationEnabled", "global-config:toggle-auto-opt", () => ({}));
}

export function toggleAiOptimization(): Promise<boolean> {
  return hostToggle("aiOptimizationEnabled", "global-config:toggle-ai", (v) => ({ aiEnabled: v }));
}

/** Saves one AI feature preference; the AI master and the other features keep their saved values. */
export function setAiFeature(f: AiFeature, on: boolean) {
  hydrate();
  return setSettings({ aiFeatures: { ...state.aiFeatures, [f]: on } });
}

export function setLastSuite(suite: Suite) {
  hydrate();
  if (state.lastSuite !== suite) commitLocal({ ...state, lastSuite: suite });
}

export function restoreSettingsDefaults() {
  hydrate();
  const defaults = restoreDefaults(state);
  const { service, local } = splitPatch(defaults);
  commitLocal({ ...state, ...local });
  if (!hasNativeBackend()) {
    commitLocal({ ...state, ...service });
    ++editSeq;
    setSaveStatus("local");
    return;
  }
  void sendAndVerify(
    () => sendHostRequest("settings:reset-defaults", undefined, 10000),
    () => service,
  );
}

export function getSettingsSnapshot(): AppSettings {
  hydrate();
  return state;
}

export function subscribeSettings(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useSettings(): AppSettings {
  return useSyncExternalStore(
    (l) => {
      listeners.add(l);
      return () => listeners.delete(l);
    },
    () => {
      hydrate();
      return state;
    },
    () => DEFAULT_SETTINGS,
  );
}

/* ── Open a Settings category from anywhere (e.g. the Live Preview tray's APPEARANCE shortcut).
 * In-memory only: SettingsCenter takes the request when it mounts, or immediately if it is
 * already open. Nothing about the theme draft or Live Preview is touched. */
let requestedCategory: SettingsCategory | null = null;
const categoryListeners = new Set<(c: SettingsCategory) => void>();

export function requestSettingsCategory(c: SettingsCategory) {
  requestedCategory = c;
  categoryListeners.forEach((l) => l(c));
}

/** Returns and clears the pending category request. */
export function takeSettingsCategoryRequest(): SettingsCategory | null {
  const c = requestedCategory;
  requestedCategory = null;
  return c;
}

export function onSettingsCategoryRequest(l: (c: SettingsCategory) => void): () => void {
  categoryListeners.add(l);
  return () => categoryListeners.delete(l);
}
