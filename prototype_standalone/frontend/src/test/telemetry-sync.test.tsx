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
import { Telemetry } from "@/components/optimizer/workspaces";
import { DemoProvider } from "@/components/optimizer/engine";

function renderTelemetry() {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: "/telemetry",
    component: Telemetry,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([indexRoute]),
    history: createMemoryHistory({ initialEntries: ["/telemetry"] }),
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
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id?: string; action: string; payload?: unknown };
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

  return {
    emitTelemetry: (payload: Record<string, unknown>) => {
      listeners.forEach((fn) => fn({ data: { type: "telemetry", ...payload } }));
    },
  };
}

const NINE_CATEGORIES = [
  { name: "Memory & Physical RAM", score: 92, status: "Measured", healthLabel: "OPTIMAL", evidence: "16 GB" },
  { name: "Storage Capacity & Caches", score: 88, status: "Measured", healthLabel: "OPTIMAL", evidence: "NVMe" },
  { name: "Windows Integrity (SFC / DISM)", score: 95, status: "Measured", healthLabel: "OPTIMAL", evidence: "Clean" },
  { name: "Windows Maintenance & WinSxS", score: 90, status: "Measured", healthLabel: "OPTIMAL", evidence: "Clean" },
  { name: "Hardware & BIOS Platform", score: 94, status: "Measured", healthLabel: "OPTIMAL", evidence: "UEFI" },
  { name: "Power Plan & Energy Policy", score: 85, status: "Measured", healthLabel: "OPTIMAL", evidence: "Balanced" },
  { name: "Network Stack & Gateway", score: 96, status: "Measured", healthLabel: "OPTIMAL", evidence: "1 Gbps" },
  { name: "GPU & Display Pipeline", score: 89, status: "Measured", healthLabel: "OPTIMAL", evidence: "WDDM 3.1" },
  { name: "Advanced Timers & Kernel", score: 91, status: "Measured", healthLabel: "OPTIMAL", evidence: "1.0 ms" },
];

describe("System Telemetry desktop backend synchronization", () => {
  afterEach(() => {
    cleanup();
    delete (window as unknown as Record<string, unknown>)["chrome"];
  });

  it("connects live telemetry, unavailable GPU handling, 9-to-4 health check, System Hardware, and Technical Inventory", async () => {
    let currentScore = 91;
    let scanCalls = 0;

    const mock = installDesktopMock((action) => {
      if (action === "system:health") {
        return {
          overallScore: currentScore,
          overallHealthText: "SYSTEM HEALTHY",
          categories: NINE_CATEGORIES,
        };
      }
      if (action === "system:scan") {
        scanCalls += 1;
        currentScore = 94;
        return { ok: true, message: "System scan completed." };
      }
      if (action === "system:info") {
        return {
          hardware: {
            cpuName: "Intel Core i9-14900K",
            physicalCores: 24,
            logicalProcessors: 32,
            ramInstalledGb: 64,
            ramUsableGb: 63.7,
            ramSpec: "64 GB DDR5-6000",
            gpuName: "NVIDIA GeForce RTX 4090",
            gpuDriverVersion: "566.36",
            storageModel: "Samsung 990 PRO 2TB",
            motherboard: "",
            biosVersion: "2401 (American Megatrends)",
            firmwareType: "UEFI",
            osName: "Windows 11 Pro",
            osBuild: "26100.2605",
            osArchitecture: "64-bit",
          },
        };
      }
      return { ok: true };
    });

    renderTelemetry();

    await waitFor(
      () => {
        expect(screen.getByTestId("overall-health-score").textContent).toBe("91%");
      },
      { timeout: 2500 },
    );

    expect(screen.getByText("Average of 9 categories")).toBeTruthy();
    expect(screen.getByText("Memory & Physical RAM")).toBeTruthy();
    expect(screen.getByText("Storage Capacity & Caches")).toBeTruthy();
    expect(screen.getByText("GPU & Display Pipeline")).toBeTruthy();
    expect(screen.getByText("Network Stack & Gateway")).toBeTruthy();
    expect(screen.queryByText("Windows Integrity (SFC / DISM)")).toBeNull();

    expect(screen.getByText("Intel Core i9-14900K · 24 cores / 32 threads")).toBeTruthy();
    expect(screen.getByText("64 GB · 64 GB DDR5-6000")).toBeTruthy();
    expect(screen.getByText("NVIDIA GeForce RTX 4090 · Driver 566.36")).toBeTruthy();
    expect(screen.getByText("Samsung 990 PRO 2TB")).toBeTruthy();
    expect(screen.getByText("UEFI · 2401 (American Megatrends)")).toBeTruthy();
    expect(screen.getByText("Windows 11 Pro · Build 26100.2605")).toBeTruthy();
    expect(screen.queryByText(/DEMO-HW-/)).toBeNull();
    expect(screen.getByText("Not reported by Windows backend")).toBeTruthy();

    act(() => {
      mock.emitTelemetry({
        cpu: { loadPct: 36 },
        ram: { usedGb: 18.2, totalGb: 64.0 },
        gpu: { loadPct: null },
        ssd: { activePct: 11 },
      });
    });

    await waitFor(() => {
      expect(screen.getByTestId("telemetry-cpu-value").textContent).toBe("36%");
    });
    expect(screen.getByTestId("telemetry-memory-value").textContent).toBe("18.2 GB");
    expect(screen.getByTestId("telemetry-gpu-value").textContent).toBe("—");
    expect(screen.getByTestId("telemetry-storage-value").textContent).toBe("11%");
    expect(screen.queryByText(/-Infinity/)).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: /Run System Health Check/i }));
    await waitFor(
      () => {
        expect(scanCalls).toBe(1);
        expect(screen.getByTestId("overall-health-score").textContent).toBe("94%");
      },
      { timeout: 2500 },
    );
  });
});
