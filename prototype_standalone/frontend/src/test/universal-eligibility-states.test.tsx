import { describe, expect, it } from "vitest";
import { normalizeOptimizationCatalog } from "@/lib/eo/catalogContract";
import { optItemState } from "@/components/eo/kit";
import { hostOpStatus } from "@/lib/eo/executionResult";
import { normalizeBackendExecutionResult } from "@/lib/eo/hostRpc";
import { classifyDebloatState } from "@/lib/eo/debloatCenter";
import { synthesizeCoreScopeResult } from "@/lib/eo/coreOptimizationStatus";

describe("Universal 8-State Eligibility & Failure Contract", () => {
  it("preserves all 8 eligibility states distinctly without collapsing RequiresAdmin, PendingReboot, or Failed", () => {
    const rawCatalog = {
      items: [
        {
          id: "op.eligible",
          name: "Eligible Tweaks",
          category: "System",
          risk: "Low",
          eligibilityState: "ELIGIBLE",
          applicable: true,
        },
      ],
      excludedItems: [
        {
          id: "op.optimal",
          name: "Optimal Item",
          category: "System",
          risk: "Low",
          eligibilityState: "ALREADY_OPTIMAL",
          applicable: true,
        },
        {
          id: "op.admin",
          name: "Admin Required Item",
          category: "System",
          risk: "Low",
          eligibilityState: "REQUIRES_ADMIN",
          requiresAdmin: true,
          applicable: true,
        },
        {
          id: "op.reboot",
          name: "Pending Reboot Item",
          category: "System",
          risk: "Low",
          eligibilityState: "PENDING_REBOOT",
          requiresRestart: true,
        },
        {
          id: "op.unsupported",
          name: "Unsupported Item",
          category: "Hardware",
          risk: "Low",
          eligibilityState: "UNSUPPORTED",
        },
        {
          id: "op.ineligible",
          name: "Protected Item",
          category: "Safety",
          risk: "Protected",
          eligibilityState: "PROTECTED_BY_POLICY",
        },
      ],
    };

    const norm = normalizeOptimizationCatalog(rawCatalog, "test-8state");
    expect(norm.eligibleItems.map((i) => i.id)).toEqual(["op.eligible"]);
    expect(norm.alreadyOptimizedItems.map((i) => i.id)).toEqual(["op.optimal"]);

    const byId = Object.fromEntries(norm.items.map((i) => [i.id, i]));
    expect(byId["op.admin"]?.eligibilityState).toBe("REQUIRES_ADMIN");
    expect(byId["op.reboot"]?.eligibilityState).toBe("REQUIRES_REBOOT");
    expect(byId["op.unsupported"]?.eligibilityState).toBe("UNSUPPORTED");
    expect(byId["op.ineligible"]?.eligibilityState).toBe("BLOCKED_BY_SAFETY");

    expect(optItemState({ eligibilityState: "REQUIRES_ADMIN", ineligible: true })).toBe("requires_admin");
    expect(optItemState({ eligibilityState: "PENDING_REBOOT", ineligible: true })).toBe("pending_reboot");
    expect(optItemState({ eligibilityState: "FAILED", ineligible: true })).toBe("failed");
    expect(optItemState({ eligibilityState: "UNSUPPORTED", ineligible: true })).toBe("unsupported");
    expect(optItemState({ eligibilityState: "PROTECTED_BY_POLICY", ineligible: true })).toBe("protected");
    expect(optItemState({ done: true, isApplied: false })).toBe("optimal");
    expect(optItemState({ done: true, isApplied: true })).toBe("applied");

    expect(classifyDebloatState({ ineligible: true, eligibilityState: "REQUIRES_ADMIN" })).toBe("requires_admin");
    expect(classifyDebloatState({ ineligible: true, eligibilityState: "PENDING_REBOOT" })).toBe("pending_reboot");
    expect(classifyDebloatState({ ineligible: true, eligibilityState: "FAILED" })).toBe("failed");
  });

  it("preserves explicit failure, requiresAdmin, pendingReboot, and unsupported outcomes in hostOpStatus", () => {
    expect(hostOpStatus({ status: "REQUIRES_ADMIN", reason: "Run as Administrator" }).canonicalStatus).toBe("REQUIRES_ADMIN");
    expect(hostOpStatus({ status: "PENDING_REBOOT", reason: "Reboot required" }).canonicalStatus).toBe("PENDING_REBOOT");
    expect(hostOpStatus({ status: "UNSUPPORTED", reason: "PS/2 only hardware" }).canonicalStatus).toBe("UNSUPPORTED");

    const failedOp = hostOpStatus({ executed: true, ok: false, error: "HRESULT 0x80073CFA: Non-removable AppX" });
    expect(failedOp.status).toBe("failed");
    expect(failedOp.canonicalStatus).toBe("FAILED");
    expect(failedOp.reason).toContain("0x80073CFA");
  });

  it("preserves exact backend failure diagnostics and readback metadata without false success in normalizeBackendExecutionResult", () => {
    const raw = {
      success: false,
      message: "Applied 0 optimizations (1 failed)",
      operations: [
        {
          id: "mouse-queue",
          canonicalId: "queue.mouclass_size",
          title: "Mouse Class Data Queue Size",
          status: "failed",
          canonicalStatus: "FAILED",
          targetPath: "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Services\\mouclass\\Parameters\\MouseDataQueueSize",
          beforeState: "100",
          afterState: "100",
          nativeErrorCode: "0x80070005",
          targetSid: "S-1-5-21-1000-1000-1000-1001",
          executionIdentity: "NT AUTHORITY\\SYSTEM",
          reason: "Registry write failed (0x80070005): Access is denied",
        },
        {
          id: "usb-suspend",
          canonicalId: "usb.selective_suspend",
          title: "USB Selective Suspend",
          status: "skipped",
          canonicalStatus: "REQUIRES_ADMIN",
          targetPath: "Power Plan: USB Selective Suspend",
          nativeErrorCode: "0x800702E4",
          reason: "Administrator privileges are required.",
        },
      ],
    };

    const exec = normalizeBackendExecutionResult(raw, "Input Latency", "Input Latency Optimization", [
      { id: "mouse-queue", title: "Mouse Class Data Queue Size" },
      { id: "usb-suspend", title: "USB Selective Suspend" },
    ]);

    expect(exec.operations).toHaveLength(2);
    expect(exec.operations[0]?.status).toBe("failed");
    expect(exec.operations[0]?.reason).toContain("0x80070005");
    expect(exec.operations[0]?.detail).toContain("Code: 0x80070005");
    expect(exec.operations[0]?.detail).toContain("SID: S-1-5-21-1000-1000-1000-1001");
    expect(exec.operations[1]?.status).toBe("skipped");
    expect(exec.operations[1]?.canonicalStatus).toBe("REQUIRES_ADMIN");
  });

  it("never maps Core Optimization failed, partially applied, or unknown backend states to ALREADY_OPTIMAL", () => {
    const scopeRes = synthesizeCoreScopeResult(
      {
        aggregateState: "PARTIALLY_COMPLETED",
        scopeItemStatuses: {
          background: "NO_SAFE_ACTIONS",
          priority: "INELIGIBLE",
          system: "PARTIALLY_APPLIED",
          core: "UNKNOWN_WEIRD_STATE",
        },
        scopeItemExplanations: {
          priority: "Target owned by Pro.",
        },
      },
      ["background", "priority", "working-set", "system", "core"],
      {
        before: 100,
        after: 100,
        verifiedCount: 1,
        alreadyOptimalCount: 0,
        failedCount: 1,
        systemTuningVerifiedCount: 1,
        ramRecoveredMb: 0,
        verifiedThrottled: 0,
        verifiedTerminated: 0,
      },
    );

    expect(scopeRes.status).toBe("Completed with warnings");
    expect(scopeRes.statuses["background"]).toBe("NO_SAFE_ACTIONS");
    expect(scopeRes.statuses["priority"]).toBe("INELIGIBLE");
    expect(scopeRes.statuses["system"]).toBe("PARTIALLY_APPLIED");
    expect(scopeRes.statuses["core"]).toBe("FAILED");
    expect(scopeRes.statuses["working-set"]).toBe("FAILED");
  });

  it("marks omitted-status Core Optimization runs as Failed (never ALREADY_OPTIMAL) when verifiedCount is 0 and failedCount > 0", () => {
    const failedRun = synthesizeCoreScopeResult(
      { aggregateState: "FAILED" },
      ["background", "priority", "working-set", "system", "core"],
      {
        before: 95,
        after: 95,
        verifiedCount: 0,
        alreadyOptimalCount: 0,
        failedCount: 3,
        systemTuningVerifiedCount: 0,
        ramRecoveredMb: 0,
        verifiedThrottled: 0,
        verifiedTerminated: 0,
      },
    );

    expect(failedRun.status).toBe("Failed");
    expect(Object.values(failedRun.statuses).every((st) => st === "FAILED")).toBe(true);
  });

  it("preserves Registry Intelligence pre-execution ELIGIBLE status separately from post-execution VERIFIED and INELIGIBLE", () => {
    const planPayload = {
      moduleId: "RegistryIntelligence",
      items: [
        {
          id: "tweak.network.lanman_bw",
          name: "Disable SMB Bandwidth Throttling",
          category: "Network",
          risk: "Low",
          eligibilityState: "ELIGIBLE",
          executionState: "NOT_STARTED",
          finalResult: "NOT_EXECUTED",
          canonicalStatus: "ELIGIBLE",
          isActionable: true,
          skippedReason: null,
        },
      ],
      excludedItems: [
        {
          id: "tweak.mmcss.responsiveness",
          name: "MMCSS System Responsiveness",
          category: "System",
          risk: "Safe",
          eligibilityState: "ALREADY_OPTIMIZED",
          executionState: "NOT_STARTED",
          finalResult: "ALREADY_OPTIMIZED",
          canonicalStatus: "ALREADY_OPTIMIZED",
          isActionable: false,
        },
        {
          id: "tweak.gpu.preemption",
          name: "Disable GPU Preemption",
          category: "GPU",
          risk: "High",
          eligibilityState: "INELIGIBLE",
          executionState: "NOT_STARTED",
          finalResult: "INELIGIBLE",
          canonicalStatus: "INELIGIBLE",
          isActionable: false,
          reason: "Value does not exist on this subsystem.",
        },
      ],
    };

    const norm = normalizeOptimizationCatalog(planPayload, "registry-intelligence");
    expect(norm.eligibleItems.map((i) => i.id)).toEqual(["tweak.network.lanman_bw"]);
    expect(norm.eligibleItems[0]?.partition).toBe("NEEDS_OPTIMIZATION");
    expect(norm.eligibleItems[0]?.isSelectable).toBe(true);
    expect(norm.alreadyOptimizedItems.map((i) => i.id)).toEqual(["tweak.mmcss.responsiveness"]);
    expect(norm.ineligibleItems.map((i) => i.id)).toEqual(["tweak.gpu.preemption"]);

    const verifiedOp = hostOpStatus({
      id: "tweak.network.lanman_bw",
      executed: true,
      ok: true,
      verified: true,
      executionState: "VERIFIED",
      finalResult: "APPLIED_AND_VERIFIED",
      canonicalStatus: "VERIFIED",
    });
    expect(verifiedOp.status).toBe("succeeded");
    expect(verifiedOp.canonicalStatus).toBe("VERIFIED");

    const preExecOp = hostOpStatus({
      id: "tweak.network.lanman_bw",
      executed: false,
      ok: false,
      verified: false,
      eligibilityState: "ELIGIBLE",
      executionState: "NOT_STARTED",
      finalResult: "NOT_EXECUTED",
      canonicalStatus: "ELIGIBLE",
      skippedReason: null,
    });
    expect(preExecOp.status).toBe("skipped");
    expect(preExecOp.canonicalStatus).not.toBe("VERIFIED");
  });
});
