// Confirmation → progress → result for page workflows that run one request (or a short
// sequence of requests) without a dedicated store. Renders the two universal popups; the
// page's runner performs the real requests and reports only what the service returned.
import { useCallback, useRef, useState, type ReactNode } from "react";
import { UniversalOptimizationConfirmModal, type ConfirmBackupOption, type ConfirmMetric, type SafetyFact } from "./UniversalOptimizationConfirmModal";
import { OptimizationProgressModal } from "./OptimizationProgressModal";
import type { ModalTone } from "./OptimizationModalFrame";
import {
  buildStages, isTerminal, pendingRows, progressPercent,
  type DetailStatus, type ProgressStatus,
} from "@/lib/eo/progressModel";
import type { ConfirmOperation } from "@/lib/eo/confirmModel";
import { resolveExecutionMode } from "@/lib/eo/progressRouting";
import {
  beginInlineExecution, resetInlineExecution, updateInlineExecution, useInlineExecution,
} from "@/lib/eo/inlineExecutionStore";
import { InlineOptimizationExecution } from "./InlineOptimizationExecution";

export interface FlowOutcome {
  /** Terminal status decided from the service reply, never assumed. */
  status: Extract<ProgressStatus, "Completed" | "Completed with warnings" | "Failed">;
  message?: string | undefined;
  error?: string | undefined;
}

export interface FlowConfig {
  title: string;
  description: string;
  icon: ReactNode;
  category: string;
  /** Progress routing id (route slug / engine id), see progressRouting.ts. */
  progressKey: string;
  operations: ConfirmOperation[];
  safety?: SafetyFact[] | undefined;
  warnings?: string[] | undefined;
  metrics?: ConfirmMetric[] | undefined;
  confirmLabel?: string | undefined;
  tone?: ModalTone | undefined;
  operationsLabel?: string | undefined;
  blockedReason?: string | null | undefined;
  backup?: ConfirmBackupOption | undefined;
  /** Performs the real request(s). Call `report` after each operation the service answered. */
  run: (report: (id: string, status: DetailStatus, message?: string) => void) => Promise<FlowOutcome>;
}

interface RunState {
  cfg: FlowConfig;
  status: ProgressStatus;
  done: Map<string, { status: DetailStatus; message?: string | undefined }>;
  message?: string | undefined;
  error?: string | undefined;
}

export function useOptimizationFlow() {
  const [pending, setPending] = useState<FlowConfig | null>(null);
  const [run, setRun] = useState<RunState | null>(null);
  const [show, setShow] = useState(false);
  const [inlineKey, setInlineKey] = useState<string>("flow:none");
  const lastInlineCfg = useRef<FlowConfig | null>(null);
  const busy = useRef(false);

  const startInline = useCallback(async (cfg: FlowConfig) => {
    const opKey = `flow:${cfg.progressKey}`;
    setInlineKey(opKey);
    lastInlineCfg.current = cfg;
    const token = beginInlineExecution(opKey, cfg.progressKey, "Starting...", cfg.operations.length || null);
    if (token === null) return;
    if (cfg.blockedReason) {
      updateInlineExecution(opKey, token, { phase: "failed", statusText: "Unavailable", error: cfg.blockedReason });
      return;
    }
    busy.current = true;
    const done = new Map<string, { status: DetailStatus; message?: string | undefined }>();
    updateInlineExecution(opKey, token, {
      phase: "optimizing",
      statusText: "Optimizing...",
      currentOperation: cfg.operations[0]?.name ?? cfg.title,
      percent: null,
    });
    const report = (id: string, status: DetailStatus, message?: string) => {
      done.set(id, message ? { status, message } : { status });
      const total = cfg.operations.length;
      const pct = total > 0 ? Math.min(99, Math.round((done.size / total) * 100)) : null;
      updateInlineExecution(opKey, token, {
        phase: "optimizing",
        completed: done.size,
        total: total || null,
        percent: pct,
        currentOperation: message ?? cfg.operations.find((o) => o.id === id)?.name ?? cfg.title,
      });
    };
    try {
      const out = await cfg.run(report);
      const vals = [...done.values()];
      const counts = {
        succeeded: vals.filter((v) => v.status === "completed").length,
        skipped: vals.filter((v) => v.status === "skipped").length,
        failed: vals.filter((v) => v.status === "failed").length,
        unverified: vals.filter((v) => v.status === "unverified").length,
      };
      if (out.status === "Failed") {
        updateInlineExecution(opKey, token, {
          phase: "failed",
          statusText: "Failed",
          error: out.error ?? out.message ?? "Optimization failed.",
          counts,
        });
      } else if (out.status === "Completed with warnings" || counts.skipped > 0 || counts.failed > 0 || counts.unverified > 0) {
        updateInlineExecution(opKey, token, {
          phase: "partial",
          statusText: "Completed with notices",
          counts,
          skipReason: out.message,
        });
      } else {
        updateInlineExecution(opKey, token, {
          phase: "completed",
          statusText: "Completed",
          percent: 100,
          summary: out.message ?? `${cfg.title} completed.`,
          counts,
        });
      }
    } catch (err) {
      updateInlineExecution(opKey, token, {
        phase: "failed",
        statusText: "Failed",
        error: err instanceof Error ? err.message : String(err),
      });
    } finally {
      busy.current = false;
    }
  }, []);

  const request = useCallback((cfg: FlowConfig) => {
    if (resolveExecutionMode(cfg.progressKey) === "inline-card") {
      void startInline(cfg);
      return;
    }
    if (busy.current) { setShow(true); return; }
    setPending(cfg);
  }, [startInline]);

  const start = async (cfg: FlowConfig) => {
    if (busy.current) return;
    busy.current = true;
    const done = new Map<string, { status: DetailStatus; message?: string | undefined }>();
    setRun({ cfg, status: "Running", done });
    setShow(true);
    const report = (id: string, status: DetailStatus, message?: string) => {
      done.set(id, message ? { status, message } : { status });
      setRun((r) => (r ? { ...r, done: new Map(done) } : r));
    };
    try {
      const out = await cfg.run(report);
      // Operations the service did not answer individually stay unverified, never assumed done.
      for (const op of cfg.operations) if (!done.has(op.id)) done.set(op.id, { status: out.status === "Failed" ? "failed" : "unverified", message: "Result not reported individually" });
      setRun((r) => (r ? { ...r, done: new Map(done), status: out.status, message: out.message, error: out.error } : r));
    } catch (err) {
      for (const op of cfg.operations) if (!done.has(op.id)) done.set(op.id, { status: "failed", message: "Request did not complete" });
      setRun((r) => (r ? { ...r, done: new Map(done), status: "Failed", error: err instanceof Error ? err.message : String(err) } : r));
    } finally {
      busy.current = false;
    }
  };

  const terminal = run ? isTerminal(run.status) : false;
  const reported = run ? run.done.size : 0;
  const total = run?.cfg.operations.length ?? 0;
  const vals = run ? [...run.done.values()] : [];
  const inlineState = useInlineExecution(inlineKey, lastInlineCfg.current?.progressKey ?? "other");
  const inline = (
    <InlineOptimizationExecution
      state={inlineState}
      onDone={() => resetInlineExecution(inlineKey)}
      onRetry={lastInlineCfg.current ? () => { if (lastInlineCfg.current) void startInline(lastInlineCfg.current); } : undefined}
    />
  );

  const modals = (
    <>
      <UniversalOptimizationConfirmModal
        progressKey={pending?.progressKey}
        open={pending !== null}
        onCancel={() => setPending(null)}
        onConfirm={() => { const c = pending; setPending(null); if (c) void start(c); }}
        title={pending?.title ?? ""}
        description={pending?.description ?? ""}
        icon={pending?.icon}
        operations={pending?.operations ?? []}
        safety={pending?.safety}
        warnings={pending?.warnings}
        metrics={pending?.metrics}
        confirmLabel={pending?.confirmLabel}
        tone={pending?.tone}
        operationsLabel={pending?.operationsLabel}
        blockedReason={pending?.blockedReason}
        backup={pending?.backup}
      />
      <OptimizationProgressModal
        progressKey={run?.cfg.progressKey ?? "other"}
        open={show && run !== null}
        onClose={() => setShow(false)}
        title={run?.cfg.title ?? ""}
        subtitle={run?.cfg.description ?? ""}
        icon={run?.cfg.icon}
        status={run?.status ?? "Running"}
        percent={run ? (reported > 0 || terminal ? progressPercent(reported, total, run.status) : null) : null}
        completed={run ? (reported > 0 || terminal ? reported : null) : null}
        total={total || null}
        stages={buildStages(["execution", "verification", "completed"], terminal ? "verification" : "execution", run?.status ?? "Running")}
        counts={terminal && reported > 0 ? {
          succeeded: vals.filter((v) => v.status === "completed").length,
          skipped: vals.filter((v) => v.status === "skipped").length,
          failed: vals.filter((v) => v.status === "failed").length,
          unverified: vals.filter((v) => v.status === "unverified").length,
        } : null}
        details={run ? pendingRows(run.cfg.operations, run.done) : null}
        operation={{
          name: terminal ? (run?.cfg.title ?? "") : "Waiting for the desktop service to report results",
          description: run?.message ?? (terminal ? undefined : "Progress is reported only as the service answers each request."),
          category: run?.cfg.category,
        }}
        error={run?.error}
      />
    </>
  );

  return { request, modals, inline, inlineState, running: Boolean(run && !terminal) || inlineState.phase === "starting" || inlineState.phase === "optimizing" || inlineState.phase === "verifying", showProgress: () => setShow(true) };
}
