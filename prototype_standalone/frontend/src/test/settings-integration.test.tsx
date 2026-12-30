import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { DemoProvider } from "@/components/optimizer/engine";
import { Settings } from "@/components/optimizer/advanced";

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

afterEach(() => {
  cleanup();
  delete (window as unknown as { chrome?: unknown }).chrome;
});

describe("Settings desktop backend integration", () => {
  it("hydrates from backend, persists appearance/startup/safety/update/reset via real RPCs, and leaves document.body free of React fibers", async () => {
    let backendSettings = {
      uiTheme: "Light",
      uiAccent: "Sage",
      uiAnimations: false,
      startWithWindows: true,
      startMinimized: true,
      aiOptimizationEnabled: false,
      autoOptimizationEnabled: true,
      confirmMedium: true,
      confirmHigh: true,
      autoBackup: true,
      emulatorDebloaterSafeModeOnly: true,
      emulatorAdvancedUninstallEnabled: false,
    };
    const calls: Array<{ action: string; payload: unknown }> = [];

    installDesktopWebViewMock((action, id, payload) => {
      calls.push({ action, payload });
      if (action === "host:handshake") {
        return { id, ok: true, result: { connected: true, serviceConnected: true, hostConnected: true } };
      }
      if (action === "license:status") {
        return {
          id,
          ok: true,
          result: {
            status: "Active",
            isLicensed: true,
            planName: "PRO Lifetime",
            supportId: "SUP-9988",
            maskedLicenseKey: "EO4-****-9988",
            daysRemaining: 365,
            expiresAtUtc: "2027-12-30T00:00:00Z",
            entitlements: [{ name: "All Optimization Engines" }],
          },
        };
      }
      if (action === "settings:get") {
        return { id, ok: true, result: backendSettings };
      }
      if (action === "auto:get-state") {
        return {
          id,
          ok: true,
          result: {
            enabled: backendSettings.autoOptimizationEnabled,
            paused: false,
            intervalMin: 30,
            tasks: ["memory"],
            autoBackup: true,
          },
        };
      }
      if (action === "settings:save") {
        backendSettings = { ...backendSettings, ...(payload as Record<string, unknown>) } as typeof backendSettings;
        return { id, ok: true, result: backendSettings };
      }
      if (action === "global-config:toggle-ai") {
        backendSettings = { ...backendSettings, aiOptimizationEnabled: !backendSettings.aiOptimizationEnabled };
        return { id, ok: true, result: { aiOptimizationEnabled: backendSettings.aiOptimizationEnabled, config: backendSettings } };
      }
      if (action === "auto:save-config") {
        const p = payload as { enabled?: boolean };
        backendSettings = { ...backendSettings, autoOptimizationEnabled: !!p.enabled };
        return { id, ok: true, result: { enabled: backendSettings.autoOptimizationEnabled } };
      }
      if (action === "update:check") {
        return {
          id,
          ok: true,
          result: {
            success: true,
            message: "You are running the latest version (v4.2.0).",
            snapshot: { phase: "UpToDate", updateAvailable: false },
          },
        };
      }
      if (action === "settings:reset-defaults") {
        backendSettings = {
          uiTheme: "Charcoal",
          uiAccent: "Mint",
          uiAnimations: true,
          startWithWindows: false,
          startMinimized: false,
          aiOptimizationEnabled: true,
          autoOptimizationEnabled: false,
          confirmMedium: true,
          confirmHigh: true,
          autoBackup: true,
          emulatorDebloaterSafeModeOnly: true,
          emulatorAdvancedUninstallEnabled: false,
        };
        return { id, ok: true, result: backendSettings };
      }
      return { id, ok: true, result: {} };
    });

    const qc = new QueryClient();
    render(
      <QueryClientProvider client={qc}>
        <DemoProvider>
          <Settings />
        </DemoProvider>
      </QueryClientProvider>,
    );

    await waitFor(() => {
      expect(screen.getByText("PRO Lifetime")).toBeTruthy();
      expect(screen.getByText("SUP-9988")).toBeTruthy();
    });

    // Regression guard: Reset Demo Data removed & document.body has no React fiber keys
    expect(screen.queryByText("Reset Demo Data")).toBeNull();
    expect(Object.keys(document.body).filter((k) => k.startsWith("__react"))).toEqual([]);

    // Mandatory safety confirmations remain disabled & active
    expect(
      (screen.getByRole("switch", { name: "Confirm Medium Risk" }) as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(
      (screen.getByRole("switch", { name: "Confirm High Risk" }) as HTMLButtonElement).disabled,
    ).toBe(true);

    // Toggle Animations & Motions -> settings:save { uiAnimations: true }
    fireEvent.click(screen.getByRole("switch", { name: "Animations & Motions" }));
    await waitFor(() => {
      expect(calls.some((c) => c.action === "settings:save" && (c.payload as Record<string, unknown>)["uiAnimations"] === true)).toBe(true);
    });

    // Toggle Automatic Transactional Backup -> settings:save { autoBackup: false }
    fireEvent.click(screen.getByRole("switch", { name: "Automatic Transactional Backup" }));
    await waitFor(() => {
      expect(calls.some((c) => c.action === "settings:save" && (c.payload as Record<string, unknown>)["autoBackup"] === false)).toBe(true);
    });

    // Toggle Start with Windows -> settings:save { startWithWindows: false, startMinimized: true }
    fireEvent.click(screen.getByRole("switch", { name: "Start with Windows" }));
    await waitFor(() => {
      expect(
        calls.some(
          (c) =>
            c.action === "settings:save" &&
            (c.payload as Record<string, unknown>)["startWithWindows"] === false,
        ),
      ).toBe(true);
    });

    // Toggle AI Optimization -> global-config:toggle-ai
    fireEvent.click(screen.getByRole("switch", { name: "AI Optimization" }));
    await waitFor(() => {
      expect(calls.some((c) => c.action === "global-config:toggle-ai")).toBe(true);
    });

    // Check for Updates -> update:check
    fireEvent.click(screen.getByRole("button", { name: "Check for Updates" }));
    await waitFor(() => {
      expect(screen.getByText("You are running the latest version (v4.2.0).")).toBeTruthy();
    });

    // Restore defaults -> settings:reset-defaults
    fireEvent.click(screen.getByRole("button", { name: "Restore defaults" }));
    await waitFor(() => {
      expect(calls.some((c) => c.action === "settings:reset-defaults")).toBe(true);
      expect(
        screen.getByText("Default settings restored and persisted. Mandatory safety confirmations remain active."),
      ).toBeTruthy();
    });
  });
});
