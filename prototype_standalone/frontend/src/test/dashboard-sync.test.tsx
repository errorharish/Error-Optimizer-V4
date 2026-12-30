import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from "@tanstack/react-router";
import { Dashboard } from "@/components/optimizer/dashboard";
import { DemoProvider } from "@/components/optimizer/engine";

function renderDashboard() {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: "/",
    component: Dashboard,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([indexRoute]),
    history: createMemoryHistory({ initialEntries: ["/"] }),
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

function installDesktopMock(
  handler: (action: string, payload?: unknown) => unknown,
) {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id?: string; action: string; payload?: unknown };
    const reqId = req.id;
    if (!reqId) return;
    queueMicrotask(() => {
      if (req.action === "host:handshake") {
        listeners.forEach((fn) =>
          fn({
            data: {
              id: reqId,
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
      listeners.forEach((fn) => fn({ data: { id: reqId, ok: true, result } }));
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

  return {
    postMessage,
    emitTelemetry: (payload: Record<string, unknown>) => {
      listeners.forEach((fn) => fn({ data: { type: "telemetry", ...payload } }));
    },
  };
}

describe("Dashboard desktop backend synchronization", () => {
  afterEach(() => {
    cleanup();
    delete (window as unknown as Record<string, unknown>)["chrome"];
  });

  it("renders real health score, auto-optimize state, live telemetry, unavailable sensors, and system overview", async () => {
    let score = 91;
    let runNowCalls = 0;

    const mock = installDesktopMock((action) => {
      if (action === "system:health") {
        return { overallScore: score, overallHealthText: "Optimal", categories: [] };
      }
      if (action === "system:info") {
        return {
          hardware: {
            machineName: "WORKSTATION-PRO",
            osName: "Windows 11 Enterprise",
            osArchitecture: "64-bit",
            cpuName: "AMD Ryzen 9 7950X",
            gpuName: "AMD Radeon Graphics",
            ramSpec: "16 GB DDR5",
            ramUsableGb: 15.8,
            storageModel: "WD Black SN850X",
            uptimeSeconds: 9240,
          },
        };
      }
      if (action === "auto:get-state") {
        return {
          config: {
            enabled: true,
            paused: false,
            intervalMin: 15,
            tasks: ["mem-standby", "temp-windows"],
            autoBackup: true,
          },
          status: "Enabled",
          isRunning: false,
          nextRunUtc: new Date(Date.now() + 900_000).toISOString(),
          lastRunUtc: "2026-12-30T01:00:00.000Z",
          history: [
            { completed: 2, failed: 0 },
            { completed: 1, failed: 1 },
          ],
        };
      }
      if (action === "auto:run-now") {
        runNowCalls += 1;
        score = 95;
        return { ok: true, message: "Maintenance completed." };
      }
      return { ok: true };
    });

    renderDashboard();

    await waitFor(
      () => {
        expect(screen.getByRole("img", { name: /Performance score 91 out of 100/i })).toBeTruthy();
        expect(screen.getByTestId("score-number").textContent).toBe("91");
      },
      { timeout: 2500 },
    );

    expect(screen.getByTestId("dashboard-health-score").textContent).toContain("91% health score · verified");
    expect(screen.getByText("WORKSTATION-PRO")).toBeTruthy();
    expect(screen.getAllByText("AMD Ryzen 9 7950X").length).toBeGreaterThanOrEqual(2);
    expect(screen.getAllByText("WD Black SN850X").length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText("2 hours, 34 minutes")).toBeTruthy();
    expect(screen.getByText("Automation enabled")).toBeTruthy();
    expect(screen.getByText("2 safe optimizations")).toBeTruthy();
    expect(screen.getByText("3 done · 1 failed")).toBeTruthy();

    act(() => {
      mock.emitTelemetry({
        cpu: { loadPct: 42, tempC: 58 },
        ram: { usedGb: 8.4, totalGb: 16.0 },
        gpu: { loadPct: null, tempC: null },
        ssd: { activePct: 14, tempC: 37 },
        uptimeSeconds: 10860,
      });
    });

    await waitFor(() => {
      expect(screen.getByTestId("dashboard-metric-value-0").textContent).toBe("42%");
    });

    expect(screen.getByTestId("dashboard-metric-value-1").textContent).toBe("8.4 GB");
    expect(screen.getByText("of 16.0 GB available")).toBeTruthy();
    expect(screen.getByText("53% in use")).toBeTruthy();
    expect(screen.getByTestId("dashboard-metric-value-2").textContent).toBe("—");
    expect(screen.getByTestId("dashboard-metric-value-3").textContent).toBe("14%");
    expect(screen.getByText("3 hours, 1 minute")).toBeTruthy();
    expect(screen.getByTestId("dashboard-temperature-value").textContent).toBe("58°C");

    fireEvent.click(screen.getByRole("button", { name: "GPU" }));
    expect(screen.getByTestId("dashboard-temperature-value").textContent).toBe("N/A");
    expect(screen.getAllByText("Sensor unavailable").length).toBeGreaterThanOrEqual(2);

    fireEvent.click(screen.getByRole("button", { name: "Run now" }));
    await waitFor(
      () => {
        expect(runNowCalls).toBe(1);
        expect(screen.getByRole("img", { name: /Performance score 95 out of 100/i })).toBeTruthy();
        expect(screen.getByTestId("score-number").textContent).toBe("95");
      },
      { timeout: 2500 },
    );
  });
});
