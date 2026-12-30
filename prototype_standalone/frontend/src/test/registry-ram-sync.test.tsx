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
import { Registry } from "@/components/optimizer/workspaces";
import { DemoProvider } from "@/components/optimizer/engine";

function renderRegistry() {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: "/registry",
    component: Registry,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([indexRoute]),
    history: createMemoryHistory({ initialEntries: ["/registry"] }),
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

describe("Registry Values (RAM Registry Intelligence) desktop integration", () => {
  afterEach(() => {
    cleanup();
    delete (window as unknown as Record<string, unknown>)["chrome"];
  });

  it("maps real RAM detection, target config, registry readback, svchost metrics, optimize, restore, refresh, and restart", async () => {
    let currentKb = 380000;
    let svchostCount = 46;
    let svchostMemoryMb = 912.5;
    let status = "Recommended";

    const buildItem = () => [
      {
        id: "svchost_split_threshold",
        detectedInstalledRamGb: 16.0,
        detectedUsableRamGb: 15.8,
        hardwareDetectionAvailable: true,
        recommendedRamTierGb: 16,
        recommendedSplitThresholdKb: 16777216,
        currentSplitThresholdKb: currentKb,
        svchostCount,
        svchostMemoryMb,
        isApplicable: true,
        status,
        statusMessage: status === "AlreadyConfigured" ? "Matches 16 GB tier." : "Ready to optimize.",
      },
    ];

    const mock = installDesktopMock((action) => {
      if (action === "registry:ram-scan") {
        return buildItem();
      }
      if (action === "registry:ram-apply") {
        currentKb = 16777216;
        status = "AlreadyConfigured";
        return { item: buildItem()[0], message: "Applied 16,777,216 KB and verified readback." };
      }
      if (action === "registry:ram-revert") {
        currentKb = 380000;
        status = "Recommended";
        return { item: buildItem()[0], message: "Restored 380,000 KB.", status: "RESTORED" };
      }
      if (action === "system:schedule-restart") {
        return { success: true, message: "Restart scheduled in 60 seconds." };
      }
      return { ok: true };
    });

    renderRegistry();

    await waitFor(() => {
      expect(screen.getByTestId("ram-current").textContent).toBe("380,000 KB");
    });

    expect(screen.getByText("16 GB · ELIGIBLE")).toBeTruthy();
    expect(screen.getByText("16.0 GB (16 GB tier)")).toBeTruthy();
    expect(screen.getByText("0x01000000")).toBeTruthy();
    expect(screen.getByText("16,777,216")).toBeTruthy();
    expect(screen.getByText("16 GB × 1024 × 1024")).toBeTruthy();
    expect(screen.getByText("0x0005CC60")).toBeTruthy();
    expect(screen.getByText("46")).toBeTruthy();
    expect(screen.getByText("912.5 MB")).toBeTruthy();

    // Optimize RAM values (Medium risk -> confirm)
    fireEvent.click(screen.getByTestId("operation-ram-tier-apply"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(screen.getByTestId("ram-current").textContent).toBe("16,777,216 KB");
    });
    const applyCall = mock.calls.find((c) => c.action === "registry:ram-apply");
    expect(applyCall?.payload).toEqual({
      id: "svchost_split_threshold",
      kb: 16777216,
      ramGb: 16,
    });

    // Restore RAM Default (Medium risk -> confirm)
    fireEvent.click(screen.getByTestId("operation-ram-tier-reset"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      expect(screen.getByTestId("ram-current").textContent).toBe("380,000 KB");
    });
    const revertCall = mock.calls.find((c) => c.action === "registry:ram-revert");
    expect(revertCall?.payload).toEqual({ id: "svchost_split_threshold" });

    // Refresh hardware scan updates svchost metrics directly from response
    svchostCount = 52;
    svchostMemoryMb = 1024.3;
    fireEvent.click(screen.getByTestId("operation-ram-scan"));
    await waitFor(() => {
      expect(screen.getByText("52")).toBeTruthy();
      expect(screen.getByText("1024.3 MB")).toBeTruthy();
    });

    // Schedule restart (Medium risk -> confirm)
    fireEvent.click(screen.getByTestId("operation-ram-restart"));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm/i }));
    await waitFor(() => {
      const restartCall = mock.calls.find((c) => c.action === "system:schedule-restart");
      expect(restartCall?.payload).toEqual({ confirmed: true, delaySeconds: 60 });
    });
  });

  it("disables Optimize and avoids fake 32 GB / verified states when hardware detection or readback fails", async () => {
    installDesktopMock((action) => {
      if (action === "registry:ram-scan") {
        return [
          {
            id: "svchost_split_threshold",
            detectedInstalledRamGb: 0,
            hardwareDetectionAvailable: false,
            recommendedRamTierGb: 0,
            recommendedSplitThresholdKb: 0,
            currentSplitThresholdKb: null,
            svchostCount: 0,
            svchostMemoryMb: 0,
            isApplicable: false,
            status: "NotApplicable",
            statusMessage: "Registry access denied (REQUIRES_ADMIN).",
          },
        ];
      }
      return { ok: true };
    });

    renderRegistry();

    await waitFor(() => {
      expect(screen.getByText("Unavailable · INELIGIBLE")).toBeTruthy();
    });

    expect(screen.getByText("Ineligible")).toBeTruthy();
    expect(screen.queryByText(/32 GB/)).toBeNull();
    expect(screen.queryByText("Verified Windows registry readback.")).toBeNull();
    expect((screen.getByTestId("operation-ram-tier-apply") as HTMLButtonElement).disabled).toBe(true);
  });
});
