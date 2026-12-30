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
import { DemoProvider } from "@/components/optimizer/engine";
import { Utilities } from "@/components/optimizer/workspaces";

function renderUtilities() {
  const rootRoute = createRootRoute();
  const idx = createRoute({
    getParentRoute: () => rootRoute,
    path: "/utilities",
    component: Utilities,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([idx]),
    history: createMemoryHistory({ initialEntries: ["/utilities"] }),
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
    const reqId = req.id;
    queueMicrotask(() => {
      if (req.action === "host:handshake") {
        listeners.forEach((fn) =>
          fn({
            data: {
              id: reqId,
              ok: true,
              result: { ok: true, healthy: true, hostConnected: true, hostEngineReady: true },
            },
          }),
        );
        return;
      }
      const result = handler(req.action, req.payload);
      listeners.forEach((fn) => fn({ data: { id: reqId, ok: true, result } }));
    });
  });

  (window as unknown as { chrome?: unknown }).chrome = {
    webview: {
      postMessage,
      addEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.add(fn),
      removeEventListener: (_: string, fn: (event: { data: unknown }) => void) => listeners.delete(fn),
    },
  };
  return { calls };
}

afterEach(() => {
  cleanup();
  delete (window as unknown as { chrome?: unknown }).chrome;
});

describe("System Utilities Lovable migration + backend integration", () => {
  it("renders Lovable Network Overview, Firmware Guidance, and Installed Applications (icons, details, uninstall)", async () => {
    let ip = "192.168.10.45";
    let apps = [
      {
        appKey: "REG:HKLM:7zip",
        name: "7-Zip 24.08",
        publisher: "Igor Pavlov",
        version: "24.08",
        sizeFormatted: "5.2 MB",
        installDate: "2026-01-10",
        installLocation: "C:\\Program Files\\7-Zip",
        scope: "Per-Machine",
        uninstallMechanism: "EXE",
        isSystemComponent: false,
        hasValidUninstallMechanism: true,
        iconBase64: "data:image/png;base64,iVBORw0KGgo=",
      },
      {
        appKey: "REG:HKLM:SysComp",
        name: "Windows Runtime Component",
        publisher: "Microsoft Corporation",
        version: "1.0",
        isSystemComponent: true,
        hasValidUninstallMechanism: false,
        iconBase64: null,
      },
    ];

    const mock = installDesktopMock((action) => {
      if (action === "system:info") {
        return {
          hardware: {
            motherboard: "ASUS ROG STRIX Z790-E",
            biosVersion: "2202 (American Megatrends)",
            firmwareType: "UEFI",
            secureBoot: true,
          },
        };
      }
      if (action === "network:scan") {
        return {
          adapters: [
            {
              name: "Wi-Fi",
              description: "Intel Wi-Fi 6E AX211",
              interfaceType: "Wi-Fi",
              status: "Up",
              ipv4Address: ip,
              linkSpeedMbps: "1200",
              dnsServers: "1.1.1.1, 8.8.8.8",
              isActivePhysicalAdapter: true,
            },
          ],
        };
      }
      if (action === "network:flush-dns") return { success: true, message: "DNS resolver cache flushed." };
      if (action === "bios:reboot-uefi") return { success: true, message: "UEFI restart scheduled." };
      if (action === "debloat:apps-scan") return { applications: apps };
      if (action === "debloat:apps-uninstall") {
        apps = apps.filter((a) => a.appKey !== "REG:HKLM:7zip");
        return { success: true, updatedAppsScan: { applications: apps }, message: "Uninstalled 7-Zip." };
      }
      return { ok: true };
    });

    const { container } = renderUtilities();
    await waitFor(() => expect(screen.getByText("192.168.10.45")).toBeTruthy());
    expect(screen.getByText("Wi-Fi · Up")).toBeTruthy();
    expect(screen.getByText("Intel Wi-Fi 6E AX211")).toBeTruthy();
    expect(screen.getByText("1200 Mbps")).toBeTruthy();
    expect(screen.getByText("1.1.1.1, 8.8.8.8")).toBeTruthy();

    ip = "192.168.10.99";
    fireEvent.click(screen.getAllByRole("button", { name: /Refresh/i })[0]!);
    await waitFor(() => expect(screen.getByText("192.168.10.99")).toBeTruthy());

    fireEvent.click(screen.getByRole("button", { name: /Flush DNS Cache/i }));
    await waitFor(() => expect(mock.calls.map((c) => c.action)).toContain("network:flush-dns"));

    expect(await screen.findByText("7-Zip 24.08")).toBeTruthy();
    expect(container.querySelector("img.app-icon-img")).toBeTruthy();
    expect((screen.getByLabelText("Select Windows Runtime Component") as HTMLInputElement).disabled).toBe(true);

    fireEvent.click(screen.getAllByRole("button", { name: /View details/i })[0]!);
    expect(screen.getByText(/Path: C:\\Program Files\\7-Zip/)).toBeTruthy();

    fireEvent.click(screen.getByLabelText("Select 7-Zip 24.08"));
    fireEvent.click(screen.getByRole("button", { name: /^Uninstall$/i }));
    fireEvent.click(await screen.findByRole("button", { name: /Confirm uninstall/i }));
    await waitFor(() => expect(screen.queryByText("7-Zip 24.08")).toBeNull());
  });
});
