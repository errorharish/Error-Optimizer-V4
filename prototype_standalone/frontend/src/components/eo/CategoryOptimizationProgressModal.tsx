// System B: category-specific progress for optimization engines outside the universal set.
// Presentation follows the pattern the workflow really reports (progressRouting.ts); every
// value still comes from the owning workflow — no timers, no invented stages or counts.
import type { ReactNode } from "react";
import { AlertTriangle, Check, Circle, Minus, SlidersHorizontal, Sparkles, X } from "lucide-react";
import { OptimizationModalFrame } from "./OptimizationModalFrame";
import {
  ExecutionDetails, PremiumProgressBar, ProgressFooter, ProgressTally, StageIcon, liveCounts, summaryLine, type ProgressModalProps,
} from "./UniversalOptimizationProgressModal";
import { AnimatedNumber } from "./controls";
import { canClose, isTerminal, type DetailStatus, type ProgressStatus } from "@/lib/eo/progressModel";
import type { ProgressPattern } from "@/lib/eo/progressRouting";

const TONE: Record<ProgressStatus, "info" | "pos" | "warn" | "err"> = {
  Initializing: "info", Analyzing: "info", Preparing: "info", Running: "info", Verifying: "info",
  Completed: "pos", "Completed with warnings": "warn", Failed: "err", Cancelled: "warn",
};

const PATTERN_LABEL: Record<ProgressPattern, string> = {
  "multi-stage": "Multi-stage execution",
  sequential: "Sequential targets",
  "resource-cleanup": "Resource actions",
  tuning: "Profile configuration",
  batch: "Batch execution",
};

export function CategoryOptimizationProgressModal({
  pattern, categoryLabel, open, onClose, title, subtitle, icon, status, percent, completed, total, operation, stages, counts,
  continuesInBackground = true, onCancel, cancelLabel = "Cancel", onRetry, onDetails, error, details, children,
}: ProgressModalProps & { pattern: ProgressPattern; categoryLabel: string }) {
  const closable = canClose(status, continuesInBackground);
  const terminal = isTerminal(status);
  const tally = liveCounts(counts, details);
  const unit = pattern === "sequential" ? "targets" : pattern === "resource-cleanup" ? "actions" : "operations";
  const countLine = total != null && total > 0 ? `${completed ?? 0} / ${total} ${unit}` : `${unit[0]!.toUpperCase()}${unit.slice(1)} not yet reported`;
  const opBlock: ReactNode = (
    <div className="eo-cpm-op" aria-live="polite">
      <div className="eo-cpm-op-name" key={operation.name}>{operation.name}</div>
      {operation.description && <p className="eo-cpm-op-desc">{operation.description}</p>}
    </div>
  );
  const detailIcon = (s: DetailStatus) => {
    if (s === "completed") return <Check className="h-3 w-3" />;
    if (s === "failed") return <X className="h-3 w-3" />;
    if (s === "skipped") return <Minus className="h-3 w-3" />;
    return <Circle className="h-2.5 w-2.5" />;
  };
  const previewRows = details && details.length > 0 ? details.slice(0, 4) : [];

  return (
    <OptimizationModalFrame
      open={open} closable={closable} onClose={onClose} kind="progress" testId="category-progress-modal" variant="category"
      closeLabel={terminal ? "Close progress window" : "Hide progress (optimization keeps running)"}
      title={title} subtitle={subtitle} icon={icon} tone={TONE[status]} statusLabel={status} statusActive={!terminal}
      footer={<ProgressFooter terminal={terminal} continuesInBackground={continuesInBackground} onCancel={onCancel} cancelLabel={cancelLabel}
        onRetry={onRetry} onDetails={onDetails} onClose={onClose} summary={summaryLine(tally, status)} />}
    >
      <div className="eo-cpm-meta" data-pattern={pattern}>
        <span className="eo-cpm-chip">{categoryLabel}</span>
        <span className="eo-cpm-pattern">{PATTERN_LABEL[pattern]}</span>
        <span className="eo-cpm-count">
          {countLine}
          {percent !== null && <> · <AnimatedNumber value={percent} duration={240} initialAnimate={false} format={(v) => String(Math.floor(Math.min(v, percent)))} />%</>}
        </span>
      </div>
      <PremiumProgressBar percent={percent} status={status} label={`${title} progress`} />

      {pattern === "multi-stage" && stages.length > 0 && (
        <ol className="eo-cpm-stages" data-layout="multi-stage" aria-label="Execution stages">
          {stages.map((s) => (
            <li key={s.key} data-state={s.state} aria-current={s.state === "active" ? "step" : undefined}>
              <span className="eo-upm-stage-dot"><StageIcon state={s.state} /></span>
              <div className="min-w-0 flex-1">
                <span className="eo-cpm-stage-label">{s.label}</span>
                <span className="sr-only"> {s.state}</span>
                {s.state === "active" && opBlock}
              </div>
            </li>
          ))}
        </ol>
      )}
      {pattern === "multi-stage" && (stages.length === 0 || terminal) && opBlock}

      {pattern === "sequential" && (
        <div className="eo-cpm-seq" data-layout="sequential" aria-label="Sequential target execution">
          <div className="eo-cpm-seq-now" aria-live="polite">
            <span className="eo-upm-op-label">{terminal ? "Final target" : "Active target"}</span>
            <span className="eo-cpm-op-name" key={operation.name}>{operation.name}</span>
          </div>
          {previewRows.length > 0 && (
            <ul className="eo-cpm-seq-list">
              {previewRows.map((r) => (
                <li key={r.id} data-status={r.status}>
                  <span className="eo-cpm-seq-dot" aria-hidden="true">{detailIcon(r.status)}</span>
                  <span className="min-w-0 flex-1 truncate">{r.name}</span>
                  <span className="eo-upm-details-state">{r.status}</span>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}

      {pattern === "resource-cleanup" && (
        <div className="eo-cpm-cleanup" data-layout="resource-cleanup" aria-label="Resource cleanup actions">
          <div className="eo-cpm-cleanup-head">
            <Sparkles className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            <span className="min-w-0 flex-1 truncate">{operation.name}</span>
          </div>
          {operation.description && <p className="eo-cpm-op-desc">{operation.description}</p>}
          {previewRows.length > 0 && (
            <div className="eo-cpm-cleanup-grid">
              {previewRows.map((r) => (
                <div key={r.id} className="eo-cpm-cleanup-item" data-status={r.status}>
                  <span className="eo-cpm-seq-dot" aria-hidden="true">{detailIcon(r.status)}</span>
                  <span className="min-w-0 flex-1 truncate">{r.name}</span>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {pattern === "tuning" && (
        <div className="eo-cpm-tuning" data-layout="tuning" aria-label="Profile configuration">
          <div className="eo-cpm-tuning-head">
            <SlidersHorizontal className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            <div className="min-w-0 flex-1">
              <div className="eo-cpm-op-name" key={operation.name}>{operation.name}</div>
              {operation.description && <p className="eo-cpm-op-desc">{operation.description}</p>}
            </div>
          </div>
          {stages.length > 0 && (
            <ol className="eo-cpm-tuning-pills" aria-label="Configuration stages">
              {stages.map((s) => (
                <li key={s.key} data-state={s.state}>
                  <StageIcon state={s.state} /><span>{s.label}</span>
                </li>
              ))}
            </ol>
          )}
        </div>
      )}

      {pattern === "batch" && (
        <div className="eo-cpm-batch" data-layout="batch" aria-label="Batch execution">
          <span className="eo-upm-op-label">{terminal ? "Batch completed" : "Current batch item"}</span>
          {opBlock}
        </div>
      )}

      {tally && <ProgressTally c={tally} />}
      {details && details.length > 0 && <ExecutionDetails rows={details} />}
      {error && (
        <div role="alert" className="eo-upm-error"><AlertTriangle className="h-4 w-4 shrink-0" /><span>{error}</span></div>
      )}
      {children && <div className="eo-upm-result">{children}</div>}
    </OptimizationModalFrame>
  );
}
