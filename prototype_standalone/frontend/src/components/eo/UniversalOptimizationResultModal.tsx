import { AlertTriangle, Check, Minus, ShieldQuestion, X } from "lucide-react";
import { Btn } from "./kit";
import { OptimizationModalFrame } from "./OptimizationModalFrame";
import { ExecutionDetails, ProgressTally, type ProgressModalProps } from "./UniversalOptimizationProgressModal";
import { experienceCounts, experienceOutcome } from "@/lib/eo/optimizationExperience";

const OUTCOMES = {
  success: { label: "Completed successfully", tone: "pos", Icon: Check },
  skipped: { label: "Completed with skipped operations", tone: "warn", Icon: Minus },
  partial: { label: "Partially completed", tone: "warn", Icon: AlertTriangle },
  failed: { label: "Failed", tone: "err", Icon: X },
  cancelled: { label: "Cancelled", tone: "warn", Icon: Minus },
  unverified: { label: "Verification not confirmed", tone: "warn", Icon: ShieldQuestion },
} as const;

export function UniversalOptimizationResultModal(props: ProgressModalProps) {
  const tally = experienceCounts(props.counts, props.details);
  const outcome = experienceOutcome(props.status, tally, props.error, props.completed, props.total);
  const { label, tone, Icon } = OUTCOMES[outcome];
  const countLine = props.completed == null ? "Processed count not reported" : props.total == null ? `${props.completed} operations processed` : `${props.completed} / ${props.total} operations processed`;
  return <OptimizationModalFrame open={props.open} closable onClose={props.onClose} kind="result" testId="universal-result-modal" variant="universal"
    closeLabel="Close optimization result" title={props.title} subtitle={props.subtitle} icon={props.icon} tone={tone} statusLabel={label} statusActive={false}
    footer={<>{props.onDetails && <Btn variant="ghost" onClick={props.onDetails}>View details</Btn>}{props.onRetry && <Btn variant="secondary" onClick={props.onRetry}>Retry</Btn>}<Btn variant="primary" onClick={props.onClose}>Close</Btn></>}>
    <section className="eo-ur-summary" data-outcome={outcome} aria-label="Optimization result">
      <span className="eo-ur-mark" aria-hidden="true"><Icon /></span>
      <div className="min-w-0"><h3>{label}</h3><p className="eo-upm-count">{countLine}</p></div>
    </section>
    {tally && <ProgressTally c={{ ...tally, pending: tally.pending ?? null }} />}
    {props.operation.name && <div className="eo-ur-operation"><span className="eo-upm-op-label">Operation summary</span><p className="eo-upm-op-name">{props.operation.name}</p>{props.operation.description && <p className="eo-upm-op-desc">{props.operation.description}</p>}{props.operation.result && <p className="eo-upm-op-desc">{props.operation.result}</p>}</div>}
    {props.error && <div role="alert" className="eo-upm-error"><AlertTriangle className="h-4 w-4 shrink-0" /><span>{props.error}</span></div>}
    {props.details?.length ? <ExecutionDetails rows={props.details} label="Execution report" /> : null}
    {props.children && <details className="eo-ur-report"><summary>Safety and recovery details</summary><div>{props.children}</div></details>}
  </OptimizationModalFrame>;
}