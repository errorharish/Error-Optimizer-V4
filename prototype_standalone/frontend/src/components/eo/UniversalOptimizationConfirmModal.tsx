// The one optimization confirmation popup used by every optimization workflow.
// Shares the shell, materials and footer of UniversalOptimizationProgressModal so the two
// read as two stages of the same experience. Purely presentational: the originating page
// supplies its real selection, safety facts and the single execution callback.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { AlertTriangle, ChevronDown, ShieldCheck } from "lucide-react";
import { Btn, Check, RiskBadge } from "./kit";
import { OptimizationModalFrame, type ModalTone } from "./OptimizationModalFrame";
import { resolveProgressRoute } from "@/lib/eo/progressRouting";
import { OptimizationCategoryIcon } from "./OptimizationCategoryIcon";
import {
  confirmBlockReason, createConfirmGate, highRiskEligible, previewOperations, summarizeConfirm,
  type ConfirmOperation,
} from "@/lib/eo/confirmModel";

export type { ConfirmOperation };

export interface SafetyFact { label: string; value: ReactNode; tone?: "pos" | "warn" | "err" | undefined }
export interface ConfirmMetric { label: string; value: ReactNode }

export interface ConfirmBackupOption {
  enabled: boolean;
  onEnabledChange: (v: boolean) => void;
  /** Editable snapshot name, when the workflow lets the user name it. */
  name?: string | undefined;
  onNameChange?: ((v: string) => void) | undefined;
  label?: string | undefined;
  /** Shown when the user turns the backup off. */
  offWarning?: string | undefined;
  /** Backend-resolved description of what will actually be backed up. */
  description?: string | undefined;
  /** Backend-resolved backup storage directory. */
  storageLocation?: string | undefined;
  /** Whether automated rollback is supported from this backup. */
  restoreSupported?: boolean | undefined;
  /** Integrity verification method (e.g. Sha256ReadBack, FileArchiveSha256). */
  verificationMethod?: string | undefined;
  /** Supported item count in mixed batches. */
  supportedCount?: number | undefined;
  /** Total selected item count in mixed batches. */
  totalCount?: number | undefined;
  /** Exact supported operation IDs in mixed batches. */
  supportedIds?: string[] | undefined;
  /** Exact excluded operation IDs in mixed batches. */
  unsupportedIds?: string[] | undefined;
  /** Error reported when pre-flight backup verification/creation failed (Case C). */
  error?: string | undefined;
}

export function UniversalOptimizationConfirmModal({
  open, onCancel, onConfirm, title, description, icon, operations, safety = [], warnings = [], metrics = [],
  backup, highRiskAckLabel = "I understand and acknowledge the impact of these high-risk operations",
  confirmLabel = "CONFIRM & OPTIMIZE", cancelLabel = "CANCEL", blockedReason, tone = "info", operationsLabel = "Operations to execute",
  children, progressKey,
}: {
  open: boolean;
  /** Closes the popup without starting anything. */
  onCancel: () => void;
  /** Starts exactly one execution through the page's existing integration. */
  onConfirm: () => void;
  title: string;
  description: string;
  icon: ReactNode;
  operations: ConfirmOperation[];
  safety?: SafetyFact[] | undefined;
  /** Warnings the workflow reports; never hidden to keep the popup clean. */
  warnings?: string[] | undefined;
  /** Extra metrics only when the page genuinely reports them (e.g. reclaimable space). */
  metrics?: ConfirmMetric[] | undefined;
  backup?: ConfirmBackupOption | undefined;
  highRiskAckLabel?: string | undefined;
  confirmLabel?: string | undefined;
  cancelLabel?: string | undefined;
  /** Page-level reason Confirm is unavailable (e.g. desktop service disconnected). */
  blockedReason?: string | null | undefined;
  tone?: ModalTone | undefined;
  operationsLabel?: string | undefined;
  children?: ReactNode;
  /** Category id (route slug / engine id). Only the universal allowlist in progressRouting.ts gets the compact variant. */
  progressKey?: string | undefined;
}) {
  const compact = progressKey ? resolveProgressRoute(progressKey).kind === "universal" : false;
  const [ack, setAck] = useState(false);
  const [expanded, setExpanded] = useState(false);
  const [openRow, setOpenRow] = useState<string | null>(null);
  const [submitted, setSubmitted] = useState(false);
  const gate = useRef(createConfirmGate());

  useEffect(() => {
    if (!open) return;
    gate.current.reset();
    setSubmitted(false);
    setAck(false);
    setExpanded(false);
    setOpenRow(null);
  }, [open]);

  const summary = summarizeConfirm(operations);
  const high = highRiskEligible(operations);
  const needsAck = high.length > 0;
  const reason = confirmBlockReason({ eligible: summary.eligible, needsAck, acknowledged: ack, submitted, extra: blockedReason ?? (backup && backup.enabled && backup.onNameChange && !backup.name?.trim() ? "Name the backup snapshot first" : null) });
  const { shown, hidden } = previewOperations(operations, expanded);

  const confirm = () => {
    if (reason || !gate.current.tryEnter()) return;
    setSubmitted(true);
    onConfirm();
  };

  return (
    <OptimizationModalFrame
      open={open} closable={!submitted} onClose={onCancel} kind="confirm" testId="universal-confirm-modal" variant={compact ? "universal" : undefined}
      closeLabel="Cancel — nothing is executed" title={title} subtitle={description} icon={compact && progressKey ? <OptimizationCategoryIcon category={progressKey} /> : icon}
      tone={needsAck ? "warn" : tone} statusLabel="Awaiting confirmation" statusActive={false}
      footer={<>
        <span className="eo-upm-foot-note">Nothing runs until you confirm.</span>
        <Btn variant={compact ? "quiet" : "ghost"} onClick={onCancel} disabled={submitted} disabledReason="Execution has already been requested">{cancelLabel}</Btn>
        <Btn variant={tone === "err" ? "danger" : "primary"} onClick={confirm} disabled={Boolean(reason)} disabledReason={reason ?? undefined}>
          <ShieldCheck className="h-3.5 w-3.5" />{confirmLabel}
        </Btn>
      </>}
    >
      <section aria-label="Optimization summary">
        <dl className="eo-upc-metrics">
          <div><dt>Selected</dt><dd>{summary.total}</dd></div>
          <div data-tone="pos"><dt>Eligible</dt><dd>{summary.eligible}</dd></div>
          <div data-tone={summary.blocked ? "warn" : undefined}><dt>Blocked</dt><dd>{summary.blocked}</dd></div>
          {metrics.map((m) => <div key={m.label}><dt>{m.label}</dt><dd>{m.value}</dd></div>)}
        </dl>
        <div className="eo-upc-risk" aria-label="Risk distribution">
          <span className="eo-upc-risk-bar" aria-hidden="true">
            {summary.low > 0 && <i data-r="low" style={{ flexGrow: summary.low }} />}
            {summary.medium > 0 && <i data-r="medium" style={{ flexGrow: summary.medium }} />}
            {summary.high > 0 && <i data-r="high" style={{ flexGrow: summary.high }} />}
            {summary.unknown > 0 && <i data-r="unknown" style={{ flexGrow: summary.unknown }} />}
          </span>
          <span className="eo-upc-risk-legend">
            <span data-r="low">{summary.low} low</span>
            <span data-r="medium">{summary.medium} medium</span>
            <span data-r="high">{summary.high} high</span>
            {summary.unknown > 0 && <span data-r="unknown">{summary.unknown} not rated</span>}
            {summary.restart > 0 && <span>{summary.restart} need restart</span>}
          </span>
        </div>
      </section>

      <section className="eo-upc-ops" aria-label={operationsLabel}>
        <div className="eo-upm-op-label">{operationsLabel} ({operations.length})</div>
        {operations.length === 0 ? (
          <p className="eo-upm-op-desc">Nothing is selected.</p>
        ) : (
          <ul>
            {shown.map((op) => {
              const isOpen = openRow === op.id;
              return (
                <li key={op.id} data-blocked={op.eligible === false ? "" : undefined}>
                  <Btn variant="quiet" className="eo-upc-op" expanded={isOpen} onClick={() => setOpenRow(isOpen ? null : op.id)}>
                    <span className="eo-upc-op-name" title={op.name}>{op.name}</span>
                    {op.category && <span className="eo-upc-op-cat">{op.category}</span>}
                    <span className="eo-upc-op-elig" data-ok={op.eligible === false ? undefined : ""}>{op.eligible === false ? "Blocked" : "Eligible"}</span>
                    {op.risk ? <RiskBadge risk={op.risk} /> : <span className="eo-upc-op-cat">Risk not rated</span>}
                    <ChevronDown className="eo-upc-op-chev h-3.5 w-3.5" aria-hidden="true" />
                  </Btn>
                  {isOpen && (
                    <p className="eo-upc-op-desc">
                      {op.eligible === false && op.blockedReason ? `${op.blockedReason} · ` : ""}
                      {op.description || "No description reported for this operation."}
                      {op.restart ? " · Restart noted" : ""}
                    </p>
                  )}
                </li>
              );
            })}
          </ul>
        )}
        {(hidden > 0 || expanded) && operations.length > 6 && (
          <Btn variant="quiet" size="sm" className="eo-upc-more" expanded={expanded} onClick={() => setExpanded((v) => !v)}>
            {expanded ? "Show fewer" : `Show all ${operations.length} operations (${hidden} more)`}
          </Btn>
        )}
      </section>

      {(safety.length > 0 || backup) && (
        <section className="eo-upm-op" aria-label="Safety information">
          <div className="eo-upm-op-label">Safety</div>
          {safety.length > 0 && (
            <dl className="eo-upc-safety">
              {safety.map((f) => <div key={f.label} data-tone={f.tone}><dt>{f.label}</dt><dd>{f.value}</dd></div>)}
            </dl>
          )}
          {backup && (
            <div className="eo-upc-backup">
              <label className="eo-upc-check">
                <Check on={backup.enabled} onChange={backup.onEnabledChange} label={backup.label ?? "Create and verify a backup before optimization"} />
                <span>{backup.label ?? "Create and verify a backup before optimization"}</span>
              </label>
              {(backup.description || backup.storageLocation || backup.verificationMethod || backup.restoreSupported !== undefined) && (
                <div className="mt-2 space-y-1 pl-6 text-[11px] text-muted-foreground">
                  {backup.description && <p className="text-foreground/85">{backup.description}</p>}
                  {backup.totalCount !== undefined && backup.supportedCount !== undefined && backup.supportedCount < backup.totalCount && (
                    <div className="space-y-0.5 rounded border border-border/60 bg-background/40 px-2 py-1">
                      <p>
                        Total selected: {backup.totalCount} · Backup-supported: {backup.supportedCount} · Backup-excluded: {backup.totalCount - backup.supportedCount}
                      </p>
                      {backup.supportedIds && backup.supportedIds.length > 0 && (
                        <p className="font-mono text-[10px] break-all">
                          Supported IDs: {backup.supportedIds.join(", ")}
                        </p>
                      )}
                      {backup.unsupportedIds && backup.unsupportedIds.length > 0 && (
                        <p className="font-mono text-[10px] break-all text-muted-foreground">
                          Excluded IDs: {backup.unsupportedIds.join(", ")}
                        </p>
                      )}
                    </div>
                  )}
                  <div className="flex flex-wrap gap-x-3 gap-y-0.5">
                    {backup.restoreSupported !== undefined && (
                      <span>{backup.restoreSupported ? "Restore: Automatic rollback supported" : "Restore: Snapshot capture only"}</span>
                    )}
                    {backup.verificationMethod && backup.verificationMethod !== "None" && (
                      <span>Verification: {backup.verificationMethod}</span>
                    )}
                    {backup.storageLocation && <span>Vault: {backup.storageLocation}</span>}
                  </div>
                </div>
              )}
              {backup.enabled && backup.onNameChange && (
                <input aria-label="Backup snapshot name" className="eo-upc-input" value={backup.name ?? ""} placeholder="Backup snapshot name"
                  onChange={(e) => backup.onNameChange?.(e.target.value)} />
              )}
              {backup.error && (
                <p className="eo-upc-warn text-danger" role="alert">{backup.error}</p>
              )}
              {!backup.enabled && <p className="eo-upc-warn">{backup.offWarning ?? "No pre-optimization backup will be created before applying these changes."}</p>}
            </div>
          )}
        </section>
      )}

      {warnings.map((w) => (
        <div key={w} className="eo-upc-alert" role="note"><AlertTriangle className="h-4 w-4 shrink-0" /><span>{w}</span></div>
      ))}

      {needsAck && (
        <div className="eo-upc-alert" data-tone="warn">
          <AlertTriangle className="h-4 w-4 shrink-0" />
          <div className="min-w-0 space-y-2">
            <p><b>{high.length} high-risk operation{high.length === 1 ? "" : "s"}</b> may affect stability or Windows features: {high.slice(0, 3).map((h) => h.name).join(", ")}{high.length > 3 ? ` and ${high.length - 3} more` : ""}.</p>
            <label className="eo-upc-check">
              <Check on={ack} onChange={setAck} label={highRiskAckLabel} />
              <span>{highRiskAckLabel}</span>
            </label>
          </div>
        </div>
      )}
      {children}
    </OptimizationModalFrame>
  );
}
