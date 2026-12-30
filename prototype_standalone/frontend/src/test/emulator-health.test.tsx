import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { Emulator } from "@/components/optimizer/advanced";
import { Telemetry } from "@/components/optimizer/workspaces";
import { DemoProvider } from "@/components/optimizer/engine";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from "@tanstack/react-router";

function renderWithProviders(component: () => React.ReactElement) {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({ getParentRoute: () => rootRoute, path: "/", component });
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

function installDesktopWebViewMock(handler: (action: string, id: string, payload?: unknown) => unknown) {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id?: string; action: string; payload?: unknown };
    const reqId = req.id;
    if (!reqId) return;
    queueMicrotask(() => {
      if (req.action === "host:handshake") {
        listeners.forEach((fn) =>
          fn({ data: { id: reqId, ok: true, result: { ok: true, healthy: true, hostConnected: true, hostEngineReady: true } } }),
        );
        return;
      }
      if (req.action === "system:health") {
        listeners.forEach((fn) =>
          fn({
            data: {
              id: reqId,
              ok: true,
              result: {
                overallScore: 84,
                overallHealthText: "1 subsystem needs attention",
                categories: [
                  { name: "CPU", score: 95, evidence: "Normal" },
                  { name: "Memory", score: 90, evidence: "Normal" },
                  { name: "Disk", score: 68, evidence: "Low free space" },
                  { name: "Startup", score: 88, evidence: "Normal" },
                  { name: "Services", score: 92, evidence: "Normal" },
                  { name: "Network", score: 94, evidence: "Normal" },
                ],
              },
            },
          }),
        );
        return;
      }
      const res = handler(req.action, reqId, req.payload);
      if (res !== undefined) listeners.forEach((fn) => fn({ data: res }));
    });
  });
  (window as unknown as { chrome?: unknown }).chrome = {
    webview: {
      postMessage,
      addEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.add(fn),
      removeEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.delete(fn),
    },
  };
  return { postMessage };
}

afterEach(() => {
  cleanup();
  delete (window as unknown as { chrome?: unknown }).chrome;
});

describe("Emulator Debloater Lovable migration + backend integration", () => {
  it("omits manual Custom IP and Port inputs and triggers automatic discovery on Connect Custom", async () => {
    const { postMessage } = installDesktopWebViewMock((action, id) => {
      if (action === "emulator-debloater:detect") {
        return {
          id,
          ok: true,
          result: {
            success: true,
            emulatorInstalled: false,
            emulatorRunning: false,
            adbServerRunning: false,
            detectedEmulators: [],
            connectedDevices: [],
            packages: [],
          },
        };
      }
      if (action === "emulator-debloater:connect-custom") {
        return { id, ok: true, result: { success: false, connectionMessage: "ADB missing" } };
      }
      return { id, ok: true, result: {} };
    });

    renderWithProviders(Emulator);

    await waitFor(() => {
      expect(screen.getByText("No Android emulator detected · ADB is not installed or could not be located")).toBeTruthy();
    });

    expect(screen.queryByLabelText("Custom IP")).toBeNull();
    expect(screen.queryByLabelText("Port")).toBeNull();

    fireEvent.click(screen.getByTestId("operation-custom-connect"));
    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string; payload?: unknown });
      const customCall = calls.find((c) => c.action === "emulator-debloater:connect-custom");
      expect(customCall).toBeTruthy();
      expect((customCall?.payload as Record<string, unknown> | undefined)?.["adbEndpoint"]).toBeUndefined();
    });
  });

  it("integrates Devices, Connect Default, Bulk Disable/Uninstall, Tweaks, and Free Fire FPS Boost", async () => {
    let packages = [
      { packageId: "com.bloat.one", safetyTier: 0, isEnabled: true },
      { packageId: "com.android.systemui", safetyTier: 2, isEnabled: true },
    ];
    let ffApplied = false;

    const { postMessage } = installDesktopWebViewMock((action, id, payload) => {
      if (action === "emulator-debloater:detect" || action === "emulator-debloater:connect-scan") {
        return {
          id,
          ok: true,
          result: {
            success: true,
            emulatorInstalled: true,
            emulatorRunning: true,
            adbServerRunning: true,
            deviceConnected: true,
            adbResolvedPath: "C:\\Program Files\\BlueStacks_msi5\\HD-Adb.exe",
            connectionMessage: "Connected to MSI App Player 5",
            detectedEmulators: [
              {
                instanceId: "msi5:Pie64",
                displayName: "MSI App Player 5",
                emulatorKind: "MSI App Player 5",
                deviceSerial: "127.0.0.1:5555",
                androidVersion: "9",
              },
            ],
            activeInstance: {
              instanceId: "msi5:Pie64",
              displayName: "MSI App Player 5",
              emulatorKind: "MSI App Player 5",
              deviceSerial: "127.0.0.1:5555",
              androidVersion: "9",
            },
            connectedDevices: [{ serial: "127.0.0.1:5555", state: "device" }],
            packages,
            guestCapability: { rootAvailable: false },
          },
        };
      }
      if (action === "emulator-debloater:ff-boost-inspect") {
        return {
          id,
          ok: true,
          result: {
            success: true,
            scriptAvailable: true,
            targets: [
              {
                emulatorName: "MSI App Player 5",
                isInstalled: true,
                isRunning: false,
                isApplied: ffApplied,
                installDir: "C:\\Program Files\\BlueStacks_msi5",
              },
              {
                emulatorName: "BlueStacks 5",
                isInstalled: false,
                isRunning: false,
                isApplied: false,
                availabilityMessage: "BlueStacks 5 is not installed.",
              },
            ],
          },
        };
      }
      if (action === "emulator-debloater:list-devices") {
        return { id, ok: true, result: { success: true, devices: [{ serial: "127.0.0.1:5555", state: "device" }], message: "1 device online." } };
      }
      if (action === "emulator-debloater:safe-debloat") {
        packages = [
          { packageId: "com.bloat.one", safetyTier: 0, isEnabled: false },
          { packageId: "com.android.systemui", safetyTier: 2, isEnabled: true },
        ];
        return {
          id,
          ok: true,
          result: {
            success: true,
            message: "Disabled & verified 1 bloatware package(s).",
            updatedScan: {
              success: true,
              emulatorInstalled: true,
              emulatorRunning: true,
              adbServerRunning: true,
              deviceConnected: true,
              activeInstance: { instanceId: "msi5:Pie64", displayName: "MSI App Player 5", emulatorKind: "MSI App Player 5", deviceSerial: "127.0.0.1:5555" },
              packages,
            },
          },
        };
      }
      if (action === "emulator-debloater:advanced-uninstall") {
        const req = payload as { confirmed?: boolean; packageIds?: string[] };
        expect(req.confirmed).toBe(true);
        packages = [{ packageId: "com.android.systemui", safetyTier: 2, isEnabled: true }];
        return {
          id,
          ok: true,
          result: {
            success: true,
            message: "Uninstalled & verified 1 bloatware package(s).",
            updatedScan: {
              success: true,
              emulatorInstalled: true,
              emulatorRunning: true,
              adbServerRunning: true,
              deviceConnected: true,
              activeInstance: { instanceId: "msi5:Pie64", displayName: "MSI App Player 5", emulatorKind: "MSI App Player 5", deviceSerial: "127.0.0.1:5555" },
              packages,
            },
          },
        };
      }
      if (action === "emulator-debloater:perf-apply") {
        return { id, ok: true, result: { success: true, message: "Optimized 14, Already Optimal 5, Ineligible 2, Failed 0." } };
      }
      if (action === "emulator-debloater:ff-boost-apply") {
        const req = payload as { targetName?: string; confirmed?: boolean; expectedInstallDir?: string };
        expect(req.targetName).toBe("MSI App Player 5");
        expect(req.confirmed).toBe(true);
        ffApplied = true;
        return { id, ok: true, result: { success: true, message: "Free Fire FPS Boost applied and verified for MSI App Player 5." } };
      }
      return { id, ok: true, result: {} };
    });

    renderWithProviders(Emulator);
    await waitFor(() => expect(screen.getByText("127.0.0.1:5555")).toBeTruthy());

    fireEvent.click(screen.getByTestId("operation-devices"));
    await waitFor(() => expect(screen.getByText("127.0.0.1:5555 · device")).toBeTruthy());

    fireEvent.click(screen.getByTestId("operation-connect-default"));
    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string; payload?: unknown });
      expect(calls.find((c) => c.action === "emulator-debloater:connect-scan")?.payload).toEqual({ instanceId: "msi5:Pie64" });
    });

    fireEvent.click(screen.getByTestId("operation-bulk-disable"));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm operation" }));
    await waitFor(() => expect(screen.getAllByText("Disabled & verified 1 bloatware package(s).").length).toBeGreaterThan(0));

    fireEvent.click(screen.getByTestId("operation-bulk-uninstall"));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm operation" }));
    await waitFor(() => expect(screen.getAllByText("Uninstalled & verified 1 bloatware package(s).").length).toBeGreaterThan(0));

    fireEvent.click(screen.getByTestId("operation-emulator-tweaks"));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm operation" }));
    await waitFor(() => expect(screen.getAllByText("Optimized 14, Already Optimal 5, Ineligible 2, Failed 0.").length).toBeGreaterThan(0));

    fireEvent.click(screen.getByRole("combobox", { name: "Target emulator" }));
    expect(screen.getAllByRole("option", { name: "MSI App Player 5" }).length).toBeGreaterThan(0);
    expect(screen.getAllByRole("option", { name: "BlueStacks 5" }).length).toBeGreaterThan(0);
    fireEvent.click(screen.getByRole("option", { name: "MSI App Player 5" }));

    fireEvent.click(screen.getByTestId("operation-fps-boost"));
    fireEvent.click(await screen.findByRole("button", { name: "Apply FPS Boost" }));
    await waitFor(() => expect(screen.getByText("Applied · Verified")).toBeTruthy());
  });
});

describe("System Health Check Lovable card", () => {
  it("renders Lovable health-summary and all live health-categories without demo fallback", async () => {
    installDesktopWebViewMock((_action, id) => ({ id, ok: true, result: {} }));
    const { container } = renderWithProviders(Telemetry);
    await waitFor(() => expect(screen.getByTestId("health-report").textContent).toContain("Average of 6 categories"));
    expect(container.querySelectorAll(".health-categories .health-category").length).toBe(4);
  });
});
