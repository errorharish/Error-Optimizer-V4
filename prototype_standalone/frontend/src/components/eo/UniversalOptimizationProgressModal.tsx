// System A: the compact universal optimization progress popup, plus shared progress parts.
// Purely presentational: the owning workflow supplies status, counts and stages; nothing
// here animates progress on its own or invents results.
import { useState, type ReactNode } from "react";
import { AlertTriangle, Check, ChevronDown, Circle, Minus, X } from "lucide-react";
import { Btn } from "./kit";
import { canClose, isTerminal, type ExecutionDetailRow, type ProgressStage, type ProgressStatus } from "@/lib/eo/progressModel";
export type { ExecutionDetailRow };
import { OptimizationModalFrame } from "./OptimizationModalFrame";
import { experienceCounts } from "@/lib/eo/optimizationExperience";

export interface ProgressCounts { succeeded: number; skipped: number; failed: number; unverified?: number | undefined }
export interface CurrentOperation { name: string; description?: string | undefined; category?: string | undefined; result?: string | undefined }

const TONE: Record<ProgressStatus, "info" | "pos" | "warn" | "err"> = {
  Initializing: "info", Analyzing: "info", Preparing: "info", Running: "info", Verifying: "info",
  Completed: "pos", "Completed with warnings": "warn", Failed: "err", Cancelled: "warn",
};

export function PremiumProgressBar({
  percent, status, label,
}: { percent: number | null; status: ProgressStatus; label: string }) {
  const terminal = isTerminal(status);
  const indeterminate = percent === null && !terminal;
  const state = status === "Failed" ? "failed" : status === "Cancelled" ? "cancelled" : status === "Completed" ? "completed" : status === "Completed with warnings" ? "warn" : "active";
  return (
    <div
      className="eo-upm-bar"
      role="progressbar"
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={percent ?? undefined}
      aria-valuetext={percent === null ? "Progress not yet reported" : `${percent}%`}
      data-indeterminate={indeterminate ? "" : undefined}
      data-state={state}
    >
      <span style={{ width: `${percent ?? 0}%` }} />
    </div>
  );
}

export function StageIcon({ state }: { state: ProgressStage["state"] }) {
  if (state === "completed") return <Check className="h-3 w-3" />;
  if (state === "active") return <Circle className="h-3 w-3" />;
  if (state === "failed") return <X className="h-3 w-3" />;
  if (state === "skipped") return <Minus className="h-3 w-3" />;
  return <Circle className="h-2 w-2" />;
}

export interface ProgressModalProps {
  open: boolean;
  /** Hides the popup. Never cancels the workflow. */
  onClose: () => void;
  title: string;
  subtitle: string;
  icon: ReactNode;
  status: ProgressStatus;
  /** Reported progress only; null when the workflow has not reported counts. */
  percent: number | null;
  completed?: number | null | undefined;
  total?: number | null | undefined;
  operation: CurrentOperation;
  stages: ProgressStage[];
  counts?: ProgressCounts | null | undefined;
  /** True when closing only hides the popup and the workflow keeps running. */
  continuesInBackground?: boolean | undefined;
  /** Present only when the workflow supports cancellation. */
  onCancel?: (() => void) | undefined;
  cancelLabel?: string | undefined;
  onRetry?: (() => void) | undefined;
  onDetails?: (() => void) | undefined;
  error?: string | null | undefined;
  /** Per-operation rows reported by the workflow, shown in the collapsible Execution details. */
  details?: ExecutionDetailRow[] | null | undefined;
  /** Optional wall-clock elapsed duration in ms (display stopwatch only, never drives progress %). */
  elapsedMs?: number | null | undefined;
  /** Real backend stage label for the active execution (e.g. QUEUED, STARTING, RUNNING, VERIFYING). */
  stageLabel?: string | null | undefined;
  /** Keep the per-operation details panel open automatically (e.g. during 1-Click real-time progress). */
  defaultDetailsOpen?: boolean | undefined;
  children?: ReactNode;
}

function formatElapsed(ms: number | null | undefined): string | null {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return null;
  const totalSec = Math.floor(ms / 1000);
  const mins = Math.floor(totalSec / 60);
  const secs = totalSec % 60;
  return mins > 0 ? `${mins}:${String(secs).padStart(2, "0")}` : `${secs}s`;
}

/** Counts shown in the metrics row: the workflow's own tally, else only rows the service already answered. */
export function liveCounts(counts: ProgressCounts | null | undefined, details: ExecutionDetailRow[] | null | undefined) {
  return experienceCounts(counts, details);
}

export function ProgressFooter({ terminal, continuesInBackground, onCancel, cancelLabel, onRetry, onDetails, onClose, summary }: {
  terminal: boolean; continuesInBackground: boolean; onCancel?: (() => void) | undefined; cancelLabel: string;
  onRetry?: (() => void) | undefined; onDetails?: (() => void) | undefined; onClose: () => void; summary?: string | undefined;
}) {
  return <>
    {terminal && summary && <span className="eo-upm-foot-note">{summary}</span>}
    {!terminal && !continuesInBackground && !onCancel && <span className="eo-upm-foot-note">This step cannot be interrupted safely.</span>}
    {!terminal && continuesInBackground && <span className="eo-upm-foot-note">Closing hides this window; the optimization keeps running.</span>}
    {onDetails && <Btn variant="ghost" onClick={onDetails}>View details</Btn>}
    {!terminal && onCancel && <Btn variant="danger" onClick={onCancel}>{cancelLabel}</Btn>}
    {terminal && onRetry && <Btn variant="secondary" onClick={onRetry}>Retry</Btn>}
    {terminal && <Btn variant="primary" onClick={onClose}>Close</Btn>}
  </>;
}

export function ProgressTally({ c }: { c: NonNullable<ReturnType<typeof liveCounts>> }) {
  return (
    <dl className="eo-upm-tally">
      <div data-tone="pos"><dt>Verified</dt><dd>{c.succeeded}</dd></div>
      <div><dt>Skipped</dt><dd>{c.skipped}</dd></div>
      <div data-tone="err"><dt>Failed</dt><dd>{c.failed}</dd></div>
      {c.unverified != null && c.unverified > 0 && <div data-tone="warn"><dt>Unverified</dt><dd>{c.unverified}</dd></div>}
      {c.pending != null && <div data-tone="muted"><dt>Remaining</dt><dd>{c.pending}</dd></div>}
    </dl>
  );
}

export function summaryLine(c: ReturnType<typeof liveCounts>, status: ProgressStatus): string | undefined {
  if (!c) return undefined;
  const parts = [`${c.succeeded} verified`];
  if (c.skipped) parts.push(`${c.skipped} skipped`);
  if (c.failed) parts.push(`${c.failed} failed`);
  if (c.unverified) parts.push(`${c.unverified} unverified`);
  return `${status} · ${parts.join(" · ")}`;
}

/** System A: the compact universal popup shared by the eight universal categories. */
export function UniversalOptimizationProgressModal({
  open, onClose, title, subtitle, icon, status, percent, completed, total, operation, counts,
  continuesInBackground = true, onCancel, cancelLabel = "Cancel", onRetry, onDetails, error, details, elapsedMs, stageLabel, defaultDetailsOpen = false, children,
}: ProgressModalProps) {
  const closable = canClose(status, continuesInBackground);
  const terminal = isTerminal(status);
  const tally = liveCounts(counts, details);
  const countLine = total != null && total > 0
    ? `${completed ?? "—"} / ${total} operations processed`
    : "Operation count not yet reported";
  const elapsedText = formatElapsed(elapsedMs);

  return (
    <OptimizationModalFrame
      open={open} closable={closable} onClose={onClose} kind="progress" testId="universal-progress-modal" variant="universal"
      closeLabel={terminal ? "Close progress window" : "Hide progress (optimization keeps running)"}
      title={title} subtitle={subtitle} icon={icon} tone={TONE[status]} statusLabel={status} statusActive={!terminal}
      footer={<ProgressFooter terminal={terminal} continuesInBackground={continuesInBackground} onCancel={onCancel} cancelLabel={cancelLabel}
        onRetry={onRetry} onDetails={onDetails} onClose={onClose} summary={summaryLine(tally, status)} />}
    >
      <section className="eo-upm-main" aria-label="Progress">
        <div className="min-w-0 flex-1">
          <div className="eo-upm-head-row">
            <span className="eo-upm-count">{countLine}</span>
            <span className="flex items-center gap-2.5">
              {elapsedText && <span className="font-mono text-[11px] text-muted-foreground tabular-nums">{elapsedText}</span>}
              <span className="eo-upm-pct">
                {percent === null ? "—" : <>{Math.floor(percent)}<small>%</small></>}
              </span>
            </span>
          </div>
          <PremiumProgressBar percent={percent} status={status} label={`${title} progress`} />
          <div className="eo-upm-op-line" aria-live="polite">
            <span className="eo-upm-op-pulse" data-active={!terminal ? "" : undefined} data-done={status === "Completed" ? "" : undefined} aria-hidden="true">
              {status === "Completed" ? <Check className="h-3 w-3" /> : null}
            </span>
            <span className="eo-upm-op-label">{stageLabel ? stageLabel : terminal ? "Last" : "Now"}</span>
            <span className="eo-upm-op-name" key={operation.name}>{operation.name}</span>
          </div>
          {operation.description && <p className="eo-upm-op-desc">{operation.description}</p>}
        </div>
      </section>

      {tally && <ProgressTally c={tally} />}
      {details && details.length > 0 && <ExecutionDetails rows={details} defaultOpen={defaultDetailsOpen} />}
      {error && (
        <div role="alert" className="eo-upm-error"><AlertTriangle className="h-4 w-4 shrink-0" /><span>{error}</span></div>
      )}
      {children && <div className="eo-upm-result">{children}</div>}
    </OptimizationModalFrame>
  );
}

const DETAIL_LABEL: Record<ExecutionDetailRow["status"], string> = {
  completed: "Completed", pending: "Pending", skipped: "Skipped", failed: "Failed", unverified: "Unverified",
};

export function ExecutionDetails({ rows, label = "Execution details", defaultOpen = false }: { rows: ExecutionDetailRow[]; label?: string; defaultOpen?: boolean }) {
  const [open, setOpen] = useState(defaultOpen);
  const tally = (k: ExecutionDetailRow["status"]) => rows.filter((r) => r.status === k).length;
  return (
    <section className="eo-upm-details" data-open={open ? "" : undefined}>
      <Btn variant="quiet" className="eo-upm-details-toggle" expanded={open} onClick={() => setOpen((v) => !v)}>
        <span>{label}</span>
        <span className="eo-upm-details-sum">
          {tally("completed")} completed · {tally("pending")} remaining · {tally("skipped")} skipped · {tally("failed")} failed
        </span>
        <ChevronDown className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
      </Btn>
      {open && (
        <ul className="eo-upm-details-list">
          {rows.map((r) => {
            const stateText = r.resultLabel ?? DETAIL_LABEL[r.status];
            const isActiveStage = r.stage === "STARTING" || r.stage === "RUNNING" || r.stage === "VERIFYING";
            return (
              <li key={r.id} data-status={r.status} data-stage={r.stage}>
                <span className="min-w-0 flex-1 truncate" title={r.name}>{r.name}</span>
                <span className="eo-upm-details-state">
                  {isActiveStage && <span className="mr-1 inline-block h-1.5 w-1.5 animate-pulse rounded-full bg-cyan align-middle" aria-hidden="true" />}
                  {stateText}
                </span>
                {r.beforeState && r.afterState && r.beforeState !== r.afterState && (
                  <span className="eo-upm-details-msg">{r.beforeState} → {r.afterState}</span>
                )}
                {r.failureReason && <span className="eo-upm-details-msg text-danger">Error: {r.failureReason}</span>}
                {!r.failureReason && r.message && <span className="eo-upm-details-msg">{r.message}</span>}
                {r.verification && <span className="eo-upm-details-msg">Verification: {r.verification}</span>}
                {r.readbackVerified && !r.verification && <span className="eo-upm-details-msg">Readback verified</span>}
                {r.detail && r.detail !== stateText && <span className="eo-upm-details-msg">{r.detail}</span>}
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
