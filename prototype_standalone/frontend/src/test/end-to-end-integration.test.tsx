import { describe, it, expect, beforeEach, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import {
  applyHandshakePayload,
  getConnectionSnapshot,
  isFeatureAvailable,
  markConnectionDisconnected,
  reconnectBackend,
} from "@/lib/eo/connectionStore";
import {
  assertHostActionSucceeded,
  normalizeBackendExecutionResult,
} from "@/lib/eo/hostRpc";
import { countResults } from "@/lib/eo/executionResult";
import { normalizeOptimizationCatalog } from "@/lib/eo/catalogContract";
import { parseRegistryScan } from "@/lib/eo/registryScan";
import { liveScanCoordinator } from "@/lib/eo/liveScanCoordinator";
import { getPageScan, resetPageScans, runPageScan } from "@/lib/eo/pageScan";
import { usePageScan } from "@/components/eo/usePageScan";

function ScanHarness({ task }: { task: () => Promise<void> }) {
  const scan = usePageScan("e2e-harness", task);
  return (
    <div>
      <span data-testid="phase">{scan.phase}</span>
      <span data-testid="ready">{String(scan.ready)}</span>
      <span data-testid="error">{scan.error ?? ""}</span>
    </div>
  );
}

describe("End-to-End Integration Invariants", () => {
  beforeEach(() => {
    resetPageScans();
    liveScanCoordinator.invalidate();
    markConnectionDisconnected("Reset test state");
  });

  it("distinguishes global CONNECTED from a specific degraded/disconnected feature provider", () => {
    applyHandshakePayload({
      healthy: true,
      hostConnected: true,
      hostEngineReady: true,
      serviceConnected: true,
      backendMode: "windows-service",
      features: {
        windowsServicePipe: { available: true, mode: "connected" },
        ramRegistry: {
          available: false,
          mode: "registry-inaccessible",
          reason: "HKLM SYSTEM Control registry key is inaccessible.",
        },
        gpuRegistry: { available: true, mode: "windows-service" },
      },
    });

    const snap = getConnectionSnapshot();
    expect(snap.phase).toBe("CONNECTED");
    expect(snap.serviceConnected).toBe(true);
    expect(isFeatureAvailable("gpuRegistry")).toBe(true);
    expect(isFeatureAvailable("ramRegistry")).toBe(false);
    expect(snap.features["ramRegistry"]?.reason).toContain("inaccessible");
  });

  it("triggers service:reconnect on manual reconnectBackend() and updates feature health", async () => {
    const listeners = new Set<(e: { data: unknown }) => void>();
    const postMessage = vi.fn((raw: string) => {
      const req = JSON.parse(raw) as { id: string; action: string };
      expect(req.action).toBe("service:reconnect");
      const reply = {
        id: req.id,
        ok: true,
        result: {
          healthy: true,
          hostConnected: true,
          hostEngineReady: true,
          serviceConnected: true,
          backendMode: "windows-service",
          features: {
            ramRegistry: { available: true, mode: "windows-service" },
          },
        },
      };
      queueMicrotask(() => {
        for (const fn of listeners) fn({ data: JSON.stringify(reply) });
      });
    });

    (window as unknown as { chrome?: unknown }).chrome = {
      webview: {
        postMessage,
        addEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.add(h),
        removeEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.delete(h),
      },
    };

    try {
      const next = await reconnectBackend();
      expect(postMessage).toHaveBeenCalledTimes(1);
      expect(next.phase).toBe("CONNECTED");
      expect(next.serviceConnected).toBe(true);
      expect(isFeatureAvailable("ramRegistry")).toBe(true);
    } finally {
      delete (window as unknown as { chrome?: unknown }).chrome;
    }
  });

  it("keeps usePageScan.ready false when a page-open scan fails instead of showing stale/ok state", async () => {
    const listeners = new Set<(e: { data: unknown }) => void>();
    (window as unknown as { chrome?: unknown }).chrome = {
      webview: {
        postMessage: () => {},
        addEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.add(h),
        removeEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.delete(h),
      },
    };
    applyHandshakePayload({
      healthy: true,
      hostConnected: true,
      hostEngineReady: true,
      serviceConnected: true,
      backendMode: "windows-service",
    });

    try {
      render(
        <ScanHarness
          task={async () => {
            throw new Error("RAM Registry provider unavailable");
          }}
        />,
      );

      await waitFor(() => {
        expect(screen.getByTestId("phase").textContent).toBe("error");
      });
      expect(screen.getByTestId("ready").textContent).toBe("false");
      expect(screen.getByTestId("error").textContent).toContain("RAM Registry provider unavailable");
      await runPageScan("e2e-other", async () => {}).promise;
      expect(getPageScan("e2e-other").phase).toBe("done");
    } finally {
      delete (window as unknown as { chrome?: unknown }).chrome;
    }
  });

  it("assertHostActionSucceeded rejects inner { success: false } payloads instead of showing fake success", () => {
    expect(() =>
      assertHostActionSucceeded({ success: false, message: "Registry key locked by policy." }),
    ).toThrow("Registry key locked by policy.");
    expect(() =>
      assertHostActionSucceeded({ Success: false, Message: "Restore failed." }),
    ).toThrow("Restore failed.");
    expect(() => assertHostActionSucceeded({ success: true })).not.toThrow();
  });

  it("marks verified:false as failed and never promotes partial counts or already-optimal ops to newlyApplied", () => {
    const res = normalizeBackendExecutionResult(
      {
        operations: [
          { id: "a", name: "Item A", success: true, verified: false, verifyDetail: "Read-back mismatch" },
          { id: "b", name: "Item B", alreadyOptimized: true, success: true },
          { id: "c", name: "Item C", success: true, verified: true },
        ],
      },
      "TestModule",
      "Test Run",
    );

    expect(res.operations[0]?.status).toBe("failed");
    expect(res.operations[0]?.reason).toBe("Read-back mismatch");
    const counts = countResults(res.operations);
    expect(counts.newlyApplied).toBe(1);
    expect(counts.alreadyOptimized).toBe(1);
    expect(counts.failed).toBe(1);

    const countFallback = normalizeBackendExecutionResult(
      { success: true, verifiedCount: 1, failedCount: 2, alreadyOptimizedCount: 1 },
      "Batch",
      "Batch Run",
      [
        { id: "1", title: "One" },
        { id: "2", title: "Two" },
        { id: "3", title: "Three" },
        { id: "4", title: "Four" },
      ],
    );
    expect(countFallback.operations.map((o) => o.status)).toEqual([
      "succeeded",
      "succeeded",
      "failed",
      "failed",
    ]);
    expect(countResults(countFallback.operations)).toMatchObject({
      alreadyOptimized: 1,
      newlyApplied: 1,
      failed: 2,
    });
  });

  it("never promotes UNKNOWN or READ_ONLY_AUDIT items to ELIGIBLE just because applicable=true", () => {
    const norm = normalizeOptimizationCatalog([
      { id: "audit-1", name: "Audit Entry", applicable: true, executionType: "READ_ONLY_AUDIT", risk: "LOW" },
      { id: "prot-1", name: "Protected Entry", applicable: true, eligibilityState: "PROTECTED_BY_POLICY", risk: "MEDIUM" },
      { id: "elig-1", name: "Eligible Entry", applicable: true, eligibilityState: "ELIGIBLE", risk: "SAFE" },
    ]);
    expect(norm.needsOptimizationItems.map((i) => i.id)).toEqual(["elig-1"]);
    expect(norm.ineligibleItems.map((i) => i.id)).toEqual(["audit-1", "prot-1"]);
  });

  it("liveScanCoordinator reads PascalCase Items/ExcludedItems from C# service payloads", async () => {
    const snap = await liveScanCoordinator.executeScan(
      "registry-intelligence",
      async () => ({
        ScanId: "svc-1",
        Items: [{ Id: "tweak-1", Name: "Tweak One", Risk: "SAFE", EligibilityState: "ELIGIBLE" }],
        ExcludedItems: [{ Id: "tweak-2", Name: "Tweak Two", Risk: "SAFE", EligibilityState: "ALREADY_OPTIMIZED" }],
      }),
      true,
    );
    expect(snap.scanId).toBe("svc-1");
    expect(snap.needsOptimization.map((i) => i.id)).toEqual(["tweak-1"]);
    expect(snap.alreadyOptimized.map((i) => i.id)).toEqual(["tweak-2"]);
  });

  it("parseRegistryScan preserves applicable=true and real counts for RAM Registry items even when AlreadyConfigured", () => {
    const parsedOpt = parseRegistryScan([
      {
        id: "val.svchost.split_threshold",
        name: "SvcHostSplitThresholdInKB",
        status: "AlreadyConfigured",
        isApplicable: true,
        isHardwareCompatible: true,
        restartRequired: true,
      },
    ]);
    expect(parsedOpt.items[0]?.applicable).toBe(true);
    expect(parsedOpt.items[0]?.alreadyOptimized).toBe(true);
    expect(parsedOpt.counts).toEqual({ total: 1, applicable: 0, hardwareGated: 0, restart: 1 });

    const parsedRec = parseRegistryScan([
      {
        id: "val.svchost.split_threshold",
        name: "SvcHostSplitThresholdInKB",
        status: "Recommended",
        isHardwareCompatible: true,
        restartRequired: true,
      },
    ]);
    expect(parsedRec.items[0]?.applicable).toBe(true);
    expect(parsedRec.items[0]?.canApply).toBe(true);
    expect(parsedRec.counts.applicable).toBe(1);
  });
});
