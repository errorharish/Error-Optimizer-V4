// Persistent, operation-scoped store for inline card optimization execution.
// Preserves state across rerenders and navigation, prevents duplicate submissions,
// and isolates events by operationId + runToken so stale events never update the wrong card.
import { useSyncExternalStore } from "react";

export type InlineExecutionPhase =
  | "idle"
  | "starting"
  | "optimizing"
  | "verifying"
  | "completed"
  | "partial"
  | "failed"
  | "cancelled";

export interface InlineExecutionCounts {
  succeeded: number;
  skipped: number;
  failed: number;
  unverified: number;
}

export interface InlineExecutionState {
  operationId: string;
  categoryId: string;
  phase: InlineExecutionPhase;
  runToken: number;
  statusText: string;
  currentOperation?: string | undefined;
  percent: number | null;
  completed: number | null;
  total: number | null;
  counts?: InlineExecutionCounts | undefined;
  summary?: string | undefined;
  verification?: string | undefined;
  skipReason?: string | undefined;
  error?: string | undefined;
}

const IDLE_CACHE = new Map<string, InlineExecutionState>();
const states = new Map<string, InlineExecutionState>();
const listeners = new Set<() => void>();
let nextToken = 1;

function emit() {
  for (const fn of listeners) fn();
}

function idleFor(operationId: string, categoryId = "other"): InlineExecutionState {
  let s = IDLE_CACHE.get(operationId);
  if (!s) {
    s = {
      operationId,
      categoryId,
      phase: "idle",
      runToken: 0,
      statusText: "",
      percent: null,
      completed: null,
      total: null,
    };
    IDLE_CACHE.set(operationId, s);
  }
  return s;
}

export function isInlineActive(phase: InlineExecutionPhase): boolean {
  return phase === "starting" || phase === "optimizing" || phase === "verifying";
}

export function getInlineExecution(operationId: string, categoryId = "other"): InlineExecutionState {
  return states.get(operationId) ?? idleFor(operationId, categoryId);
}

/** Begins an inline execution for `operationId`. Returns null if already running (prevents duplicates). */
export function beginInlineExecution(
  operationId: string,
  categoryId: string,
  statusText = "Starting...",
  total: number | null = null,
): number | null {
  const current = states.get(operationId);
  if (current && isInlineActive(current.phase)) return null;
  const runToken = nextToken++;
  states.set(operationId, {
    operationId,
    categoryId,
    phase: "starting",
    runToken,
    statusText,
    percent: null,
    completed: null,
    total,
  });
  emit();
  return runToken;
}

/** Updates an active run only if `runToken` matches (ignores stale events from prior runs). */
export function updateInlineExecution(
  operationId: string,
  runToken: number,
  patch: Partial<Omit<InlineExecutionState, "operationId" | "categoryId" | "runToken">>,
): boolean {
  const current = states.get(operationId);
  if (!current || current.runToken !== runToken) return false;
  states.set(operationId, { ...current, ...patch });
  emit();
  return true;
}

export function resetInlineExecution(operationId: string): void {
  if (!states.has(operationId)) return;
  states.delete(operationId);
  emit();
}

export function clearAllInlineExecutions(): void {
  if (states.size === 0) return;
  states.clear();
  emit();
}

export function useInlineExecution(operationId: string, categoryId = "other"): InlineExecutionState {
  return useSyncExternalStore(
    (cb) => {
      listeners.add(cb);
      return () => { listeners.delete(cb); };
    },
    () => getInlineExecution(operationId, categoryId),
    () => idleFor(operationId, categoryId),
  );
}