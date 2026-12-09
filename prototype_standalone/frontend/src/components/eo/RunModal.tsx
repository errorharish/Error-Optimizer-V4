// Shared optimization execution workflow: universal confirmation (with optional backup) →
// universal progress → result summary.
import { useEffect, useRef, useState } from "react";
import { RotateCcw, Zap } from "lucide-react";
import { Btn, Check, Chips, Details, KV, notifyBackendRequired } from "./kit";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { sendHostRequest, normalizeBackendExecutionResult, subscribeHostEvent } from "@/lib/eo/hostRpc";
import { normalizeBackupCapability, type BatchBackupCapability } from "@/lib/eo/backupCapability";
import { toast } from "sonner";
import { ExecutionResultPanel } from "./ExecutionResult";
import { countResults, type ExecutionResult } from "@/lib/eo/executionResult";
import type { Risk } from "@/lib/eo/data";
import { OpProgress } from "./OpProgress";
import { type RunSelectionSummary } from "@/lib/eo/selection";
import { liveScanCoordinator } from "@/lib/eo/liveScanCoordinator";
import { OptimizationProgressModal } from "./OptimizationProgressModal";
import { UniversalOptimizationConfirmModal } from "./UniversalOptimizationConfirmModal";
import {
  buildStages,
  detailRowsFromResult,
  formatExecutionResultLabel,
  progressPercent,
  statusFromResult,
  type DetailStatus,
  type ExecutionDetailRow,
  type ProgressStatus,
  type StageKey,
} from "@/lib/eo/progressModel";

type Phase = "approve" | "running" | "done" | "cancelled";

export interface RunItem {
  id: string;
  title: string;
  risk: Risk;
  restart?: boolean | undefined;
  category?: string | undefined;
  description?: string | undefined;
  eligible?: boolean | undefined;
  blockedReason?: string | undefined;
  action?: string | undefined;
  target?: string | undefined;
}

export interface EmulatorRunRequest {
  route: string;
  payload: unknown;
  progressEvent?: string | undefined;
  backupNote?: string | undefined;
  dangerWarning?: string | undefined;
  timeoutMs?: number | undefined;
}

interface ApexLiveProgress {
  percent: number;
  stageName: string;
  status: string;
  currentOperation: string;
  completedCount: number;
  totalCount: number;
  succeededCount: number;
  failedCount: number;
  skippedCount: number;
}

interface OneClickOperationState {
  operationId: string;
  operationName: string;
  operationIndex: number;
  stage: string;
  result: string;
  readbackVerified?: boolean | undefined;
  failureReason?: string | undefined;
  beforeState?: string | undefined;
  afterState?: string | undefined;
  statusMessage?: string | undefined;
}

interface OneClickLiveProgress {
  runId: string;
  stage: string;
  result: string;
  operationId: string;
  operationName: string;
  currentIndex: number;
  progressPercent: number;
  completedCount: number;
  remainingCount: number;
  totalCount: number;
  succeededCount: number;
  appliedCount: number;
  verifiedCount: number;
  alreadyOptimalCount: number;
  failedCount: number;
  skippedCount: number;
  requiresAdminCount: number;
  unsupportedCount: number;
  failureReason?: string | undefined;
  operations: OneClickOperationState[];
}

function parseOneClickProgress(ev: Record<string, unknown>, fallbackTotal: number): OneClickLiveProgress | null {
  const rawTotal = ev["totalCount"] ?? ev["TotalCount"];
  const rawOps = Array.isArray(ev["operations"])
    ? ev["operations"]
    : Array.isArray(ev["Operations"])
      ? (ev["Operations"] as unknown[])
      : [];
  if (rawTotal == null && rawOps.length === 0) return null;
  const runId = String(ev["runId"] ?? ev["RunId"] ?? "");
  const totalCount = Number(rawTotal ?? fallbackTotal);
  const completedCount = Number(ev["completedCount"] ?? ev["CompletedCount"] ?? 0);
  if (!Number.isFinite(totalCount)) return null;
  const operations: OneClickOperationState[] = rawOps.map((item, idx) => {
    const o = (item && typeof item === "object" ? item : {}) as Record<string, unknown>;
    return {
      operationId: String(o["operationId"] ?? o["OperationId"] ?? `op-${idx + 1}`),
      operationName: String(o["operationName"] ?? o["OperationName"] ?? o["operationId"] ?? `Operation ${idx + 1}`),
      operationIndex: Number(o["operationIndex"] ?? o["OperationIndex"] ?? idx + 1),
      stage: String(o["stage"] ?? o["Stage"] ?? "QUEUED").toUpperCase(),
      result: String(o["result"] ?? o["Result"] ?? "QUEUED").toUpperCase(),
      readbackVerified: typeof o["readbackVerified"] === "boolean"
        ? o["readbackVerified"]
        : typeof o["ReadbackVerified"] === "boolean"
          ? o["ReadbackVerified"]
          : undefined,
      failureReason: typeof o["failureReason"] === "string"
        ? o["failureReason"]
        : typeof o["FailureReason"] === "string"
          ? o["FailureReason"]
          : undefined,
      beforeState: typeof o["beforeState"] === "string" ? o["beforeState"] : typeof o["BeforeState"] === "string" ? o["BeforeState"] : undefined,
      afterState: typeof o["afterState"] === "string" ? o["afterState"] : typeof o["AfterState"] === "string" ? o["AfterState"] : undefined,
      statusMessage: typeof o["statusMessage"] === "string" ? o["statusMessage"] : typeof o["StatusMessage"] === "string" ? o["StatusMessage"] : undefined,
    };
  });
  const stage = String(ev["stage"] ?? ev["Stage"] ?? "QUEUED").toUpperCase();
  const pctRaw = Number(ev["progressPercent"] ?? ev["ProgressPercent"] ?? ev["percent"] ?? ev["Percent"] ?? 0);
  return {
    runId,
    stage,
    result: String(ev["result"] ?? ev["Result"] ?? stage).toUpperCase(),
    operationId: String(ev["operationId"] ?? ev["OperationId"] ?? ""),
    operationName: String(ev["operationName"] ?? ev["OperationName"] ?? ev["currentAction"] ?? ev["CurrentAction"] ?? ""),
    currentIndex: Number(ev["currentIndex"] ?? ev["CurrentIndex"] ?? 0),
    progressPercent: Number.isFinite(pctRaw) ? Math.max(0, Math.min(100, pctRaw)) : 0,
    completedCount: Number.isFinite(completedCount) ? completedCount : 0,
    remainingCount: Number(ev["remainingCount"] ?? ev["RemainingCount"] ?? Math.max(0, totalCount - (Number.isFinite(completedCount) ? completedCount : 0))),
    totalCount,
    succeededCount: Number(ev["succeededCount"] ?? ev["SucceededCount"] ?? 0),
    appliedCount: Number(ev["appliedCount"] ?? ev["AppliedCount"] ?? 0),
    verifiedCount: Number(ev["verifiedCount"] ?? ev["VerifiedCount"] ?? 0),
    alreadyOptimalCount: Number(ev["alreadyOptimalCount"] ?? ev["AlreadyOptimalCount"] ?? 0),
    failedCount: Number(ev["failedCount"] ?? ev["FailedCount"] ?? 0),
    skippedCount: Number(ev["skippedCount"] ?? ev["SkippedCount"] ?? 0),
    requiresAdminCount: Number(ev["requiresAdminCount"] ?? ev["RequiresAdminCount"] ?? 0),
    unsupportedCount: Number(ev["unsupportedCount"] ?? ev["UnsupportedCount"] ?? 0),
    failureReason: typeof ev["failureReason"] === "string"
      ? ev["failureReason"]
      : typeof ev["FailureReason"] === "string"
        ? ev["FailureReason"]
        : undefined,
    operations,
  };
}

function oneClickOpToDetailRow(op: OneClickOperationState, idx: number): ExecutionDetailRow {
  const r = op.result.toUpperCase();
  let status: DetailStatus = "pending";
  if (r === "COMPLETED" || r === "ALREADY_OPTIMAL") status = "completed";
  else if (r === "FAILED") status = "failed";
  else if (r === "SKIPPED" || r === "REQUIRES_ADMIN" || r === "UNSUPPORTED") status = "skipped";
  return {
    id: `${op.operationId}-${idx}`,
    name: op.operationName,
    status,
    stage: op.stage,
    resultLabel: formatExecutionResultLabel(status, r, op.stage),
    beforeState: op.beforeState,
    afterState: op.afterState,
    readbackVerified: op.readbackVerified,
    failureReason: op.failureReason,
    message: op.failureReason ?? op.statusMessage,
  };
}

export function RunModal({
  open,
  onClose,
  profile,
  progressKey,
  confirmTitle,
  count,
  items,
  apexOptions,
  emulatorRequest,
  onComplete,
  onCompleteRaw,
  onExecutionStart,
  onExecutionResult,
  onExecutionRunningChange,
}: {
  open: boolean;
  onClose: () => void;
  profile: string;
  /** Progress routing id (route slug); defaults to the profile. */
  progressKey?: string | undefined;
  confirmTitle?: string | undefined;
  count: number;
  items?: RunItem[] | undefined;
  apexOptions?: { profile?: string; workloadFocus?: string; isCustomSelection?: boolean; maxPasses?: number } | undefined;
  emulatorRequest?: EmulatorRunRequest | undefined;
  onComplete?: ((summary: RunSelectionSummary) => void) | undefined;
  onCompleteRaw?: ((raw: unknown) => void) | undefined;
  onExecutionStart?: ((count: number) => void) | undefined;
  onExecutionResult?: ((result: ExecutionResult) => void) | undefined;
  onExecutionRunningChange?: ((running: boolean) => void) | undefined;
}) {
  const connected = useIsBackendConnected();
  const [phase, setPhase] = useState<Phase>("approve");
  const [runCount, setRunCount] = useState(count);
  const [runStage, setRunStage] = useState<StageKey>("execution");
  const [backupName, setBackupName] = useState(`Before ${profile} optimization`);
  const [backupCreated, setBackupCreated] = useState(true);
  const [tab, setTab] = useState("Kernel");
  const [summary, setSummary] = useState<RunSelectionSummary | null>(null);
  const [result, setResult] = useState<ExecutionResult | null>(null);
  const [backupOn, setBackupOn] = useState(true);
  const [backupCapability, setBackupCapability] = useState<BatchBackupCapability | null>(null);
  const [backupError, setBackupError] = useState<string | null>(null);
  const [apexLive, setApexLive] = useState<ApexLiveProgress | null>(null);
  const [oneClickLive, setOneClickLive] = useState<OneClickLiveProgress | null>(null);
  const [elapsedMs, setElapsedMs] = useState<number>(0);
  const [lastBatchId, setLastBatchId] = useState<string>("");
  const [rollingBack, setRollingBack] = useState(false);
  const runningRef = useRef(false);
  const activeRunIdRef = useRef<string>("");
  const lastOneClickEventAtRef = useRef<number>(0);
  const started = useRef(0);
  const cancelRef = useRef(false);
  const completeRef = useRef(onComplete);
  completeRef.current = onComplete;
  const startRef = useRef(onExecutionStart);
  startRef.current = onExecutionStart;
  const resultRef = useRef(onExecutionResult);
  resultRef.current = onExecutionResult;
  const runningChangeRef = useRef(onExecutionRunningChange);
  runningChangeRef.current = onExecutionRunningChange;
  const restartNoted = items?.filter((i) => Boolean(i && i.restart)).length ?? 0;
  const highRiskItems = items?.filter((i) => Boolean(i && i.risk === "HIGH")) ?? [];

  const phaseRef = useRef<Phase>("approve");
  phaseRef.current = phase;
  useEffect(() => {
    // Reopening while a run is in flight shows the same run instead of resetting it.
    if (open && phaseRef.current !== "running") {
      cancelRef.current = false;
      setPhase("approve");
      setSummary(null);
      setResult(null);
      setBackupOn(true);
      setBackupCreated(true);
      setBackupCapability(null);
      setBackupError(null);
      setApexLive(null);
      setOneClickLive(null);
      setElapsedMs(0);
      setLastBatchId("");
      activeRunIdRef.current = "";
      setBackupName(`Before ${profile} optimization`);
    }
  }, [open, profile]);

  // Live visual stopwatch (never modifies percentage or counts)
  useEffect(() => {
    if (phase !== "running") return;
    const id = window.setInterval(() => {
      if (started.current > 0) setElapsedMs(Date.now() - started.current);
    }, 1000);
    return () => window.clearInterval(id);
  }, [phase]);

  // Snapshot recovery for 1-Click runs on missed events or reconnect (never resets or fabricates)
  useEffect(() => {
    if (phase !== "running" || profile !== "1-Click" || !connected) return;
    const poll = async () => {
      const rid = activeRunIdRef.current;
      if (!rid || runningRef.current === false) return;
      if (lastOneClickEventAtRef.current > 0 && Date.now() - lastOneClickEventAtRef.current < 2000) return;
      try {
        const snap = await sendHostRequest<Record<string, unknown>>("oneclick:status", { runId: rid }, 8000);
        if (!snap || typeof snap !== "object") return;
        if (String(snap["runId"] ?? snap["RunId"] ?? "") !== rid) return;
        const parsed = parseOneClickProgress(snap, runCount);
        if (!parsed) return;
        setOneClickLive((prev) => {
          if (prev && prev.runId === rid && prev.completedCount > parsed.completedCount) return prev;
          return parsed;
        });
      } catch {
        /* ignore transient poll error */
      }
    };
    void poll();
    const id = window.setInterval(() => { void poll(); }, 2000);
    return () => window.clearInterval(id);
  }, [phase, profile, connected, runCount]);

  const confirmOperations = (items ?? []).filter((i): i is RunItem => Boolean(i && i.id)).map((i) => ({
    id: i.id,
    name: i.title || i.id,
    risk: i.risk,
    category: i.category ?? displayName(profile),
    description: i.description,
    restart: i.restart,
    eligible: i.eligible,
    blockedReason: i.blockedReason,
    action: i.action,
    target: i.target,
  }));
  const confirmWarnings = emulatorRequest?.dangerWarning ? [emulatorRequest.dangerWarning] : [];

  const capOpsKey = confirmOperations.map((o) => o.id).join("|");
  useEffect(() => {
    if (!open || !connected || !hasNativeBackend()) {
      setBackupCapability(null);
      return;
    }
    let stale = false;
    void sendHostRequest(
      "backup:resolve-capabilities",
      {
        route: emulatorRequest?.route ?? "",
        profile,
        operations: confirmOperations.map((o) => ({
          id: o.id,
          category: o.category ?? profile,
          title: o.name,
          action: "action" in o ? o.action : undefined,
          target: "target" in o ? o.target : undefined,
        })),
      },
      10000,
    )
      .then((res) => {
        if (stale) return;
        setBackupCapability(normalizeBackupCapability(res));
      })
      .catch(() => {
        if (!stale) setBackupCapability(null);
      });
    return () => {
      stale = true;
    };
  }, [open, connected, profile, emulatorRequest?.route, capOpsKey]);

  const startExecution = async (withBackup: boolean) => {
    if (!hasNativeBackend()) {
      notifyBackendRequired(`${profile} optimization`);
      return;
    }
    // One execution request per confirmation, even if Confirm fires twice.
    if (runningRef.current) return;
    runningRef.current = true;
    runningChangeRef.current?.(true);
    cancelRef.current = false;
    const effectiveWithBackup = Boolean(withBackup && backupCapability?.supportsBackup);
    const isOneClick = profile === "1-Click";
    const runId = isOneClick ? `oc-${Date.now()}-${Math.random().toString(36).slice(2, 8)}` : "";
    activeRunIdRef.current = runId;
    lastOneClickEventAtRef.current = 0;
    setOneClickLive(null);
    setElapsedMs(0);
    setBackupError(null);
    const effectiveItems = confirmOperations;
    const effectiveCount = effectiveItems.length || count;
    setBackupCreated(effectiveWithBackup);
    setRunCount(effectiveCount);
    setPhase("running");
    setRunStage(effectiveWithBackup ? "safety" : "execution");
    started.current = Date.now();
    startRef.current?.(effectiveCount);

    const reqIds = effectiveItems.map((i) => i.id);
    const reqTitles = effectiveItems.map((i) => ({ id: i.id, title: i.name || i.id }));
    const isApex = profile === "APEX Optimization";
    if (isApex) {
      setApexLive({
        percent: 2,
        stageName: "ANALYZING",
        status: "Initializing APEX Optimization batch...",
        currentOperation: "Preparing execution",
        completedCount: 0,
        totalCount: reqIds.length,
        succeededCount: 0,
        failedCount: 0,
        skippedCount: 0,
      });
    }
    const unsubProgress = isOneClick
      ? subscribeHostEvent("oneclick:progress", (ev) => {
          const parsed = parseOneClickProgress(ev, reqIds.length);
          if (!parsed) return;
          if (parsed.runId && activeRunIdRef.current && parsed.runId !== activeRunIdRef.current) return;
          lastOneClickEventAtRef.current = Date.now();
          if (parsed.stage === "VERIFYING") setRunStage("verification");
          else if (parsed.stage === "QUEUED" || parsed.stage === "STARTING" || parsed.stage === "RUNNING") setRunStage("execution");
          setOneClickLive(parsed);
        })
      : isApex
      ? subscribeHostEvent("apex:progress", (ev) => {
          const pct = Number(ev["percent"] ?? ev["Percent"] ?? 0);
          const st = String(ev["status"] ?? ev["Status"] ?? "");
          const curOp = String(ev["currentOperation"] ?? ev["CurrentOperation"] ?? "");
          const stage = String(ev["stageName"] ?? ev["StageName"] ?? "");
          const completed = Number(ev["completedCount"] ?? ev["CompletedCount"] ?? 0);
          const total = Number(ev["totalCount"] ?? ev["TotalCount"] ?? reqIds.length);
          const succeeded = Number(ev["succeededCount"] ?? ev["SucceededCount"] ?? 0);
          const failed = Number(ev["failedCount"] ?? ev["FailedCount"] ?? 0);
          const skipped = Number(ev["skippedCount"] ?? ev["SkippedCount"] ?? 0);
          if (stage.toUpperCase().includes("VERIF")) setRunStage("verification");
          else if (stage.toUpperCase().includes("ELIG") || stage.toUpperCase().includes("ANALYZ")) setRunStage("eligibility");
          else if (stage) setRunStage("execution");
          setApexLive({
            percent: Number.isFinite(pct) ? Math.max(0, Math.min(99, pct)) : 0,
            stageName: stage,
            status: st,
            currentOperation: curOp,
            completedCount: Number.isFinite(completed) ? completed : 0,
            totalCount: Number.isFinite(total) ? total : reqIds.length,
            succeededCount: Number.isFinite(succeeded) ? succeeded : 0,
            failedCount: Number.isFinite(failed) ? failed : 0,
            skippedCount: Number.isFinite(skipped) ? skipped : 0,
          });
        })
      : emulatorRequest
        ? subscribeHostEvent(emulatorRequest.progressEvent || "emulator-debloater:progress", (ev) => {
            const pct = Number(ev["percent"] ?? ev["Percent"] ?? 0);
            const st = String(ev["status"] ?? ev["Status"] ?? "");
            const curOp = String(ev["currentOperation"] ?? ev["CurrentOperation"] ?? "");
            const stage = String(ev["stageName"] ?? ev["StageName"] ?? "");
            if (stage.toUpperCase().includes("VERIF")) setRunStage("verification");
            else if (stage) setRunStage("execution");
            setApexLive({
              percent: Number.isFinite(pct) ? Math.max(0, Math.min(99, pct)) : 0,
              stageName: stage,
              status: st,
              currentOperation: curOp,
              completedCount: Number(ev["completedCount"] ?? ev["CompletedCount"] ?? 0),
              totalCount: Number(ev["totalCount"] ?? ev["TotalCount"] ?? reqIds.length),
              succeededCount: Number(ev["succeededCount"] ?? ev["SucceededCount"] ?? 0),
              failedCount: Number(ev["failedCount"] ?? ev["FailedCount"] ?? 0),
              skippedCount: Number(ev["skippedCount"] ?? ev["SkippedCount"] ?? 0),
            });
          })
        : () => {};

    try {
      if (effectiveWithBackup) {
        try {
          if (backupCapability?.backupType === "ApplicationSnapshot") {
            const desc = backupName.trim() || `Before ${profile} optimization`;
            const created = (await sendHostRequest(
              "backup:create",
              {
                name: desc,
                notes: `Verified pre-optimization application backup before ${profile} execution`,
              },
              60000,
            )) as {
              transactionId?: string;
              TransactionId?: string;
              transaction?: { transactionId?: string; TransactionId?: string; status?: string; Status?: string };
              Transaction?: { transactionId?: string; TransactionId?: string; status?: string; Status?: string };
            };
            const tx = created?.transaction ?? created?.Transaction;
            const txId = String(
              tx?.transactionId ?? tx?.TransactionId ?? created?.transactionId ?? created?.TransactionId ?? "",
            ).trim();
            const txStatus = String(tx?.status ?? tx?.Status ?? "");
            if (!txId || txStatus.toUpperCase() === "BACKUP_WRITE_FAILED") {
              throw new Error("Application backup snapshot did not persist a verified transaction.");
            }
            const validation = (await sendHostRequest(
              "backup:validate",
              { transactionId: txId },
              20000,
            )) as { valid?: boolean; Valid?: boolean; reason?: string; Reason?: string };
            if (validation?.valid !== true && validation?.Valid !== true) {
              throw new Error(
                validation?.reason ?? validation?.Reason ?? "SHA-256 integrity validation failed for pre-optimization backup.",
              );
            }
          } else {
            const storageCheck = (await sendHostRequest("backup:verify-storage", {}, 15000)) as {
              valid?: boolean;
              Valid?: boolean;
              reason?: string;
              Reason?: string;
            } | null;
            if (storageCheck?.valid !== true && storageCheck?.Valid !== true) {
              throw new Error(
                storageCheck?.reason ?? storageCheck?.Reason ?? "Backup storage failed pre-flight write & readback verification.",
              );
            }
          }
        } catch (bkErr) {
          setBackupCreated(false);
          const msg = bkErr instanceof Error ? bkErr.message : String(bkErr);
          setBackupError(`Pre-optimization backup failed: ${msg}`);
          throw new Error(`BACKUP_FAILED: Pre-optimization backup failed: ${msg}`);
        }
        if (cancelRef.current) return;
      }

      setRunStage("execution");
      let raw: unknown;
      if (emulatorRequest) {
        const reqPayload = emulatorRequest.payload;
        raw = await sendHostRequest(emulatorRequest.route, reqPayload, emulatorRequest.timeoutMs ?? 180000);
      } else if (profile === "1-Click") {
        raw = await sendHostRequest("oneclick:execute", { selectedIds: reqIds, runId }, 120000);
      } else if (profile === "APEX Optimization") {
        raw = await sendHostRequest(
          "apex:execute",
          {
            profile: apexOptions?.profile ?? "MaximumPerformance",
            workloadFocus: apexOptions?.workloadFocus ?? "Universal",
            isCustomSelection: apexOptions?.isCustomSelection ?? true,
            selectedCandidateIds: reqIds,
            createRestorePoint: false,
            maxPasses: apexOptions?.maxPasses ?? 4,
          },
          300000,
        );
        const rObj = raw && typeof raw === "object" ? (raw as Record<string, unknown>) : null;
        const bid = rObj?.["backupBatchId"] ?? rObj?.["BackupBatchId"] ?? rObj?.["batchId"] ?? rObj?.["BatchId"];
        if (typeof bid === "string" && bid) setLastBatchId(bid);
      } else if (profile === "Input Latency") {
        const riskLevel = highRiskItems.length ? "High" : "Safe";
        raw = await sendHostRequest("input:apply", { riskLevel, selectedIds: reqIds }, 90000);
      } else if (profile === "Registry Intelligence") {
        raw = await sendHostRequest("registry:tweaks-apply", { ids: reqIds }, 90000);
      } else {
        raw = await sendHostRequest("tier:execute", { tierId: profile, selectedItemIds: reqIds }, 120000);
      }

      if (cancelRef.current) return;
      setRunStage("verification");
      const elapsed = Date.now() - started.current;
      const exec = normalizeBackendExecutionResult(
        raw,
        profile,
        emulatorRequest
          ? profile
          : profile === "APEX Optimization" && apexOptions?.profile
            ? `APEX Optimization · ${apexOptions.profile === "MaximumPerformance" ? "Maximum Performance" : apexOptions.profile}`
            : `${profile} Optimization`,
        reqTitles,
        elapsed,
      );
      const counts = countResults(exec.operations);
      const realSummary: RunSelectionSummary = {
        selected: count,
        operationCount: exec.operations.length || count,
        restartNoted,
        realChanges: counts.newlyApplied,
        verification: counts.failed > 0
          ? "Completed with failures"
          : counts.newlyApplied === 0 && counts.alreadyOptimized > 0
            ? `All ${counts.alreadyOptimized} operations are already in their desired optimal state.`
            : counts.succeeded > 0
              ? (counts.alreadyOptimized > 0
                  ? `${counts.newlyApplied} applied, ${counts.alreadyOptimized} already optimal`
                  : `${counts.succeeded} of ${Math.max(1, counts.requested - counts.skipped)} verified`)
              : "No eligible optimizations executed",
        elapsedMs: elapsed,
      };
      setResult(exec);
      setSummary(realSummary);
      setPhase("done");
      onCompleteRaw?.(raw);
      resultRef.current?.(exec);
      completeRef.current?.(realSummary);
      liveScanCoordinator.notifyOptimizationCompleted(profile);
      liveScanCoordinator.notifyOptimizationCompleted(`tier:${profile.toLowerCase()}`);
    } catch (err) {
      if (cancelRef.current) return;
      const msg = err instanceof Error ? err.message : String(err);
      const elapsed = Date.now() - started.current;
      const failExec: ExecutionResult = {
        module: profile,
        title: `${profile} Optimization`,
        error: msg,
        durationMs: elapsed,
        recovery: { available: false, label: "No changes committed" },
        operations: reqTitles.map((t) => ({
          id: t.id,
          title: t.title,
          status: "skipped",
          reason: `Execution aborted: ${msg}`,
        })),
      };
      const failSummary: RunSelectionSummary = {
        selected: count,
        operationCount: 0,
        restartNoted,
        realChanges: 0,
        verification: "Aborted before execution",
        elapsedMs: elapsed,
      };
      setResult(failExec);
      setSummary(failSummary);
      setPhase("done");
      resultRef.current?.(failExec);
      completeRef.current?.(failSummary);
    } finally {
      unsubProgress();
      runningRef.current = false;
      runningChangeRef.current?.(false);
    }
  };

  const tally = result ? countResults(result.operations) : null;
  const runState: ProgressStatus =
    phase === "cancelled" ? "Cancelled"
      : phase === "done" && result ? statusFromResult(result)
        : oneClickLive
          ? (oneClickLive.stage === "VERIFYING" ? "Verifying" : oneClickLive.stage === "QUEUED" ? "Initializing" : "Running")
          : runStage === "safety" ? "Preparing" : runStage === "eligibility" ? "Analyzing" : runStage === "verification" ? "Verifying" : "Running";
  const opsTotal = result
    ? (result.operations.length || count)
    : (oneClickLive ? oneClickLive.totalCount : (apexLive?.totalCount ?? runCount));
  const opsDone = result
    ? (tally ? tally.succeeded + tally.skipped + tally.failed + tally.unverified : null)
    : (oneClickLive ? oneClickLive.completedCount : (apexLive ? apexLive.completedCount : null));
  const livePercent = result
    ? progressPercent(opsDone, opsTotal, runState)
    : (oneClickLive ? oneClickLive.progressPercent : (apexLive ? apexLive.percent : progressPercent(opsDone, opsTotal, runState)));
  const liveCounts = tally
    ? { succeeded: tally.succeeded, skipped: tally.skipped, failed: tally.failed, unverified: tally.unverified }
    : oneClickLive
      ? {
          succeeded: oneClickLive.succeededCount,
          skipped: oneClickLive.skippedCount + oneClickLive.requiresAdminCount,
          failed: oneClickLive.failedCount,
          unverified: 0,
          pending: oneClickLive.remainingCount,
        }
      : apexLive
        ? { succeeded: apexLive.succeededCount, skipped: apexLive.skippedCount, failed: apexLive.failedCount, unverified: 0 }
        : null;
  const liveOneClickRows = oneClickLive && oneClickLive.operations.length > 0
    ? oneClickLive.operations.map(oneClickOpToDetailRow)
    : null;
  const activeStageBadge = phase === "done"
    ? runState.toUpperCase()
    : (oneClickLive?.stage ?? (runStage === "safety" ? "PREPARING" : runStage === "verification" ? "VERIFYING" : "WAITING"));
  const available: StageKey[] =
    profile === "APEX Optimization"
      ? (backupCreated ? ["safety", "eligibility", "execution", "verification", "completed"] : ["eligibility", "execution", "verification", "completed"])
      : (backupCreated ? ["safety", "execution", "verification", "completed"] : ["execution", "verification", "completed"]);

  const handleApexRollback = async () => {
    if (!hasNativeBackend()) return;
    setRollingBack(true);
    try {
      const rb = (await sendHostRequest("apex:rollback", { batchId: lastBatchId }, 60000)) as { success?: boolean; message?: string };
      if (rb?.success) toast.success("APEX rollback completed", { description: rb.message });
      else toast.warning("Rollback status", { description: rb?.message ?? "No reversible operations found." });
      liveScanCoordinator.notifyOptimizationCompleted(profile);
    } catch (err) {
      toast.error("Rollback failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setRollingBack(false);
    }
  };

  if (phase === "running" || phase === "cancelled" || phase === "done") {
    return (
      <OptimizationProgressModal
        progressKey={progressKey ?? profile}
        open={open}
        onClose={onClose}
        title={`${displayName(profile)} Optimization`}
        subtitle={`Applying ${runCount} selected optimization${runCount === 1 ? "" : "s"} through the desktop service`}
        icon={<Zap />}
        status={runState}
        percent={livePercent}
        completed={opsDone}
        total={opsTotal}
        elapsedMs={phase === "running" ? elapsedMs : (result?.durationMs ?? elapsedMs)}
        stageLabel={activeStageBadge}
        defaultDetailsOpen={profile === "1-Click"}
        continuesInBackground={true}
        stages={buildStages(available, runStage, runState)}
        counts={liveCounts}
        operation={
          phase === "done" && summary
            ? { name: result?.title ?? `${profile} Optimization`, description: summary.verification, category: profile, result: runState }
            : phase === "cancelled"
              ? { name: "Execution stopped", description: "Operations that already completed can be restored individually from Backup & Restore.", category: profile }
              : oneClickLive
                ? {
                    name: oneClickLive.operationName || `Step ${oneClickLive.currentIndex || 1} of ${oneClickLive.totalCount}`,
                    description: oneClickLive.failureReason
                      ? `Failed: ${oneClickLive.failureReason}`
                      : `${oneClickLive.completedCount} of ${oneClickLive.totalCount} processed · Stage: ${oneClickLive.stage} · ${oneClickLive.remainingCount} remaining`,
                    category: profile,
                  }
                : {
                    name: apexLive?.currentOperation || (runStage === "safety" ? "Creating application backup" : runStage === "verification" ? "Reading operation results" : !connected ? "Progress unavailable" : "Waiting for backend progress"),
                    description: apexLive?.status || (runStage === "safety" ? `Snapshot “${backupName}” is created and integrity-checked before any change.` : !connected ? "Desktop service connection interrupted; progress cannot be verified." : "Awaiting per-operation progress telemetry from desktop service."),
                    category: profile,
                  }
        }
        error={phase === "done" ? result?.error : undefined}
        details={phase === "running" ? (liveOneClickRows ?? undefined) : detailRowsFromResult(result)}
        onCancel={undefined}
        cancelLabel="Stop execution"
      >
        {phase === "done" && summary && result && (
          <div className="space-y-4">
          <ExecutionResultPanel result={result} />
          {profile === "APEX Optimization" && result.recovery?.available && (
            <div className="flex justify-end">
              <Btn size="sm" variant="secondary" loading={rollingBack} onClick={() => void handleApexRollback()}>
                <RotateCcw className="h-3.5 w-3.5" />
                Rollback Batch
              </Btn>
            </div>
          )}
          <KV
            k="Backup verification"
            v={
              !backupCapability?.supportsBackup
                ? "Not applicable (no automated backup for these operations)"
                : backupCreated
                  ? backupCapability.backupType === "ApplicationSnapshot"
                    ? `Snapshot “${backupName}” verified`
                    : `Verified (${backupCapability.verificationMethod || "SHA-256"})`
                  : "Skipped"
            }
          />
          <KV k="Restart noted in metadata" v={items ? summary.restartNoted : "—"} />
          <Details inline title="ADVANCED DETAILS" hint="4 subsystems">
            <Chips
              label="Advanced details subsystem"
              options={["Kernel", "Network", "Interrupts", "Protected"]}
              value={tab}
              onChange={setTab}
            />
            <div className="mt-2 rounded-lg border border-border bg-window p-3 text-xs text-muted-foreground">
              Subsystem execution results for {tab.toLowerCase()} appear here after a completed run.
            </div>
          </Details>
        </div>
        )}
      </OptimizationProgressModal>
    );
  }

  const supportsBackup = Boolean(backupCapability?.supportsBackup);
  const confirmBackupOption = supportsBackup && backupCapability
    ? {
        enabled: backupOn,
        onEnabledChange: (v: boolean) => {
          setBackupError(null);
          setBackupOn(v);
        },
        name: backupCapability.backupType === "ApplicationSnapshot" ? backupName : undefined,
        onNameChange: backupCapability.backupType === "ApplicationSnapshot" ? setBackupName : undefined,
        label: "Create and verify a backup before optimization",
        description: backupCapability.backupDescription,
        storageLocation: backupCapability.backupLocation,
        restoreSupported: backupCapability.restoreSupported,
        verificationMethod: backupCapability.verificationMethod,
        supportedCount: backupCapability.backupSupportedCount,
        totalCount: backupCapability.totalSelectedCount,
        supportedIds: backupCapability.supportedOperationIds,
        unsupportedIds: backupCapability.unsupportedOperationIds,
        error: backupError ?? undefined,
        offWarning: "No pre-optimization backup will be created before running these changes.",
      }
    : undefined;

  return (
    <UniversalOptimizationConfirmModal
      progressKey={progressKey ?? profile}
      open={open && phase === "approve"}
      onCancel={onClose}
      onConfirm={() => { void startExecution(supportsBackup && backupOn); }}
      title={confirmTitle ?? `${displayName(profile)} Optimization`}
      description={`Review the ${confirmOperations.length} selected optimization${confirmOperations.length === 1 ? "" : "s"} before anything is applied.`}
      icon={<Zap />}
      operations={confirmOperations}
      safety={[
        { label: "Eligibility", value: "Rechecked at execution" },
        {
          label: "Rollback",
          value: !backupCapability
            ? "Verified by desktop service"
            : backupCapability.restoreSupported
              ? "Automatic transaction rollback"
              : supportsBackup
                ? "Snapshot capture only"
                : "Not reversible via automatic rollback",
        },
        {
          label: "Recovery",
          value: !backupCapability
            ? (emulatorRequest?.backupNote ? emulatorRequest.backupNote : "Resolving backup capability…")
            : supportsBackup
              ? (backupCapability.restoreSupported ? "Verified Backup Vault & Rollback" : "Snapshot capture only")
              : (backupCapability.backupDescription || "No automated backup available"),
        },
        { label: "Restart noted", value: restartNoted ? `${restartNoted} item${restartNoted === 1 ? "" : "s"}` : "None" },
      ]}
      warnings={confirmWarnings.length > 0 ? confirmWarnings : undefined}
      backup={confirmBackupOption}
    />
  );
}

/** Module names shown to the user; internal profile identifiers stay unchanged for IPC. */
function displayName(profile: string): string {
  if (profile === "Input Latency") return "Input";
  return profile;
}

export { OpProgress };
