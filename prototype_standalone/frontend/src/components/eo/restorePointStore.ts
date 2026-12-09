// Live Windows System Protection state & verified Windows Restore Points.
// Never trusts cached/localStorage restore-point names without confirming against Windows IPC.
import { useSyncExternalStore } from "react";
import { hasNativeBackend } from "@/lib/eo/nativeBridge";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import type { ProtectionState } from "@/lib/eo/restorePoint";

export type RestoreAvailability = "available" | "unavailable" | "unknown";

export interface RestorePointState {
  verified: boolean;
  checking: boolean;
  availability: RestoreAvailability;
  protection: ProtectionState;
  last: { name: string; at: string; sequenceNumber?: number | undefined } | null;
  pointCount: number;
  reason?: string | undefined;
}

const DEFAULT: RestorePointState = {
  verified: false,
  checking: false,
  availability: "unknown",
  protection: "disabled",
  last: null,
  pointCount: 0,
};

let state: RestorePointState = { ...DEFAULT };
const listeners = new Set<() => void>();
let inFlightQuery: Promise<RestorePointState> | null = null;

function notify() {
  listeners.forEach((l) => l());
}

export function setRestoreState(patch: Partial<RestorePointState>) {
  state = { ...state, ...patch };
  notify();
}

export const getRestoreState = () => state;

export async function refreshRestorePointStatus(force = false): Promise<RestorePointState> {
  if (!hasNativeBackend()) {
    state = { ...DEFAULT, verified: false, availability: "unknown", reason: "Desktop service unavailable" };
    notify();
    return state;
  }
  if (!force && inFlightQuery) return inFlightQuery;

  state = { ...state, checking: true };
  notify();

  inFlightQuery = (async () => {
    try {
      const [statusResp, listResp] = await Promise.all([
        sendHostRequest<{
          isAvailable?: boolean;
          isEnabled?: boolean;
          enabled?: boolean;
          protectionEnabled?: boolean;
          reason?: string;
        }>("restorepoint:status", undefined, 15000),
        sendHostRequest<Array<{
          sequenceNumber?: number;
          SequenceNumber?: number;
          description?: string;
          Description?: string;
          creationTime?: string;
          CreationTime?: string;
          creationTimeDisplay?: string;
          CreationTimeDisplay?: string;
        }>>("restorepoint:list", undefined, 15000).catch(() => []),
      ]);

      const isAvailable = statusResp?.isAvailable !== false;
      const isEnabled = Boolean(statusResp?.isEnabled ?? statusResp?.enabled ?? statusResp?.protectionEnabled);
      const pts = Array.isArray(listResp) ? listResp : [];
      const sorted = [...pts].sort((a, b) => Number(b.sequenceNumber ?? b.SequenceNumber ?? 0) - Number(a.sequenceNumber ?? a.SequenceNumber ?? 0));
      const latest = sorted[0];
      const latestDesc = latest ? String(latest.description ?? latest.Description ?? "").trim() : "";
      const latestTime = latest ? String(latest.creationTimeDisplay ?? latest.CreationTimeDisplay ?? latest.creationTime ?? latest.CreationTime ?? "").trim() : "";
      const latestSeq = latest ? Number(latest.sequenceNumber ?? latest.SequenceNumber ?? 0) : undefined;

      state = {
        verified: true,
        checking: false,
        availability: isAvailable ? "available" : "unavailable",
        protection: !isAvailable ? "blocked" : isEnabled ? "enabled" : "disabled",
        last: latest && latestDesc ? { name: latestDesc, at: latestTime, sequenceNumber: latestSeq } : null,
        pointCount: pts.length,
        reason: statusResp?.reason,
      };
      notify();
      return state;
    } catch (err) {
      state = {
        verified: false,
        checking: false,
        availability: "unavailable",
        protection: "disabled",
        last: null,
        pointCount: 0,
        reason: err instanceof Error ? err.message : "Failed to query Windows System Restore",
      };
      notify();
      return state;
    } finally {
      inFlightQuery = null;
    }
  })();

  return inFlightQuery;
}

export function useRestoreState(): RestorePointState {
  return useSyncExternalStore(
    (l) => {
      listeners.add(l);
      return () => listeners.delete(l);
    },
    getRestoreState,
    () => DEFAULT,
  );
}
