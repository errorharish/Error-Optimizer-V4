import { describe, it, expect, vi, beforeEach } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { resetPageScans } from "@/lib/eo/pageScan";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", () => ({
  Link: ({ children, ...props }: Record<string, unknown>) => <a {...props}>{children as React.ReactNode}</a>,
  useNavigate: () => vi.fn(),
  useLocation: () => ({ pathname: "/input-optimizer" }),
}));

vi.mock("@/lib/eo/hostRpc", async () => {
  const actual = await vi.importActual<typeof import("@/lib/eo/hostRpc")>("@/lib/eo/hostRpc");
  return {
    ...actual,
    sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
    subscribeHostEvent: () => () => {},
  };
});

vi.mock("@/lib/eo/nativeBridge", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/eo/nativeBridge")>();
  return {
    ...actual,
    hasNativeBackend: () => true,
    useIsBackendConnected: () => true,
    isBackendConnected: () => true,
    isDesktopApp: () => true,
  };
});

import { InputOptimizerPage } from "@/components/eo/pages/SystemPages";
import { TooltipProvider } from "@/components/ui/tooltip";

describe("Input Optimizer Core Diagnostics & Devices UI", () => {
  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    resetPageScans();
    mockSendHostRequest.mockReset();
    mockSendHostRequest.mockImplementation(async (route: string, payload?: Record<string, unknown>) => {
      if (route === "input:scan") {
        return {
          selectedProfile: payload?.["profile"] ?? "CompetitiveGaming",
          actions: [
            {
              id: "mouse.speed",
              name: "Disable Enhance Pointer Precision",
              category: "Mouse",
              risk: "CORE",
              status: "PENDING",
              applicable: true,
              currentValue: "1,6,10",
              targetValue: "0,0,0",
              reason: "Acceleration active",
            },
          ],
          excludedActions: [],
          devices: [
            {
              deviceId: "1001",
              deviceName: "Superlight USB Mouse",
              deviceType: "Mouse",
              transportType: "2.4GHz Wireless",
              manufacturer: "Logitech",
              vid: "046D",
              pid: "C547",
              driverProvider: "Logitech",
              driverVersion: "2.0.1",
              hidUsageName: "Generic Desktop Pointer / Mouse",
              deviceStatus: "OK",
              usbControllerName: "AMD USB 3.10 eXtensible Host Controller",
              usbPowerPolicySummary: "Power parameters not overridden",
              pollingRateStatus: "UNKNOWN",
            },
          ],
          timerResolutionMs: 0.5,
        };
      }
      if (route === "input:latency-test") {
        return {
          hasInput: true,
          samples: 250,
          avgIntervalMs: 1.0,
          pollingHz: 1000,
          jitterMs: 0.12,
          timerResolutionMs: 0.5,
          report: {
            status: "MEASURED",
            medianIntervalMs: 1.0,
            p95IntervalMs: 1.15,
            p99IntervalMs: 1.45,
            maxIntervalMs: 2.1,
            longGapCount: 0,
            burstCount: 1,
            totalKeyboardEvents: 12,
            motionStability: {
              confidence: "High",
              angleSnapScore: 1.12,
              summary: "Active motion stable.",
              limitations: "Curved motion recommended.",
            },
          },
          aimShake: {
            primaryClassification: "WINDOWS_INPUT_PATH",
            classificationConfidence: "High",
          },
        };
      }
      return {};
    });
  });

  it("renders profile selector, raw input motion/aim classification, extended devices modal, and omits removed DPC/ISR and PresentMon panels", async () => {
    render(
      <TooltipProvider>
        <InputOptimizerPage />
      </TooltipProvider>,
    );

    expect(await screen.findByText("Disable Enhance Pointer Precision")).toBeInTheDocument();

    // Verify removed panels and controls are permanently absent
    expect(screen.queryByText(/DPC\/ISR & CPU CONTENTION/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Capture 5s DPC\/ISR Trace/i })).not.toBeInTheDocument();
    expect(screen.queryByText(/FRAME-TIME & 1% LOW FPS \(PRESENTMON\)/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Capture Baseline/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Compare After/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Target game or emulator process")).not.toBeInTheDocument();

    // Run 5s Raw Input & Motion Stability test
    fireEvent.click(screen.getByRole("button", { name: "5 SEC TEST" }));
    expect(await screen.findByText("WINDOWS_INPUT_PATH")).toBeInTheDocument();
    expect(screen.getByText(/Angle-Snap Index: 1\.12x/i)).toBeInTheDocument();

    // Inspect extended hardware & USB power modal
    fireEvent.click(screen.getByRole("button", { name: /Devices/i }));
    expect(await screen.findByText(/Superlight USB Mouse/i)).toBeInTheDocument();
    expect(screen.getByText(/UNKNOWN/i)).toBeInTheDocument();
  });
});
