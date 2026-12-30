import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from "@tanstack/react-router";
import { Nexus } from "@/components/optimizer/workspaces";
import { DemoProvider } from "@/components/optimizer/engine";

function renderNexus() {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: "/nexus",
    component: Nexus,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([indexRoute]),
    history: createMemoryHistory({ initialEntries: ["/nexus"] }),
  });
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={qc}>
      <DemoProvider>
        <RouterProvider router={router} />
      </DemoProvider>
    </QueryClientProvider>,
  );
}

function installDesktopMock(handler: (action: string, payload?: unknown) => unknown) {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const calls: Array<{ action: string; payload?: unknown }> = [];
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id?: string; action: string; payload?: unknown };
    calls.push({ action: req.action, payload: req.payload });
    if (!req.id) return;
    queueMicrotask(() => {
      if (req.action === "host:handshake") {
        listeners.forEach((fn) =>
          fn({
            data: {
              id: req.id,
              ok: true,
              result: {
                ok: true,
                healthy: true,
                connected: true,
                overallHealthy: true,
                hostConnected: true,
                hostEngineReady: true,
                serviceConnected: true,
                backendMode: "desktop-host-engine",
                features: {},
              },
            },
          }),
        );
        return;
      }
      const result = handler(req.action, req.payload);
      listeners.forEach((fn) => fn({ data: { id: req.id, ok: true, result } }));
    });
  });

  Object.defineProperty(window, "chrome", {
    configurable: true,
    value: {
      webview: {
        postMessage,
        addEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.add(fn),
        removeEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.delete(fn),
      },
    },
  });

  return { calls };
}

describe("NEXUS 14-module desktop backend integration", () => {
  afterEach(() => {
    cleanup();
    delete (window as unknown as Record<string, unknown>)["chrome"];
  });

  it("wires One-Click, Registry Intelligence, Memory Cleanup polling, and Apex failure reporting", async () => {
    let toolStatusPolls = 0;
    const mock = installDesktopMock((action, payload) => {
      if (action === "oneclick:discover") {
        return {
          actions: [
            { id: "oc-1", isSelectable: true, alreadyOptimized: false },
            { id: "oc-2", isSelectable: false, alreadyOptimized: true },
          ],
        };
      }
      if (action === "oneclick:execute") {
        return { success: true, message: "1-Click executed 1 eligible action.", payload };
      }
      if (action === "registry:tweaks-scan") {
        return {
          items: [
            { id: "reg-1", eligible: true, isApplied: false },
            { id: "reg-2", eligible: true, isApplied: true },
          ],
        };
      }
      if (action === "registry:tweaks-apply") {
        return { success: true, status: "SUCCESS", message: "Registry Intelligence applied 1 tweak." };
      }
      if (action === "apex:execute") {
        return { success: false, resultState: "ABORTED", stopReason: "SafetyKernel blocked execution." };
      }
      if (action === "tools:execute") {
        return { jobId: "job-standby-1", state: "RUNNING" };
      }
      if (action === "tools:job-status") {
        toolStatusPolls += 1;
        return toolStatusPolls >= 1
          ? { jobId: "job-standby-1", state: "FAILED", error: "Requires Administrator privileges." }
          : { jobId: "job-standby-1", state: "RUNNING" };
      }
      return { ok: true };
    });

    renderNexus();

    // 1. One-Click Optimization (nexus-0)
    fireEvent.click(await screen.findByTestId("operation-nexus-0"));
    await waitFor(() => {
      expect(mock.calls.map((c) => c.action)).toContain("oneclick:execute");
    });
    const oneClickExec = mock.calls.find((c) => c.action === "oneclick:execute");
    expect(oneClickExec?.payload).toEqual({ selectedIds: ["oc-1"] });

    // 2. Registry Intelligence (nexus-2, Medium risk -> requires confirmation)
    fireEvent.click(screen.getByTestId("operation-nexus-2"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(mock.calls.map((c) => c.action)).toContain("registry:tweaks-apply");
    });
    const regExec = mock.calls.find((c) => c.action === "registry:tweaks-apply");
    expect(regExec?.payload).toEqual({ ids: ["reg-1"] });

    // 3. Apex Optimization (nexus-3, Medium risk -> requires confirmation) reports real failure
    fireEvent.click(screen.getByTestId("operation-nexus-3"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(screen.getByText("SafetyKernel blocked execution.")).toBeTruthy();
    });

    // 4. Memory Cleanup (nexus-9) polls tools:job-status and surfaces real FAILED state
    fireEvent.click(screen.getByTestId("operation-nexus-9"));
    await waitFor(
      () => {
        expect(toolStatusPolls).toBeGreaterThanOrEqual(1);
        expect(screen.getByText("Requires Administrator privileges.")).toBeTruthy();
      },
      { timeout: 2000 },
    );
  });

  it("maps remaining NEXUS modules to their exact backend RPCs and skips empty BIOS Safe / Debloat execution", async () => {
    const mock = installDesktopMock((action) => {
      if (action === "tier:scan" || action === "debloat:unified-scan") {
        return { items: [{ id: "already-1", eligible: true, isApplied: true }] };
      }
      return { success: true, message: `Executed ${action}` };
    });

    renderNexus();

    const expectedDirect: Array<[string, string, boolean]> = [
      ["operation-nexus-1", "input:apply", false],
      ["operation-nexus-4", "core-optimization:execute", false],
      ["operation-nexus-5", "registry:gpu-batch-apply", true],
      ["operation-nexus-8", "network:apply-quick", true],
      ["operation-nexus-10", "storage:run-cleanup", false],
      ["operation-nexus-11", "storage:run-cleanup", false],
    ];

    for (const [testId, expectedCmd, needsConfirm] of expectedDirect) {
      fireEvent.click(await screen.findByTestId(testId));
      if (needsConfirm) {
        fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
      }
      await waitFor(() => {
        expect(mock.calls.map((c) => c.action)).toContain(expectedCmd);
      });
    }

    // BIOS Safe & Debloat skip execute when 0 eligible unapplied items remain
    fireEvent.click(screen.getByTestId("operation-nexus-6"));
    fireEvent.click(screen.getByTestId("operation-nexus-7"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(mock.calls.some((c) => c.action === "tier:scan")).toBe(true);
      expect(mock.calls.some((c) => c.action === "debloat:unified-scan")).toBe(true);
    });
    expect(mock.calls.some((c) => c.action === "tier:execute")).toBe(false);
    expect(mock.calls.some((c) => c.action === "debloat:unified-execute")).toBe(false);

    // High-risk Windows Update Disable (nexus-12) requires confirmation then calls debloat:wu-disable
    fireEvent.click(screen.getByTestId("operation-nexus-12"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(mock.calls.some((c) => c.action === "debloat:wu-disable")).toBe(true);
    });

    // High-risk Windows Security Disable (nexus-13) requires confirmation then calls security:disable
    fireEvent.click(screen.getByTestId("operation-nexus-13"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(mock.calls.some((c) => c.action === "security:disable")).toBe(true);
    });
  });
});
