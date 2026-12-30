import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { DemoProvider } from "@/components/optimizer/engine";
import { Workload } from "@/components/optimizer/workload";
import { PowerProfiles } from "@/components/optimizer/power-profiles";
import { ProcessKiller } from "@/components/optimizer/process-killer";

function installDesktopWebViewMock(
  responder: (action: string, id: string, payload: unknown) => { id: string; ok: boolean; result?: unknown },
) {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id: string; action: string; payload?: unknown };
    const resp = responder(req.action, req.id, req.payload);
    queueMicrotask(() => {
      const data = JSON.stringify({ type: "rpc-response", ...resp });
      listeners.forEach((fn) => fn({ data }));
    });
  });

  (window as unknown as { chrome?: unknown }).chrome = {
    webview: {
      postMessage,
      addEventListener: (_type: string, fn: (event: { data: unknown }) => void) => listeners.add(fn),
      removeEventListener: (_type: string, fn: (event: { data: unknown }) => void) => listeners.delete(fn),
    },
  };
  return { postMessage };
}

function renderWithProviders(Component: React.ComponentType) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={qc}>
      <DemoProvider>
        <Component />
      </DemoProvider>
    </QueryClientProvider>,
  );
}

afterEach(() => {
  cleanup();
  delete (window as unknown as { chrome?: unknown }).chrome;
});

describe("AI Optimization desktop integration", () => {
  it("integrates Workload Optimization with workload:discover, launch, and apply", async () => {
    const { postMessage } = installDesktopWebViewMock((action, id) => {
      if (action === "workload:discover") {
        return {
          id,
          ok: true,
          result: [
            {
              id: "wl-1",
              displayName: "Blender",
              path: "C:\\Program Files\\Blender\\blender.exe",
              category: "CREATIVE",
              isRunning: true,
              pid: 4242,
              isOptimized: false,
            },
            {
              id: "wl-2",
              displayName: "Cyberpunk 2077",
              path: "D:\\Games\\Cyberpunk\\bin\\x64\\Cyberpunk2077.exe",
              category: "GAMES",
              isRunning: false,
            },
          ],
        };
      }
      if (action === "workload:apply") {
        return { id, ok: true, result: { applied: 1, failed: 0, verified: true, status: "Applied" } };
      }
      return { id, ok: true, result: {} };
    });

    renderWithProviders(Workload);

    expect(await screen.findByText("Cyberpunk 2077")).toBeTruthy();
    expect(screen.getAllByText("Blender").length).toBeGreaterThan(0);

    fireEvent.click(screen.getByRole("button", { name: "Optimize" }));
    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string; payload?: unknown });
      expect(calls.find((c) => c.action === "workload:apply")?.payload).toEqual({
        pid: 4242,
        plan: "CREATIVE",
      });
    });
  });

  it("integrates Power Plan Optimization with power:discover and power:apply", async () => {
    const { postMessage } = installDesktopWebViewMock((action, id) => {
      if (action === "power:discover") {
        return {
          id,
          ok: true,
          result: {
            activeGuid: "guid-bal",
            activeName: "Balanced",
            recommendedPlan: "AI Max Performance",
            recommendedGuid: "guid-max",
            recommendationReason: "High performance hardware detected.",
            isOptimal: false,
            autoGovernorRunning: true,
            hardware: "Ryzen 7 · RTX 4070",
            plans: [
              { guid: "guid-bal", name: "Balanced", description: "Standard Windows plan", isActive: true },
              { guid: "guid-max", name: "AI Max Performance", description: "Peak throughput", isActive: false },
            ],
          },
        };
      }
      return { id, ok: true, result: { success: true, verified: true } };
    });

    renderWithProviders(PowerProfiles);

    expect(await screen.findByTestId("active-plan")).toHaveTextContent("Balanced");
    expect(screen.getByTestId("recommended-plan")).toHaveTextContent("AI Max Performance");

    fireEvent.click(screen.getByTestId("operation-activate-plan:guid-max"));
    fireEvent.click(await screen.findByRole("button", { name: "Activate plan" }));

    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string; payload?: unknown });
      expect(calls.find((c) => c.action === "power:apply")?.payload).toEqual({ guid: "guid-max" });
    });
  });

  it("renders Task Manager-style AI Process Killer inventory, icons, and Configure Settings persistence", async () => {
    const { postMessage } = installDesktopWebViewMock((action, id) => {
      if (action === "ai-process-killer:scan" || action === "ai-process-killer:get-status") {
        return {
          id,
          ok: true,
          result: {
            enabled: true,
            isMonitoring: true,
            startMonitoringOnLogin: true,
            scanIntervalMinutes: 5,
            activeAppsCount: 2,
            protectedCount: 1,
            candidateCount: 1,
            lastScanUtc: "2026-12-30T10:00:00Z",
            nextScanUtc: "2026-12-30T10:05:00Z",
            protectedComponents: [
              {
                componentKey: "svc:audiosrv",
                kind: 1,
                displayName: "Windows Audio",
                serviceName: "Audiosrv",
                publisher: "Microsoft Corporation",
                reason: "Audio infrastructure",
                isProtected: true,
              },
            ],
            cleanupCandidates: [
              {
                componentKey: "proc:bgapp:9001",
                kind: 0,
                displayName: "Background Updater",
                processName: "updater.exe",
                processId: 9001,
                publisher: "Vendor Inc",
                workingSetMb: 42.5,
                iconBase64: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
                eligible: true,
                reason: "Idle background helper",
              },
            ],
          },
        };
      }
      if (
        action === "ai-process-killer:toggle-master" ||
        action === "ai-process-killer:set-scan-interval" ||
        action === "ai-process-killer:toggle-startup-monitoring"
      ) {
        return { id, ok: true, result: { enabled: true, isMonitoring: true, scanIntervalMinutes: 5 } };
      }
      return { id, ok: true, result: {} };
    });

    renderWithProviders(ProcessKiller);

    expect(await screen.findByText("Windows Audio")).toBeTruthy();
    expect(screen.getByText("Background Updater")).toBeTruthy();
    expect(screen.getByText(/PID 9001/)).toBeTruthy();
    expect(screen.getByText(/Service: Audiosrv/)).toBeTruthy();
    expect(screen.getByText(/42\.5 MB/)).toBeTruthy();

    expect(screen.queryByRole("button", { name: "Configure Settings" })).toBeNull();
    expect(screen.getByTestId("monitor-status")).toHaveTextContent("Fixed (1 minute)");
    expect(
      postMessage.mock.calls.some((c) => JSON.parse(String(c[0])).action === "ai-process-killer:set-scan-interval"),
    ).toBe(false);
  });
});
