import { AlertTriangle, Check, Loader2, RotateCcw, ShieldCheck, X, XCircle } from "lucide-react";
import { isInlineActive, type InlineExecutionState } from "@/lib/eo/inlineExecutionStore";

export interface InlineOptimizationExecutionProps {
  state: InlineExecutionState;
  onDone?: (() => void) | undefined;
  onRetry?: (() => void) | undefined;
  onCancel?: (() => void) | undefined;
  compact?: boolean | undefined;
}

export function InlineOptimizationExecution({
  state,
  onDone,
  onRetry,
  onCancel,
  compact = false,
}: InlineOptimizationExecutionProps) {
  if (state.phase === "idle") return null;

  const active = isInlineActive(state.phase);
  const hasPct = typeof state.percent === "number" && Number.isFinite(state.percent);
  const clampedPct = hasPct ? Math.max(0, Math.min(100, Math.round(state.percent as number))) : null;
  const hasCount = typeof state.completed === "number" && typeof state.total === "number" && state.total > 0;

  return (
    <div
      className="eo-inline-exec"
      data-phase={state.phase}
      data-compact={compact ? "true" : undefined}
      role="status"
      aria-live="polite"
    >
      <div className="eo-inline-head">
        <span className="eo-inline-status">
          {state.phase === "starting" && <Loader2 className="h-3.5 w-3.5 animate-spin text-cyan" aria-hidden="true" />}
          {state.phase === "optimizing" && <span className="eo-inline-dot" aria-hidden="true" />}
          {state.phase === "verifying" && <ShieldCheck className="h-3.5 w-3.5 text-cyan" aria-hidden="true" />}
          {state.phase === "completed" && <Check className="eo-inline-check h-3.5 w-3.5 text-success" aria-hidden="true" />}
          {state.phase === "partial" && <AlertTriangle className="h-3.5 w-3.5 text-warning" aria-hidden="true" />}
          {state.phase === "failed" && <XCircle className="h-3.5 w-3.5 text-destructive" aria-hidden="true" />}
          {state.phase === "cancelled" && <X className="h-3.5 w-3.5 text-muted-foreground" aria-hidden="true" />}
          <span className="eo-inline-label">{state.statusText || defaultLabel(state.phase)}</span>
        </span>

        <span className="eo-inline-meta">
          {active && hasCount && (
            <span className="eo-inline-count">{state.completed}/{state.total}</span>
          )}
          {active && clampedPct !== null && (
            <span className="eo-inline-pct">{clampedPct}%</span>
          )}
          {active && onCancel && (
            <button type="button" className="eo-inline-btn" onClick={onCancel}>Cancel</button>
          )}
          {!active && onRetry && (state.phase === "failed" || state.phase === "partial" || state.phase === "cancelled") && (
            <button type="button" className="eo-inline-btn" onClick={onRetry}>
              <RotateCcw className="h-3 w-3" aria-hidden="true" /> Retry
            </button>
          )}
          {!active && onDone && (
            <button type="button" className="eo-inline-btn" onClick={onDone}>Done</button>
          )}
        </span>
      </div>

      {active && (
        <div
          className="eo-inline-bar"
          data-indeterminate={clampedPct === null ? "true" : undefined}
          role="progressbar"
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={clampedPct ?? undefined}
        >
          <div
            className="eo-inline-bar-fill"
            style={clampedPct !== null ? { width: `${clampedPct}%` } : undefined}
          />
        </div>
      )}

      {active && state.currentOperation && (
        <p className="eo-inline-op">{state.currentOperation}</p>
      )}

      {state.phase === "completed" && (
        <div className="eo-inline-detail">
          {state.summary && <p className="eo-inline-summary">{state.summary}</p>}
          {state.verification && <p className="eo-inline-verify">{state.verification}</p>}
        </div>
      )}

      {state.phase === "partial" && (
        <div className="eo-inline-detail">
          {state.counts && (
            <p className="eo-inline-summary">
              {state.counts.succeeded} completed · {state.counts.skipped} skipped
              {state.counts.failed > 0 ? ` · ${state.counts.failed} failed` : ""}
              {state.counts.unverified > 0 ? ` · ${state.counts.unverified} unverified` : ""}
            </p>
          )}
          {state.skipReason && <p className="eo-inline-reason">{state.skipReason}</p>}
        </div>
      )}

      {state.phase === "failed" && state.error && (
        <p className="eo-inline-error">{state.error}</p>
      )}
    </div>
  );
}

function defaultLabel(phase: InlineExecutionState["phase"]): string {
  switch (phase) {
    case "starting": return "Starting...";
    case "optimizing": return "Optimizing...";
    case "verifying": return "Verifying...";
    case "completed": return "Completed";
    case "partial": return "Completed with skipped items";
    case "failed": return "Failed";
    case "cancelled": return "Cancelled";
    default: return "";
  }
}