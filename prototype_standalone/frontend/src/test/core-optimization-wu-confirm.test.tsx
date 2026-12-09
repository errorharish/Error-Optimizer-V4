import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { resetPageScans } from "@/lib/eo/pageScan";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", async (orig) => ({
  ...(await orig<typeof import("@tanstack/react-router")>()),
  useNavigate: () => vi.fn(),
}));
vi.mock("@/lib/eo/nativeBridge", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/nativeBridge")>()),
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));
vi.mock("@/lib/eo/hostRpc", () => ({
  assertHostActionSucceeded: vi.fn(),
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
}));

import { CoreOptimizationPage } from "@/components/eo/pages/V4Pages";
import { OptimizationModalHost } from "@/components/eo/OptimizationModalFrame";

describe("Core Optimization Windows Update Removal Verification", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    resetPageScans();
    mockSendHostRequest.mockImplementation(async (route: string) => {
      if (route === "core-optimization:scan") {
        return { backgroundProcessCount: 82 };
      }
      if (route === "system:scan") {
        return { readings: { cpu: { loadPct: 12 }, gpu: { loadPct: 4 }, ram: { usedGb: 8, totalGb: 32 }, backgroundProcesses: 82 } };
      }
      if (route === "core-optimization:execute") {
        return {
          success: true,
          actionsVerifiedCount: 3,
          actionsAlreadyOptimalCount: 1,
          actionsFailedCount: 0,
          systemTuningActionsVerified: 2,
          actions: [],
        };
      }
      return {};
    });
  });

  it("executes Core Optimization directly without Windows Update High-Risk popup or Windows Update payload", async () => {
    render(
      <>
        <CoreOptimizationPage />
        <OptimizationModalHost />
      </>,
    );

    await screen.findByText(/Last scan/i);

    const runBtn = screen.getByRole("button", { name: /^Run Core$/i });
    fireEvent.click(runBtn);

    expect(screen.queryByTestId("universal-confirm-modal")).not.toBeInTheDocument();
    expect(screen.queryByText(/Disable Windows Automatic Updates/i)).not.toBeInTheDocument();

    await waitFor(() => {
      expect(mockSendHostRequest).toHaveBeenCalledWith(
        "core-optimization:execute",
        expect.objectContaining({
          workloadProfile: "Gaming",
        }),
        240000,
      );
    });
  });
});
