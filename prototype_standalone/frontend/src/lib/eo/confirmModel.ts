// Pure rules for the universal optimization confirmation popup. No IPC, no timers:
// every operation shown comes from the originating page's real selection.

export type ConfirmRisk = "SAFE" | "LOW" | "MEDIUM" | "HIGH" | "PROTECTED" | "UNKNOWN";

export interface ConfirmOperation {
  /** Original operation ID; passed through unchanged to the execution request. */
  id: string;
  name: string;
  category?: string | undefined;
  risk?: ConfirmRisk | string | undefined;
  /** False when the page knows this row will be skipped or is blocked. Defaults to eligible. */
  eligible?: boolean | undefined;
  /** Why a row is blocked, when known. */
  blockedReason?: string | undefined;
  description?: string | undefined;
  restart?: boolean | undefined;
}

export interface ConfirmSummary {
  total: number;
  eligible: number;
  blocked: number;
  low: number;
  medium: number;
  high: number;
  /** Rows whose risk the page did not report. */
  unknown: number;
  restart: number;
}

function riskOf(op: ConfirmOperation): "low" | "medium" | "high" | "unknown" {
  const r = String(op.risk ?? "").toUpperCase();
  if (r === "SAFE" || r === "LOW") return "low";
  if (r === "MEDIUM") return "medium";
  if (r === "HIGH" || r === "PROTECTED") return "high";
  return "unknown";
}

export function summarizeConfirm(ops: readonly ConfirmOperation[]): ConfirmSummary {
  const s: ConfirmSummary = { total: ops.length, eligible: 0, blocked: 0, low: 0, medium: 0, high: 0, unknown: 0, restart: 0 };
  for (const op of ops) {
    if (op.eligible === false) s.blocked++;
    else s.eligible++;
    s[riskOf(op)]++;
    if (op.restart) s.restart++;
  }
  return s;
}

/** High-risk rows that will actually run (blocked rows never run, so they need no acknowledgement). */
export function highRiskEligible(ops: readonly ConfirmOperation[]): ConfirmOperation[] {
  return ops.filter((op) => op.eligible !== false && riskOf(op) === "high");
}

/**
 * Why Confirm is unavailable, or null when it may be pressed.
 * Order matters: the first unmet condition is the one the user sees.
 */
export function confirmBlockReason(input: {
  eligible: number;
  needsAck: boolean;
  acknowledged: boolean;
  submitted: boolean;
  extra?: string | null | undefined;
}): string | null {
  if (input.submitted) return "Execution has already been requested";
  if (input.extra) return input.extra;
  if (input.eligible <= 0) return "No eligible operations are selected";
  if (input.needsAck && !input.acknowledged) return "Acknowledge the high-risk operations before continuing";
  return null;
}

/** Rows shown before "Show all": large inventories stay compact by default. */
export function previewOperations<T>(ops: readonly T[], expanded: boolean, limit = 6): { shown: T[]; hidden: number } {
  if (expanded || ops.length <= limit) return { shown: [...ops], hidden: 0 };
  return { shown: ops.slice(0, limit), hidden: ops.length - limit };
}

/**
 * One-shot gate for the Confirm button: the first call wins, later calls are ignored until reset.
 * Prevents a double click from sending two execution requests.
 */
export function createConfirmGate() {
  let used = false;
  return {
    tryEnter(): boolean {
      if (used) return false;
      used = true;
      return true;
    },
    reset() { used = false; },
    get used() { return used; },
  };
}
