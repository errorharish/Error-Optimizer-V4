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
import { Startup } from "@/components/optimizer/workspaces";
import { DemoProvider } from "@/components/optimizer/engine";

function renderStartup() {
  const rootRoute = createRootRoute();
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: "/startup",
    component: Startup,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([indexRoute]),
    history: createMemoryHistory({ initialEntries: ["/startup"] }),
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
      const res = handler(req.action, req.payload) as Record<string, unknown> | unknown[];
      if (res && !Array.isArray(res) && res["__error"]) {
        listeners.forEach((fn) => fn({ data: { id: req.id, ok: false, error: res["__error"] } }));
        return;
      }
      listeners.forEach((fn) => fn({ data: { id: req.id, ok: true, result: res } }));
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

describe("Startup Manager desktop Windows backend integration", () => {
  afterEach(() => {
    cleanup();
    delete (window as unknown as Record<string, unknown>)["chrome"];
  });

  it("renders real icons, deduplicated entries, publishers, protected items, unmeasured/real impact, and readback-verified toggle", async () => {
    let discordEnabled = true;

    const buildEntries = () => [
      {
        id: "REG|HKCU_RUN|Discord",
        source: "HKCU_RUN",
        friendlySource: "HKCU\\Run",
        path: "Software\\Microsoft\\Windows\\CurrentVersion\\Run",
        valueName: "Discord",
        displayName: "Discord",
        publisher: "Discord Inc.",
        exePath: "C:\\Users\\test\\AppData\\Local\\Discord\\Update.exe",
        state: discordEnabled ? 0 : 1,
        category: "USER APPLICATION",
        impact: "HIGH",
        isSystemItem: false,
        iconBase64: "data:image/png;base64,iVBORw0KGgo=",
      },
      // Duplicate ID should be deduplicated
      {
        id: "REG|HKCU_RUN|Discord",
        source: "HKCU_RUN",
        friendlySource: "HKCU\\Run",
        valueName: "Discord",
        displayName: "Discord",
        publisher: "Discord Inc.",
        state: discordEnabled ? 0 : 1,
      },
      {
        id: "REG|HKLM_RUN|SecurityHealth",
        source: "HKLM_RUN",
        friendlySource: "HKLM\\Run",
        valueName: "SecurityHealth",
        displayName: "Windows Security notification icon",
        publisher: "Microsoft Corporation",
        state: 0,
        category: "SECURITY",
        impact: "UNKNOWN",
        isSystemItem: true,
        iconBase64: null,
      },
      {
        id: "FOLDER|STARTUP_FOLDER_USER|CustomScript.bat",
        source: "STARTUP_FOLDER_USER",
        friendlySource: "Startup Folder (User)",
        valueName: "CustomScript.bat",
        displayName: "CustomScript.bat",
        publisher: "Unknown",
        state: 1,
        category: "USER APPLICATION",
        impact: "UNKNOWN",
        isSystemItem: false,
        iconBase64: null,
      },
    ];

    const mock = installDesktopMock((action, payload) => {
      if (action === "startup:scan") {
        return buildEntries();
      }
      if (action === "startup:toggle") {
        const p = payload as { enable?: boolean };
        discordEnabled = !!p.enable;
        return {
          ok: true,
          success: true,
          isEnabled: discordEnabled,
          verified: true,
        };
      }
      return { ok: true };
    });

    const { container } = renderStartup();

    await waitFor(() => {
      expect(screen.getByText("Discord")).toBeTruthy();
    });

    // No hardcoded 12.4 s boot time in desktop mode
    expect(screen.queryByText("12.4 s")).toBeNull();
    expect(screen.getByText("1 high")).toBeTruthy();
    // Duplicate Discord removed -> only 1 Discord text
    expect(screen.getAllByText("Discord").length).toBe(1);
    expect(screen.getByText("Discord Inc.")).toBeTruthy();
    // Unknown publisher maps to Unavailable
    expect(screen.getByText("Unavailable")).toBeTruthy();
    // Real extracted icon rendered via <img>
    const imgs = container.querySelectorAll("img.app-icon-img");
    expect(imgs.length).toBe(1);
    expect(imgs[0]?.getAttribute("src")).toBe("data:image/png;base64,iVBORw0KGgo=");
    // Legitimate system tray entry (e.g., Windows Security notification icon) is no longer blanket-locked
    expect(
      (screen.getByRole("switch", { name: /Windows Security notification icon/i }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);

    // Toggle Discord off -> calls startup:toggle and refreshes startup:scan
    const discordSwitch = screen.getByRole("switch", { name: /Disable Discord/i });
    fireEvent.click(discordSwitch);

    await waitFor(() => {
      expect(mock.calls.some((c) => c.action === "startup:toggle")).toBe(true);
      expect(screen.getByRole("switch", { name: /Enable Discord/i })).toBeTruthy();
    });
  });

  it("shows error and preserves toggle state when Windows rejects startup:toggle, and never shows demo data", async () => {
    installDesktopMock((action) => {
      if (action === "startup:scan") {
        return [
          {
            id: "REG|HKLM_RUN|MachineApp",
            source: "HKLM_RUN",
            friendlySource: "HKLM\\Run",
            valueName: "MachineApp",
            displayName: "MachineApp",
            publisher: "Vendor Corp",
            state: 0,
            category: "USER APPLICATION",
            impact: "UNKNOWN",
            isSystemItem: false,
          },
        ];
      }
      if (action === "startup:toggle") {
        return { __error: "Administrator permission required." };
      }
      return { ok: true };
    });

    renderStartup();

    await waitFor(() => {
      expect(screen.getByText("MachineApp")).toBeTruthy();
    });

    // No demo data (e.g. Steam / OneDrive)
    expect(screen.queryByText("Demo inventory")).toBeNull();
    expect(screen.getAllByText("Unmeasured").length).toBeGreaterThanOrEqual(2);

    fireEvent.click(screen.getByRole("switch", { name: /Disable MachineApp/i }));
    await waitFor(() => {
      expect(screen.getByText("Administrator permission required.")).toBeTruthy();
    });
    // Still enabled after rejected toggle
    expect(screen.getByRole("switch", { name: /Disable MachineApp/i })).toBeTruthy();
  });

  it("renders empty-inventory state cleanly when startup:scan returns []", async () => {
    installDesktopMock((action) => {
      if (action === "startup:scan") return [];
      return { ok: true };
    });

    renderStartup();

    await waitFor(() => {
      expect(screen.getByText("No matching Windows startup entries found.")).toBeTruthy();
    });
  });
});
