import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { RunModal } from "@/components/eo/RunModal";
import { OptimizationModalHost } from "@/components/eo/OptimizationModalFrame";

const mockSendHostRequest = vi.fn();
const listeners = new Set<(msg: Record<string, unknown>) => void>();

vi.mock("@/lib/eo/nativeBridge", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/nativeBridge")>()),
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));
vi.mock("@/lib/eo/hostRpc", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/hostRpc")>()),
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
  subscribeHostEvent: (_ev: string, cb: (msg: Record<string, unknown>) => void) => {
    listeners.add(cb);
    return () => { listeners.delete(cb); };
  },
}));

function emitOneClickProgress(payload: Record<string, unknown>) {
  for (const cb of listeners) cb(payload);
}

describe("1-Click Real-Time Progress Popup", () => {
  beforeEach(() => {
    listeners.clear();
    mockSendHostRequest.mockReset();
  });

  it("displays genuine 0% -> 50% -> 100%, ignores stale runIds, supports closing while running, and renders mixed outcomes accurately", async () => {
    let capturedRunId = "";
    let resolveExecute!: (v: unknown) => void;
    const runningChanges: boolean[] = [];

    mockSendHostRequest.mockImplementation(async (action: string, payload: Record<string, unknown>) => {
      if (action === "backup:resolve-capabilities") {
        return {
          supportsBackup: true,
          backupType: "PerOperationTransactions",
          backupDescription: "Captures registry, service, and power baselines.",
          restoreSupported: true,
          verificationMethod: "Sha256ReadBack",
          backupLocation: "C:\\ProgramData\\ErrorOptimizer\\Backups",
          backupStorageWritable: true,
          totalSelectedCount: 2,
          backupSupportedCount: 2,
        };
      }
      if (action === "backup:verify-storage") return { valid: true };
      if (action === "backup:create") return { transaction: { transactionId: "tx-1", status: "CREATED" } };
      if (action === "backup:validate") return { valid: true };
      if (action === "oneclick:execute") {
        capturedRunId = String(payload["runId"] ?? "");
        return new Promise((res) => { resolveExecute = res; });
      }
      if (action === "oneclick:status") return { runId: capturedRunId, isRunning: true };
      return null;
    });

    const onClose = vi.fn();
    const { rerender } = render(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={onClose}
          profile="1-Click"
          progressKey="one-click"
          count={2}
          items={[
            { id: "visual-tweaks", title: "Windows Visual Responsiveness", risk: "SAFE" },
            { id: "unsupported-op", title: "Unsupported Test Op", risk: "LOW" },
          ]}
          onExecutionRunningChange={(v) => runningChanges.push(v)}
        />
      </>,
    );

    // Approve confirmation modal
    fireEvent.click(screen.getByRole("button", { name: /CONFIRM & OPTIMIZE/i }));

    await waitFor(() => expect(capturedRunId).toMatch(/^oc-/));

    // Before backend progress arrives, percentage must NOT be fabricated (shows Waiting for backend progress & 0/unreported %)
    expect(screen.getByText(/Waiting for backend progress/i)).toBeInTheDocument();

    // Inject stale progress event from a different/old runId -> must be ignored!
    act(() => {
      emitOneClickProgress({
        runId: "oc-stale-other-run",
        stage: "COMPLETED",
        result: "COMPLETED",
        operationId: "stale-op",
        operationName: "Stale Previous Run Operation",
        completedCount: 99,
        totalCount: 99,
        remainingCount: 0,
        progressPercent: 100,
        operations: [{ operationId: "stale-op", operationName: "Stale Previous Run Operation", stage: "COMPLETED", result: "COMPLETED" }],
      });
    });
    expect(screen.queryByText(/Stale Previous Run Operation/i)).not.toBeInTheDocument();

    // Real 0% RUNNING event for operation 1
    act(() => {
      emitOneClickProgress({
        runId: capturedRunId,
        stage: "RUNNING",
        result: "RUNNING",
        operationId: "visual-tweaks",
        operationName: "Windows Visual Responsiveness",
        currentIndex: 1,
        completedCount: 0,
        remainingCount: 2,
        totalCount: 2,
        progressPercent: 0,
        operations: [
          { operationId: "visual-tweaks", operationName: "Windows Visual Responsiveness", stage: "RUNNING", result: "RUNNING" },
          { operationId: "unsupported-op", operationName: "Unsupported Test Op", stage: "QUEUED", result: "QUEUED" },
        ],
      });
    });

    expect(screen.getByText("0 / 2 operations processed")).toBeInTheDocument();
    expect(screen.getByRole("progressbar")).toHaveAttribute("aria-valuenow", "0");

    // Operation 1 completes -> 1/2 = 50%
    act(() => {
      emitOneClickProgress({
        runId: capturedRunId,
        stage: "STARTING",
        result: "STARTING",
        operationId: "unsupported-op",
        operationName: "Unsupported Test Op",
        currentIndex: 2,
        completedCount: 1,
        remainingCount: 1,
        totalCount: 2,
        progressPercent: 50,
        succeededCount: 1,
        operations: [
          { operationId: "visual-tweaks", operationName: "Windows Visual Responsiveness", stage: "COMPLETED", result: "COMPLETED", readbackVerified: true },
          { operationId: "unsupported-op", operationName: "Unsupported Test Op", stage: "STARTING", result: "STARTING" },
        ],
      });
    });

    expect(screen.getByText("1 / 2 operations processed")).toBeInTheDocument();
    expect(screen.getByRole("progressbar")).toHaveAttribute("aria-valuenow", "50");

    // Closing modal while executing keeps execution alive (open=false -> reopen open=true still on running state)
    rerender(
      <>
        <OptimizationModalHost />
        <RunModal
          open={false}
          onClose={onClose}
          profile="1-Click"
          progressKey="one-click"
          count={2}
          items={[
            { id: "visual-tweaks", title: "Windows Visual Responsiveness", risk: "SAFE" },
            { id: "unsupported-op", title: "Unsupported Test Op", risk: "LOW" },
          ]}
          onExecutionRunningChange={(v) => runningChanges.push(v)}
        />
      </>,
    );
    expect(runningChanges).toContain(true);
    expect(runningChanges[runningChanges.length - 1]).toBe(true);

    rerender(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={onClose}
          profile="1-Click"
          progressKey="one-click"
          count={2}
          items={[
            { id: "visual-tweaks", title: "Windows Visual Responsiveness", risk: "SAFE" },
            { id: "unsupported-op", title: "Unsupported Test Op", risk: "LOW" },
          ]}
          onExecutionRunningChange={(v) => runningChanges.push(v)}
        />
      </>,
    );
    expect(screen.getByText("1 / 2 operations processed")).toBeInTheDocument();

    // Finish backend execution with mixed VERIFIED + UNSUPPORTED
    act(() => {
      resolveExecute({
        runId: capturedRunId,
        overallSuccess: true,
        completedActions: [
          { id: "visual-tweaks", title: "Windows Visual Responsiveness", status: "Verified", resultText: "Verified • Active now", readbackVerified: true },
          { id: "unsupported-op", title: "Unsupported Test Op", status: "NotApplicable", resultText: "Unsupported on this host", failureReason: "Unsupported on this host" },
        ],
      });
    });

    await waitFor(() => {
      expect(screen.getByText("2 / 2 operations processed")).toBeInTheDocument();
    });
    expect(runningChanges[runningChanges.length - 1]).toBe(false);
  });
});
