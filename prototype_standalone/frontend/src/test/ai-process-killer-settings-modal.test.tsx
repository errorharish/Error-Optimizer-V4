import { describe, it, expect, vi, beforeEach } from "vitest";
import React from "react";
import { render, screen, fireEvent, waitFor, within } from "@testing-library/react";

const mockSendHostRequest = vi.fn();
const mockSubscribeHostEvent = vi.fn(() => () => {});

vi.mock("@/lib/eo/hostRpc", () => ({
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
  subscribeHostEvent: (...args: unknown[]) => mockSubscribeHostEvent(...args),
}));

vi.mock("@/lib/eo/nativeBridge", () => ({
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));

vi.mock("@/lib/eo/connectionStore", () => ({
  reconnectBackend: vi.fn().mockResolvedValue(undefined),
}));

vi.mock("sonner", () => ({
  toast: {
    success: vi.fn(),
    error: vi.fn(),
    info: vi.fn(),
  },
}));

import { AiProcessKillerPanel } from "../components/eo/AiProcessKillerPanel";
import { TooltipProvider } from "../components/ui/tooltip";

function renderPanel() {
  return render(
    <TooltipProvider>
      <AiProcessKillerPanel />
    </TooltipProvider>,
  );
}

function makeStatus(overrides: Record<string, unknown> = {}) {
  return {
    isEnabled: true,
    isBackgroundEngineRunning: true,
    masterAiEnabled: true,
    featureEnabled: true,
    startupPolicyEnabled: true,
    initialDiscoveryCompleted: true,
    workerState: "Running",
    startupStatusLabel: "Running",
    autoScanEnabled: true,
    scanIntervalMinutes: 15,
    lastScanUtc: "2026-12-09T12:00:00.000Z",
    nextScanUtc: "2026-12-09T12:15:00.000Z",
    activeAppsCount: 2,
    totalManagedApps: 5,
    protectedComponentsCount: 14,
    protectedAppIds: ["AfterFX"],
    managedApplications: [],
    protectedComponents: [],
    activeSessions: [],
    recentActivity: [],
    ...overrides,
  };
}

describe("AI Process Killer Panel & Compact Configure Settings Modal", () => {
  beforeEach(() => {
    mockSendHostRequest.mockReset();
    mockSubscribeHostEvent.mockClear();
  });

  it("shows synchronized Running/Active state when main toggle ON and omits redundant counters", async () => {
    const statusPayload = makeStatus();
    mockSendHostRequest.mockImplementation(async (cmd: string) => {
      if (cmd === "ai-process-killer:scan" || cmd === "ai-process-killer:get-status") return statusPayload;
      if (cmd === "ai-process-killer:get-sessions") return [];
      if (cmd === "ai-process-killer:get-audit-logs") return [];
      return { success: true };
    });

    renderPanel();

    await waitFor(() => {
      expect(screen.getByText("Active")).toBeTruthy();
      expect(screen.getByText("Running")).toBeTruthy();
    });

    expect(screen.queryByText(/Disabled \(Main toggle OFF\)/i)).toBeNull();
    expect(screen.queryByText(/Startup Discovered/i)).toBeNull();
    expect(screen.queryByText(/Pause Engine/i)).toBeNull();
    expect(screen.queryByText(/Activate Engine/i)).toBeNull();
    expect(screen.getByText(/15 min/)).toBeTruthy();
  });

  it("reflects true runtime protection failure/pause rather than faking Active from saved preference", async () => {
    const statusPayload = makeStatus({
      isEnabled: true,
      isBackgroundEngineRunning: false,
      workerState: "StartupFailed",
      startupStatusLabel: "Startup Failed",
      lastError: "Worker pipeline failed during initialization",
      nextScanUtc: null,
    });
    mockSendHostRequest.mockImplementation(async (cmd: string) => {
      if (cmd === "ai-process-killer:scan" || cmd === "ai-process-killer:get-status") return statusPayload;
      return [];
    });

    renderPanel();

    await waitFor(() => {
      const protectionMatches = screen.getAllByText("Startup Failed");
      expect(protectionMatches.length).toBeGreaterThanOrEqual(2);
    });
    expect(screen.queryByText("Active")).toBeNull();
  });

  it("reports Next Scan Disabled and Protection Paused when main toggle is OFF", async () => {
    const statusPayload = makeStatus({
      isEnabled: false,
      isBackgroundEngineRunning: false,
      featureEnabled: false,
      workerState: "Disabled",
      startupStatusLabel: "Disabled",
      nextScanUtc: null,
    });
    mockSendHostRequest.mockImplementation(async (cmd: string) => {
      if (cmd === "ai-process-killer:scan" || cmd === "ai-process-killer:get-status") return statusPayload;
      return [];
    });

    renderPanel();

    await waitFor(() => {
      expect(screen.getByText("Paused")).toBeTruthy();
      expect(screen.getAllByText("Disabled").length).toBeGreaterThanOrEqual(2);
    });
    const stats = screen.getByLabelText("AI Process Killer summary");
    expect(stats.textContent).toContain("Disabled");
  });

  it("opens Configure Settings as a compact Save/Cancel modal without enable toggles and discards Cancel edits", async () => {
    const statusPayload = makeStatus({ scanIntervalMinutes: 15 });
    mockSendHostRequest.mockImplementation(async (cmd: string) => {
      if (cmd === "ai-process-killer:scan" || cmd === "ai-process-killer:get-status") return statusPayload;
      return [];
    });

    renderPanel();
    await waitFor(() => expect(screen.getByText(/15 min/)).toBeTruthy());

    fireEvent.click(screen.getByRole("button", { name: /Configure Settings/i }));

    const dialog = await screen.findByRole("dialog");
    expect(dialog.textContent).toContain("Configure Settings");
    // Must contain presets + Custom, NO enable/disable toggle inside popup
    expect(within(dialog).getByRole("button", { name: "15 min" }).getAttribute("aria-pressed")).toBe("true");
    expect(within(dialog).queryByRole("switch")).toBeNull();
    expect(within(dialog).queryByText(/Enable/i)).toBeNull();

    // Selecting 30 min changes temporary state only — ZERO backend write before Save
    fireEvent.click(within(dialog).getByRole("button", { name: "30 min" }));
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("ai-process-killer:set-scan-interval", expect.anything());

    // Cancel discards unsaved changes and leaves saved 15 min intact
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(screen.getByText(/15 min/)).toBeTruthy();
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("ai-process-killer:set-scan-interval", expect.anything());

    // Reopening shows last successfully saved interval (15 min)
    fireEvent.click(screen.getByRole("button", { name: /Configure Settings/i }));
    const reopened = await screen.findByRole("dialog");
    expect(within(reopened).getByRole("button", { name: "15 min" }).getAttribute("aria-pressed")).toBe("true");
  });

  it("persists interval only on Save, validates custom intervals, and preserves previous interval if Save fails", async () => {
    let savedInterval = 10;
    let shouldFailSave = true;

    mockSendHostRequest.mockImplementation(async (cmd: string, payload?: Record<string, unknown>) => {
      if (cmd === "ai-process-killer:scan" || cmd === "ai-process-killer:get-status") {
        return makeStatus({ scanIntervalMinutes: savedInterval });
      }
      if (cmd === "ai-process-killer:set-scan-interval") {
        if (shouldFailSave) {
          throw new Error("IPC_FAILED: permission denied");
        }
        savedInterval = Number(payload?.minutes ?? savedInterval);
        return {
          success: true,
          scanIntervalMinutes: savedInterval,
          nextScanUtc: "2026-12-09T12:45:00.000Z",
        };
      }
      return [];
    });

    renderPanel();
    await waitFor(() => expect(screen.getByText(/10 min/)).toBeTruthy());

    fireEvent.click(screen.getByRole("button", { name: /Configure Settings/i }));
    const dialog = await screen.findByRole("dialog");

    // Test Custom interval invalid value rejected cleanly
    fireEvent.click(within(dialog).getByRole("button", { name: "Custom" }));
    const input = within(dialog).getByLabelText("Every") as HTMLInputElement;
    fireEvent.change(input, { target: { value: "0" } });
    expect(within(dialog).getByText(/greater than zero/i)).toBeTruthy();
    expect((within(dialog).getByRole("button", { name: "Save" }) as HTMLButtonElement).disabled).toBe(true);

    // Valid custom interval (45m) + Failed Save preserves 10m and surfaces error
    fireEvent.change(input, { target: { value: "45" } });
    const saveBtn = within(dialog).getByRole("button", { name: "Save" }) as HTMLButtonElement;
    expect(saveBtn.disabled).toBe(false);
    fireEvent.click(saveBtn);

    await waitFor(() => {
      expect(within(dialog).getByRole("alert").textContent).toContain("IPC_FAILED: permission denied");
    });
    expect(savedInterval).toBe(10);
    expect(screen.getByText(/10 minutes/)).toBeTruthy();

    // Now allow Save to succeed -> closes modal and updates to 45 min
    shouldFailSave = false;
    fireEvent.click(within(dialog).getByRole("button", { name: "Save" }));

    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(mockSendHostRequest).toHaveBeenCalledWith("ai-process-killer:set-scan-interval", { minutes: 45 });
    expect(screen.getByText(/45 minutes/)).toBeTruthy();
  });
});
