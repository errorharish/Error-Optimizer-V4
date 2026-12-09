// Normalizes a desktop-service reply into an honest outcome for user feedback (non-visual).

export type HostOutcomeTone = "success" | "warning" | "error";

export interface HostOutcome {
  /** "error" when the service reported failure, "warning" when part of the work failed or was skipped. */
  tone: HostOutcomeTone;
  /** Message supplied by the service, if any. Never invented. */
  message: string | undefined;
  /** Counts only when the service reported them; undefined means "not reported". */
  done: number | undefined;
  failed: number | undefined;
  skipped: number | undefined;
}

function pick(r: Record<string, unknown>, ...keys: string[]): unknown {
  for (const k of keys) if (r[k] !== undefined && r[k] !== null) return r[k];
  return undefined;
}
function num(v: unknown): number | undefined {
  const n = typeof v === "number" ? v : typeof v === "string" && v.trim() !== "" ? Number(v) : NaN;
  return Number.isFinite(n) ? n : undefined;
}

/**
 * success === false → error. Reported failures → warning (or error when nothing succeeded).
 * A reply without a success flag counts as completed because the service returned without error,
 * but counts the service did not report stay undefined instead of being assumed.
 */
export function readHostOutcome(raw: unknown, doneKeys: string[] = ["deletedCount", "DeletedCount"]): HostOutcome {
  const r = raw && typeof raw === "object" ? (raw as Record<string, unknown>) : {};
  const success = pick(r, "success", "Success");
  const msgRaw = pick(r, "message", "Message", "reason", "Reason");
  const message = typeof msgRaw === "string" && msgRaw.trim() ? msgRaw.trim() : undefined;
  const done = num(pick(r, ...doneKeys));
  const failed = num(pick(r, "failedCount", "FailedCount"));
  const skipped = num(pick(r, "skippedCount", "SkippedCount"));
  let tone: HostOutcomeTone = "success";
  if (success === false) tone = "error";
  else if ((failed ?? 0) > 0) tone = done === 0 ? "error" : "warning";
  return { tone, message, done, failed, skipped };
}
