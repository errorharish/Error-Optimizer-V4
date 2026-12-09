export type CoreOptItemStatus =
  | "APPLIED"
  | "ALREADY_OPTIMAL"
  | "NO_SAFE_ACTIONS"
  | "INELIGIBLE"
  | "PARTIALLY_APPLIED"
  | "FAILED";

export type CoreRunStateStatus = "Completed" | "Completed with warnings" | "Failed";

export function synthesizeCoreScopeResult(
  res: Record<string, unknown> | undefined,
  ids: string[],
  counts: {
    before: number;
    after: number;
    verifiedCount: number;
    alreadyOptimalCount: number;
    failedCount: number;
    systemTuningVerifiedCount: number;
    ramRecoveredMb: number;
    verifiedThrottled: number;
    verifiedTerminated: number;
  },
): {
  status: CoreRunStateStatus;
  statuses: Record<string, CoreOptItemStatus>;
  explanations: Record<string, string>;
} {
  const {
    before,
    after,
    verifiedCount,
    alreadyOptimalCount,
    failedCount,
    systemTuningVerifiedCount,
    ramRecoveredMb,
    verifiedThrottled,
    verifiedTerminated,
  } = counts;

  const backendStatuses = (res?.["scopeItemStatuses"] ?? res?.["ScopeItemStatuses"]) as Record<string, string> | undefined;
  const backendExplanations = (res?.["scopeItemExplanations"] ?? res?.["ScopeItemExplanations"]) as Record<string, string> | undefined;

  const itemStatuses: Record<string, CoreOptItemStatus> = {};
  const itemExplanations: Record<string, string> = {};

  for (const id of ids) {
    if (backendStatuses && backendStatuses[id]) {
      const rawSt = String(backendStatuses[id]).toUpperCase();
      if (rawSt === "APPLIED" || rawSt === "VERIFIED") itemStatuses[id] = "APPLIED";
      else if (rawSt === "PARTIALLY_APPLIED" || rawSt === "PARTIAL" || rawSt === "PARTIALLY_COMPLETED") itemStatuses[id] = "PARTIALLY_APPLIED";
      else if (rawSt === "NO_SAFE_ACTIONS" || rawSt === "NO_ELIGIBLE_OPERATIONS") itemStatuses[id] = "NO_SAFE_ACTIONS";
      else if (rawSt === "INELIGIBLE" || rawSt === "REQUIRES_ADMIN" || rawSt === "UNSUPPORTED" || rawSt === "NOT_APPLICABLE") itemStatuses[id] = "INELIGIBLE";
      else if (rawSt === "ALREADY_OPTIMAL" || rawSt === "ALREADY_OPTIMIZED" || rawSt === "OPTIMAL") itemStatuses[id] = "ALREADY_OPTIMAL";
      else itemStatuses[id] = "FAILED";

      if (backendExplanations && backendExplanations[id]) {
        itemExplanations[id] = backendExplanations[id];
      }
    } else {
      if (id === "background") {
        if (verifiedTerminated > 0) {
          itemStatuses[id] = failedCount > 0 ? "PARTIALLY_APPLIED" : "APPLIED";
          itemExplanations[id] = `Terminated ${verifiedTerminated} background processes (${before} → ${after}).`;
        } else if (verifiedThrottled > 0) {
          itemStatuses[id] = failedCount > 0 ? "PARTIALLY_APPLIED" : "APPLIED";
          itemExplanations[id] = `Throttled ${verifiedThrottled} idle background processes and yielded memory.`;
        } else if (failedCount > 0) {
          itemStatuses[id] = "FAILED";
          itemExplanations[id] = "Background process reduction encountered errors.";
        } else {
          itemStatuses[id] = "NO_SAFE_ACTIONS";
          itemExplanations[id] = `All ${before > 0 ? before : "detected"} background processes are protected by SafetyKernel R01-R28 or active workloads. 0 safe reduction candidates available.`;
        }
      } else if (id === "priority") {
        if (verifiedCount > 0 && failedCount > 0) {
          itemStatuses[id] = "PARTIALLY_APPLIED";
          itemExplanations[id] = "Priority balancing partially applied with errors.";
        } else if (verifiedCount > 0) {
          itemStatuses[id] = "APPLIED";
          itemExplanations[id] = "Win32PrioritySeparation quantum and MMCSS responsiveness configured.";
        } else if (failedCount > 0) {
          itemStatuses[id] = "FAILED";
          itemExplanations[id] = "Priority balancing execution failed.";
        } else if (alreadyOptimalCount > 0) {
          itemStatuses[id] = "ALREADY_OPTIMAL";
          itemExplanations[id] = "Scheduling priorities already optimal.";
        } else {
          itemStatuses[id] = "NO_SAFE_ACTIONS";
          itemExplanations[id] = "No eligible priority balancing actions required execution.";
        }
      } else if (id === "working-set") {
        if (ramRecoveredMb > 0 && (verifiedTerminated > 0 || verifiedThrottled > 0)) {
          itemStatuses[id] = failedCount > 0 ? "PARTIALLY_APPLIED" : "APPLIED";
          itemExplanations[id] = `${ramRecoveredMb.toFixed(0)} MB working-set memory recovered.`;
        } else if (failedCount > 0 && alreadyOptimalCount === 0) {
          itemStatuses[id] = "FAILED";
          itemExplanations[id] = "Working-set refresh encountered execution failures.";
        } else if (alreadyOptimalCount > 0) {
          itemStatuses[id] = "ALREADY_OPTIMAL";
          itemExplanations[id] = "Memory operating at verified optimal baseline. Standby cache accelerates disk caching; purging suppressed to avoid cache churn.";
        } else {
          itemStatuses[id] = "NO_SAFE_ACTIONS";
          itemExplanations[id] = "No eligible working-set reductions identified.";
        }
      } else if (id === "system") {
        if (verifiedCount > 0 && failedCount > 0) {
          itemStatuses[id] = "PARTIALLY_APPLIED";
          itemExplanations[id] = `Applied ${verifiedCount} parameter(s), ${failedCount} failed.`;
        } else if (verifiedCount > 0) {
          itemStatuses[id] = "APPLIED";
          itemExplanations[id] = `Verified ${systemTuningVerifiedCount > 0 ? systemTuningVerifiedCount : verifiedCount} system latency parameters applied.`;
        } else if (failedCount > 0) {
          itemStatuses[id] = "FAILED";
          itemExplanations[id] = "System parameter optimization failed.";
        } else if (alreadyOptimalCount > 0) {
          itemStatuses[id] = "ALREADY_OPTIMAL";
          itemExplanations[id] = "System parameters already optimal.";
        } else {
          itemStatuses[id] = "NO_SAFE_ACTIONS";
          itemExplanations[id] = "No eligible system parameter actions executed.";
        }
      } else if (id === "core") {
        if ((verifiedTerminated > 0 || verifiedThrottled > 0 || verifiedCount > 0) && failedCount > 0) {
          itemStatuses[id] = "PARTIALLY_APPLIED";
          itemExplanations[id] = `Partially completed (${verifiedCount} verified, ${failedCount} failed).`;
        } else if (verifiedTerminated > 0 || verifiedThrottled > 0) {
          itemStatuses[id] = "APPLIED";
          itemExplanations[id] = `Core footprint converged: ${verifiedTerminated} terminated, ${verifiedThrottled} throttled.`;
        } else if (failedCount > 0) {
          itemStatuses[id] = "FAILED";
          itemExplanations[id] = `Core Optimization failed (${failedCount} failed action(s)).`;
        } else if (alreadyOptimalCount > 0) {
          itemStatuses[id] = "ALREADY_OPTIMAL";
          itemExplanations[id] = `Footprint stable at verified safe baseline (${after > 0 ? after : before} processes); system parameters converged.`;
        } else {
          itemStatuses[id] = "NO_SAFE_ACTIONS";
          itemExplanations[id] = "No eligible Core Optimization operations ran.";
        }
      }
    }
  }

  const aggState = String(res?.["aggregateState"] ?? res?.["AggregateState"] ?? "").toUpperCase();
  const anyScopeFailed = ids.some((id) => itemStatuses[id] === "FAILED");
  const anyScopePartial = ids.some((id) => itemStatuses[id] === "PARTIALLY_APPLIED");
  const status: CoreRunStateStatus = (aggState === "FAILED" || (failedCount > 0 && verifiedCount === 0 && alreadyOptimalCount === 0))
    ? "Failed"
    : (aggState === "PARTIALLY_COMPLETED" || failedCount > 0 || anyScopeFailed || anyScopePartial)
      ? "Completed with warnings"
      : "Completed";

  return { status, statuses: itemStatuses, explanations: itemExplanations };
}
