import { act, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  RouterProvider,
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
} from "@tanstack/react-router";
import { applyHandshakePayload } from "@/lib/eo/connectionStore";
import { DashboardPage } from "@/components/eo/pages/Dashboard";
import { EmulatorDebloaterPage } from "@/components/eo/pages/EmulatorDebloaterPage";
import { refreshRestorePointStatus, setRestoreState } from "@/components/eo/restorePointStore";
import { autoOptimize } from "@/components/eo/autoOptimizeStore";
import { TooltipProvider } from "@/components/ui/tooltip";

function renderWithRouter(ui: React.ReactElement) {
  const root = createRootRoute({ component: () => <TooltipProvider>{ui}</TooltipProvider> });
  const index = createRoute({ getParentRoute: () => root, path: "/", component: () => null });
  const page = createRoute({ getParentRoute: () => root, path: "/$page", component: () => null });
  const router = createRouter({
    routeTree: root.addChildren([index, page]),
    history: createMemoryHistory({ initialEntries: ["/"] }),
  });
  return render(<RouterProvider router={router} />);
}

describe("Dashboard and Emulator Debloater Alignment & Real Detection", () => {
  const listeners = new Set<(e: { data: unknown }) => void>();

  function emitHost(payload: unknown) {
    listeners.forEach((fn) => fn({ data: payload }));
  }

  beforeEach(() => {
    listeners.clear();
    localStorage.clear();
    setRestoreState({
      verified: false,
      checking: false,
      availability: "unknown",
      protection: "disabled",
      last: null,
      pointCount: 0,
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    delete (window as { chrome?: unknown }).chrome;
  });

  it("shows Unavailable / Insufficient data when backend is disconnected and never displays fake restore points", async () => {
    localStorage.setItem("eo-restore-point:v1", JSON.stringify({ protection: "enabled", last: { name: "Before optimization", at: "yesterday" } }));
    renderWithRouter(<DashboardPage />);

    expect(await screen.findByText(/OVERALL PERFORMANCE SCORE/i)).toBeTruthy();
    expect(screen.getByText(/Temperature Monitoring/i)).toBeTruthy();
    expect(screen.getAllByText(/Unavailable/i).length).toBeGreaterThanOrEqual(4);
    expect(screen.queryByText("Before optimization")).toBeNull();
    expect(screen.getByText("Operating System")).toBeTruthy();
    expect(screen.getByText("Optimization State")).toBeTruthy();
    expect(screen.getByText("Timer Resolution")).toBeTruthy();
    expect(screen.getByText("Restore Point")).toBeTruthy();
  });

  it("populates real Windows 11 OS + language, timer resolution, Ready/Degraded state, and verified restore point", async () => {
    let collectorErrors: Record<string, string> = {};
    (window as { chrome?: unknown }).chrome = {
      webview: {
        addEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.add(h),
        removeEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.delete(h),
        postMessage: (raw: string) => {
          const frame = JSON.parse(raw) as { id?: string; action: string };
          queueMicrotask(() => {
            if (frame.action === "system:scan") {
              emitHost({
                id: frame.id,
                ok: true,
                timestampUtc: new Date().toISOString(),
                readings: {
                  os: {
                    name: "Windows 11 Home Single Language 26H2",
                    productName: "Windows 11 Home Single Language",
                    edition: "Home Single Language",
                    displayVersion: "26H2",
                    language: "en-GB",
                    fullName: "Windows 11 Home Single Language (26H2, Build 26300.10075) 64-bit",
                    build: "26300.10075",
                  },
                  cpu: { model: "Core Ultra 9", cores: 16, threads: 24, loadPct: 12, tempC: 38 },
                  ram: { totalGb: 32, usedGb: 10.4, spec: "32 GB DDR5" },
                  gpu: { model: "RTX 4050", loadPct: 4, tempC: null, vramUsedGb: 0.4, vramTotalGb: 6 },
                  storage: { model: "NVMe0", usedGb: 200, totalGb: 1000, healthPct: 100, tempC: null },
                  latency: { dpcUs: 24, timerMs: 1.0, timerMinMs: 15.63, timerMaxMs: 0.5, timerSource: "ntdll!NtQueryTimerResolution" },
                  sources: { serviceConnected: true, collectorErrors },
                  backgroundProcesses: 110,
                },
              });
            } else if (frame.action === "restorepoint:status") {
              emitHost({ id: frame.id, ok: true, result: { isAvailable: true, isEnabled: true, drive: "C:", reason: "Protection enabled" } });
            } else if (frame.action === "restorepoint:list") {
              emitHost({ id: frame.id, ok: true, result: [{ sequenceNumber: 132, description: "Language Pack Removal", creationTimeDisplay: "2026-12-05" }] });
            } else {
              emitHost({ id: frame.id, ok: true, result: { success: true } });
            }
          });
        },
      },
    };

    applyHandshakePayload({ healthy: true, hostConnected: true, hostEngineReady: true, serviceConnected: true, backendMode: "windows-service" });
    await act(async () => {
      autoOptimize.refresh();
      await refreshRestorePointStatus(true);
    });

    renderWithRouter(<DashboardPage />);

    await waitFor(() => {
      expect(screen.getByText(/Windows 11 Home Single Language 26H2 · Build 26300\.10075 · en-GB/)).toBeTruthy();
      expect(screen.getByText("Ready")).toBeTruthy();
      expect(screen.getByText("1.00 ms")).toBeTruthy();
      expect(screen.getByText(/Enabled · Language Pack Removal/)).toBeTruthy();
    });
  });

  it("renders all 5 aligned Emulator Console fields and distinguishes stopped vs running vs ADB-ready vs guest-ready", async () => {
    let scenario: "stopped" | "adb-ready-only" | "guest-ready" = "stopped";
    (window as { chrome?: unknown }).chrome = {
      webview: {
        addEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.add(h),
        removeEventListener: (_t: string, h: (e: { data: unknown }) => void) => listeners.delete(h),
        postMessage: (raw: string) => {
          const frame = JSON.parse(raw) as { id?: string; action: string };
          queueMicrotask(() => {
            if (frame.action === "emulator-debloater:detect" || frame.action === "emulator-debloater:connect-scan") {
              const base = {
                success: true,
                adbResolvedPath: "C:\\Program Files\\BlueStacks_nxt\\HD-Adb.exe",
                adbResolutionSource: "BlueStacks_nxt",
                packages: [],
                connectedDevices: [],
                totalCount: 0,
                safeToDisableCount: 0,
                reviewRequiredCount: 0,
                protectedCount: 0,
                disabledCount: 0,
                uninstalledCount: 0,
                userInstalledCount: 0,
                systemAppsCount: 0,
                lastScannedUtc: new Date().toISOString(),
              };
              if (scenario === "stopped") {
                emitHost({
                  id: frame.id,
                  ok: true,
                  result: {
                    ...base,
                    connectionState: "EmulatorInstalledStopped",
                    connectionMessage: "BlueStacks 5 installed, currently stopped.",
                    emulatorInstalled: true,
                    emulatorRunning: false,
                    adbServerRunning: false,
                    deviceConnected: false,
                    androidGuestReady: false,
                    detectedEmulators: [{ instanceId: "bs5", displayName: "BlueStacks 5", isRunning: false, processId: 0, deviceSerial: "", androidVersion: "", adbEndpoint: "127.0.0.1:5555", identityVerified: false }],
                    activeInstance: { instanceId: "bs5", displayName: "BlueStacks 5", isRunning: false, processId: 0, deviceSerial: "", androidVersion: "", adbEndpoint: "127.0.0.1:5555", identityVerified: false },
                  },
                });
              } else if (scenario === "adb-ready-only") {
                emitHost({
                  id: frame.id,
                  ok: true,
                  result: {
                    ...base,
                    connectionState: "EmulatorRunningAdbDisconnected",
                    connectionMessage: "ADB server ready; no Android guest connected.",
                    emulatorInstalled: true,
                    emulatorRunning: true,
                    adbServerRunning: true,
                    deviceConnected: false,
                    androidGuestReady: false,
                    detectedEmulators: [{ instanceId: "bs5", displayName: "BlueStacks 5", isRunning: true, processId: 4208, deviceSerial: "", androidVersion: "", adbEndpoint: "127.0.0.1:5555", identityVerified: false }],
                    activeInstance: { instanceId: "bs5", displayName: "BlueStacks 5", isRunning: true, processId: 4208, deviceSerial: "", androidVersion: "", adbEndpoint: "127.0.0.1:5555", identityVerified: false },
                  },
                });
              } else {
                emitHost({
                  id: frame.id,
                  ok: true,
                  result: {
                    ...base,
                    connectionState: "GuestAvailableAndReady",
                    connectionMessage: "Android 11 guest booted and ready.",
                    emulatorInstalled: true,
                    emulatorRunning: true,
                    adbServerRunning: true,
                    deviceConnected: true,
                    androidGuestReady: true,
                    connectedDevices: [{ serial: "127.0.0.1:5555", state: "device", isOnline: true, product: "bs5", model: "Pixel", deviceName: "bs5", transportId: "1", rawLine: "127.0.0.1:5555 device" }],
                    detectedEmulators: [{ instanceId: "bs5", displayName: "BlueStacks 5", isRunning: true, processId: 4208, deviceSerial: "127.0.0.1:5555", androidVersion: "11", adbEndpoint: "127.0.0.1:5555", identityVerified: true }],
                    activeInstance: { instanceId: "bs5", displayName: "BlueStacks 5", isRunning: true, processId: 4208, deviceSerial: "127.0.0.1:5555", androidVersion: "11", adbEndpoint: "127.0.0.1:5555", identityVerified: true },
                  },
                });
              }
            } else {
              emitHost({ id: frame.id, ok: true, result: { entries: [] } });
            }
          });
        },
      },
    };

    applyHandshakePayload({ healthy: true, hostConnected: true, hostEngineReady: true, serviceConnected: true, backendMode: "windows-service" });
    renderWithRouter(<EmulatorDebloaterPage />);

    // Verify all 5 buttons & 5 info headers exist simultaneously
    expect(await screen.findByRole("button", { name: /Detect Emulator/i })).toBeTruthy();
    expect(screen.getByRole("button", { name: /Connect Default \(5555\)/i })).toBeTruthy();
    expect(screen.getByRole("button", { name: /Custom IP \/ Port/i })).toBeTruthy();
    expect(screen.getByRole("button", { name: /Restart ADB/i })).toBeTruthy();
    expect(screen.getByRole("button", { name: /Devices \(0\)/i })).toBeTruthy();

    await waitFor(() => {
      expect(screen.getByText("BlueStacks 5")).toBeTruthy();
      expect(screen.getByText("Android Version")).toBeTruthy();
      expect(screen.getByText("Device Serial")).toBeTruthy();
      expect(screen.getByText("ADB Server")).toBeTruthy();
      expect(screen.getAllByText("Stopped").length).toBeGreaterThanOrEqual(2);
      expect(screen.getByText("Unavailable")).toBeTruthy();
    });

    // State 2: Emulator running & ADB Server Ready does NOT mean connected
    scenario = "adb-ready-only";
    await act(async () => {
      screen.getByRole("button", { name: /Detect Emulator/i }).click();
    });
    await waitFor(() => {
      expect(screen.getByText(/Running · PID 4208/)).toBeTruthy();
      expect(screen.getAllByText("Server Ready").length).toBeGreaterThanOrEqual(1);
      expect(screen.getByText("Unavailable")).toBeTruthy();
    });

    // State 3: Connected guest
    scenario = "guest-ready";
    await act(async () => {
      screen.getByRole("button", { name: /Detect Emulator/i }).click();
    });
    await waitFor(() => {
      expect(screen.getByText("Android 11")).toBeTruthy();
      expect(screen.getAllByText("127.0.0.1:5555").length).toBeGreaterThanOrEqual(1);
    });
  });
});
