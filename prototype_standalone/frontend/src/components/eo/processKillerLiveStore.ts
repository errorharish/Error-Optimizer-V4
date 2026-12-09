// AI Process Killer live state: reads the backend over WebView2 and never changes Windows.
// Connected contracts: ai-process-killer:get-status (poll + manual sync), the
// ai-process-killer:status-changed push event, and the documented read-only
// ai-process-killer:get-sessions / get-audit-logs (marked unavailable when the host rejects them).
// enforce-universal-lifecycle and explicit-stop are backend-owned and are never sent from here.
import { useSyncExternalStore } from "react";
import { sendHostRequest, subscribeHostEvent } from "@/lib/eo/hostRpc";
import { isDesktopApp } from "@/lib/eo/nativeBridge";
import {
  normalizeAuditEvents, normalizeSessions, normalizeStatus, type PkAuditEvent, type PkSession, type PkStatus,
} from "@/lib/eo/processKillerLive";

export type PkPhase = "idle" | "loading" | "ready" | "disconnected" | "error";
export type ContractState = "connected" | "unavailable" | "pending";
export interface PkLiveState {
  phase: PkPhase;
  status: PkStatus | null;
  sessions: PkSession[] | null;
  audit: PkAuditEvent[] | null;
  lastSyncAt: number | null;
  error: string | null;
  syncing: boolean;
  contracts: { status: ContractState; sessions: ContractState; audit: ContractState; push: ContractState };
}

const INITIAL: PkLiveState = {
  phase: "idle", status: null, sessions: null, audit: null, lastSyncAt: null, error: null, syncing: false,
  contracts: { status: "pending", sessions: "pending", audit: "pending", push: "pending" },
};
let state: PkLiveState = INITIAL;
const listeners = new Set<() => void>();
const set = (patch: Partial<PkLiveState>) => { state = { ...state, ...patch }; listeners.forEach((l) => l()); };
const msg = (e: unknown) => (e instanceof Error ? e.message : String(e));
export const NOT_CONNECTED = "Windows desktop host is not connected.";

let inflight: Promise<void> | null = null;

/** One read of the backend. Keeps the last good status when a later read fails. */
export function syncProcessKiller(): Promise<void> {
  if (inflight) return inflight;
  if (!isDesktopApp()) {
    set({ phase: "disconnected", error: NOT_CONNECTED, contracts: { status: "unavailable", sessions: "unavailable", audit: "unavailable", push: "unavailable" } });
    return Promise.resolve();
  }
  set({ syncing: true, phase: state.status ? state.phase : "loading" });
  inflight = (async () => {
    try {
      const raw = await sendHostRequest<unknown>("ai-process-killer:get-status", undefined, 15000);
      const status = normalizeStatus(raw);
      if (!status) throw new Error("The backend reply was not a lifecycle status.");
      const [sessions, audit] = await Promise.allSettled([
        sendHostRequest<unknown>("ai-process-killer:get-sessions", undefined, 10000),
        sendHostRequest<unknown>("ai-process-killer:get-audit-logs", { limit: 50 }, 10000),
      ]);
      const s = sessions.status === "fulfilled" ? normalizeSessions(sessions.value) : null;
      const a = audit.status === "fulfilled" ? normalizeAuditEvents(audit.value) : null;
      set({
        phase: "ready", status, sessions: s, audit: a, lastSyncAt: Date.now(), error: null,
        contracts: { ...state.contracts, status: "connected", sessions: s ? "connected" : "unavailable", audit: a ? "connected" : "unavailable" },
      });
    } catch (e) {
      set({ phase: isDesktopApp() ? "error" : "disconnected", error: msg(e), contracts: { ...state.contracts, status: "unavailable" } });
    } finally {
      inflight = null;
      set({ syncing: false });
    }
  })();
  return inflight;
}

/** Push updates: any status-changed event triggers one fresh read of the full status. */
let pushRefs = 0;
let unsubscribePush: (() => void) | null = null;
export function attachProcessKillerPush(): () => void {
  if (pushRefs++ === 0) {
    if (isDesktopApp()) {
      unsubscribePush = subscribeHostEvent<Record<string, unknown>>("event", (m) => {
        if (m["event"] === "ai-process-killer:status-changed") void syncProcessKiller();
      });
      set({ contracts: { ...state.contracts, push: "connected" } });
    }
  }
  return () => {
    if (--pushRefs === 0) { unsubscribePush?.(); unsubscribePush = null; }
  };
}

export function useProcessKillerLive(): PkLiveState {
  return useSyncExternalStore((l) => { listeners.add(l); return () => listeners.delete(l); }, () => state, () => INITIAL);
}
