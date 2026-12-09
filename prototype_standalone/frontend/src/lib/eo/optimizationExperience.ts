// Presentation adapter for existing workflow DTOs; no IPC subscriptions or execution commands.
import { isTerminal, type ExecutionDetailRow, type ProgressStatus } from "./progressModel";

export interface ExperienceCounts {
  succeeded: number;
  skipped: number;
  failed: number;
  unverified?: number | undefined;
  pending?: number | null | undefined;
}

export type ExperienceOutcome = "success" | "skipped" | "partial" | "failed" | "cancelled" | "unverified";

/** Counts are reported by the owner, or counted from individually reported rows. */
export function experienceCounts(counts: ExperienceCounts | null | undefined, rows: readonly ExecutionDetailRow[] | null | undefined): ExperienceCounts | null {
  if (counts) return { ...counts, pending: rows && rows.length > 0 ? rows.filter(r => r.status === "pending").length : counts.pending ?? null };
  if (!rows?.length || rows.every(r => r.status === "pending")) return null;
  const n = (status: ExecutionDetailRow["status"]) => rows.filter(r => r.status === status).length;
  return { succeeded: n("completed"), skipped: n("skipped"), failed: n("failed"), unverified: n("unverified"), pending: n("pending") };
}

/** A terminal label alone never proves verification. Contradictory data wins over success. */
export function experienceOutcome(status: ProgressStatus, counts: ExperienceCounts | null, error?: string | null, completed?: number | null, total?: number | null): ExperienceOutcome {
  if (status === "Cancelled") return "cancelled";
  if (status === "Failed" || error || (counts?.failed ?? 0) > 0) return (counts?.succeeded ?? 0) > 0 ? "partial" : "failed";
  if ((counts?.unverified ?? 0) > 0 || (counts?.pending ?? 0) > 0 || (completed != null && total != null && completed < total)) return "partial";
  if ((counts?.skipped ?? 0) > 0) return "skipped";
  if (status === "Completed with warnings") return counts ? "partial" : "unverified";
  return status === "Completed" && (counts?.succeeded ?? 0) > 0 ? "success" : "unverified";
}

/** Clamp only reported values; never synthesize a final percentage. */
export function experiencePercent(percent: number | null, status: ProgressStatus): number | null {
  if (percent === null || !Number.isFinite(percent)) return null;
  return Math.max(0, Math.min(isTerminal(status) ? 100 : 99, percent));
}