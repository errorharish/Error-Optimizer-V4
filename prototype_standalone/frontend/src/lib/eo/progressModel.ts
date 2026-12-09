// Pure rules for the universal optimization progress popup. No IPC, no timers:
// every value shown comes from the workflow that owns the execution.
import { countResults, runStatus, type ExecutionResult } from "./executionResult";

export type ProgressStatus =
  | "Initializing"
  | "Analyzing"
  | "Preparing"
  | "Running"
  | "Verifying"
  | "Completed"
  | "Completed with warnings"
  | "Failed"
  | "Cancelled";

export type StageKey = "analysis" | "eligibility" | "safety" | "preparation" | "execution" | "verification" | "completed";
export type StageState = "pending" | "active" | "completed" | "skipped" | "failed";
export interface ProgressStage { key: StageKey; label: string; state: StageState }

export const STAGE_LABELS: Record<StageKey, string> = {
  analysis: "System Analysis",
  eligibility: "Eligibility Assessment",
  safety: "Safety Validation",
  preparation: "Preparation",
  execution: "Optimization Execution",
  verification: "Post-Execution Verification",
  completed: "Completed",
};
const ORDER: StageKey[] = ["analysis", "eligibility", "safety", "preparation", "execution", "verification", "completed"];

export function isTerminal(status: ProgressStatus): boolean {
  return status === "Completed" || status === "Completed with warnings" || status === "Failed" || status === "Cancelled";
}

/**
 * Build the stage timeline for the stages a workflow actually supports.
 * Stages before the active one are completed (or skipped when listed), the active stage
 * reflects failure/cancellation, later stages stay pending. "Completed" only turns
 * completed once the workflow reports a successful terminal status.
 */
export function buildStages(
  available: readonly StageKey[],
  active: StageKey | null,
  status: ProgressStatus,
  skipped: readonly StageKey[] = [],
): ProgressStage[] {
  // Order follows the workflow (e.g. APEX validates safety before eligibility rechecks).
  const keys = available.filter((k, i) => ORDER.includes(k) && available.indexOf(k) === i);
  const success = status === "Completed" || status === "Completed with warnings";
  const activeIdx = success ? keys.length - 1 : active ? keys.indexOf(active) : -1;
  return keys.map((key, i) => {
    let state: StageState;
    if (success) state = skipped.includes(key) ? "skipped" : "completed";
    else if (i < activeIdx) state = skipped.includes(key) ? "skipped" : "completed";
    else if (i === activeIdx) state = status === "Failed" ? "failed" : status === "Cancelled" ? "skipped" : "active";
    else state = status === "Cancelled" || status === "Failed" ? "skipped" : "pending";
    return { key, label: STAGE_LABELS[key], state };
  });
}

/** Reported progress only: null when the workflow has not reported counts; never 100 before completion. */
export function progressPercent(completed: number | null | undefined, total: number | null | undefined, status: ProgressStatus): number | null {
  if (status === "Completed" || status === "Completed with warnings") return 100;
  if (completed == null || !total || total <= 0) return null;
  return Math.max(0, Math.min(99, Math.floor((completed / total) * 100)));
}

/** Terminal status from a real execution result; never inferred as success without operations. */
export function statusFromResult(result: ExecutionResult, cancelled = false): ProgressStatus {
  if (cancelled) return "Cancelled";
  const s = runStatus(result);
  if (s === "FAILED") return "Failed";
  if (s === "CANCELLED") return "Cancelled";
  const c = countResults(result.operations);
  if (result.error || c.failed > 0 || c.unverified > 0 || s === "PARTIAL" || s === "UNVERIFIED" || s === "DEFERRED") return "Completed with warnings";
  return "Completed";
}

/** Closing is always safe after completion; while running only when the workflow keeps going in the background. */
export function canClose(status: ProgressStatus, continuesInBackground: boolean): boolean {
  return isTerminal(status) || continuesInBackground;
}

export type DetailStatus = "completed" | "pending" | "skipped" | "failed" | "unverified";
export interface ExecutionDetailRow {
  id: string;
  name: string;
  status: DetailStatus;
  stage?: string | undefined;
  resultLabel?: string | undefined;
  beforeState?: string | undefined;
  afterState?: string | undefined;
  readbackVerified?: boolean | undefined;
  failureReason?: string | undefined;
  message?: string | undefined;
  verification?: string | undefined;
  detail?: string | undefined;
}

export function formatExecutionResultLabel(status: DetailStatus, canonicalStatus?: string, stage?: string): string {
  const canon = (canonicalStatus ?? stage ?? "").toUpperCase();
  if (canon === "QUEUED") return "Queued";
  if (canon === "STARTING") return "Starting";
  if (canon === "RUNNING") return "Running";
  if (canon === "VERIFYING") return "Verifying";
  if (canon === "ALREADY_OPTIMIZED" || canon === "ALREADY_OPTIMAL" || canon === "ALREADYCOMPLETED") return "Already Optimal";
  if (canon === "REQUIRES_ADMIN" || canon === "REQUIRES_ELEVATION" || canon === "REQUIRESADMIN") return "Requires Admin";
  if (canon === "UNSUPPORTED" || canon === "NOT_APPLICABLE" || canon === "NOTAPPLICABLE") return "Unsupported";
  if (canon === "FAILED" || status === "failed") return "Failed";
  if (canon === "SKIPPED" || canon === "SKIPPED_BUSY" || status === "skipped") return "Skipped";
  if (status === "unverified") return "Unverified";
  if (canon === "COMPLETED" || canon === "VERIFIED" || status === "completed") return "Completed";
  return "Pending";
}

/** Per-operation rows for the progress popup's Execution details, straight from the reported result. */
export function detailRowsFromResult(result: ExecutionResult | null | undefined): ExecutionDetailRow[] {
  if (!result) return [];
  return result.operations.map((o, i) => {
    const status: DetailStatus = o.status === "succeeded" ? "completed" : o.status;
    const resultLabel = formatExecutionResultLabel(status, o.canonicalStatus ?? (o.isAlreadyOptimized ? "ALREADY_OPTIMAL" : undefined));
    const row: ExecutionDetailRow = {
      id: `${o.id}-${i}`,
      name: o.title || o.id,
      status,
      resultLabel,
    };
    if (o.canonicalStatus) row.stage = o.canonicalStatus;
    if (o.reason) row.message = o.reason;
    if (o.verification) row.verification = o.verification;
    if (o.detail) row.detail = o.detail;
    return row;
  });
}

/** Rows not yet reported are pending; reported ones take their reported state. */
export function pendingRows(ops: ReadonlyArray<{ id: string; name: string }>, done: ReadonlyMap<string, { status: DetailStatus; message?: string | undefined }>): ExecutionDetailRow[] {
  return ops.map((o) => {
    const d = done.get(o.id);
    const row: ExecutionDetailRow = { id: o.id, name: o.name, status: d?.status ?? "pending" };
    if (d?.message) row.message = d.message;
    return row;
  });
}
