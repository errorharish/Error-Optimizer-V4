import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { resetPageScans } from "@/lib/eo/pageScan";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", async (orig) => ({
  ...(await orig<typeof import("@tanstack/react-router")>()),
  Link: ({ children }: { children: unknown }) => <>{children}</>,
  useNavigate: () => vi.fn(),
}));
vi.mock("@/lib/eo/nativeBridge", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/nativeBridge")>()),
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));
vi.mock("@/lib/eo/hostRpc", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/hostRpc")>()),
  assertHostActionSucceeded: vi.fn(),
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
  subscribeHostEvent: () => () => {},
}));

import { DebloatCenterPage } from "@/components/eo/pages/DebloatCenterPage";
import { OptimizationModalHost } from "@/components/eo/OptimizationModalFrame";

describe("Debloater Complete Migration Repair V2 — Modal Windows Update Integration & UI", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    resetPageScans();
    mockSendHostRequest.mockImplementation(async (route: string, payload?: Record<string, unknown>) => {
      if (route === "backup:create") {
        return { transactionId: "tx-bk-1", status: "CREATED" };
      }
      if (route === "backup:validate") {
        return { valid: true };
      }
      if (route === "debloat:unified-scan") {
        return {
          items: [
            {
              id: "debloat.appx.widgets_platform_runtime",
              name: "Remove Windows Widgets Platform Runtime",
              category: "Bloatware",
              risk: "Low",
              action: "RemoveAppxPackage",
              target: "Microsoft.WidgetsPlatformRuntime",
              eligibilityState: "ELIGIBLE",
              description: "Removes Microsoft.WidgetsPlatformRuntime background host.",
            },
            {
              id: "debloat.ui.start_phone_link_disable",
              name: "Disable Phone Link Integration in Start Menu",
              category: "Windows UI",
              risk: "Low",
              action: "SetRegistryValue",
              target: "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Start\\Companions\\Microsoft.YourPhone_8wekyb3d8bbwe\\IsEnabled",
              eligibilityState: "ELIGIBLE",
              description: "Hides Phone Link mobile companion pane from Start menu.",
            },
          ],
          totalCatalogCount: 2,
          eligibleCount: 2,
          alreadyOptimizedCount: 0,
          unsupportedCount: 0,
          ineligibleCount: 0,
          windowsUpdateStatus: {
            isSupported: true,
            isDisabled: false,
            state: "Active",
            initialStateSummary: "Active (3/3 services enabled, 17 update tasks active)",
            warnings: ["HIGH RISK: Disables automatic Windows security updates until restored."],
          },
        };
      }
      if (route === "debloat:apps-scan") {
        return { success: true, applications: [] };
      }
      if (route === "debloat:history") {
        return { success: true, entries: [] };
      }
      if (route === "debloat:wu-status") {
        return {
          isSupported: true,
          isDisabled: false,
          state: "Active",
          initialStateSummary: "Active (3/3 services enabled, 17 update tasks active)",
          warnings: ["HIGH RISK: Disables automatic Windows security updates until restored."],
        };
      }
      if (route === "debloat:unified-execute") {
        const wuEnabled = Boolean(payload?.["includeWindowsUpdateDisable"] && payload?.["windowsUpdateConfirmed"]);
        return {
          success: true,
          status: "COMPLETED",
          aggregateState: "COMPLETED",
          operations: wuEnabled
            ? [
                { id: "debloat.appx.widgets_platform_runtime", title: "Remove Windows Widgets Platform Runtime", outcome: "VERIFIED", succeeded: true, verified: true },
                { id: "debloat.ui.start_phone_link_disable", title: "Disable Phone Link Integration in Start Menu", outcome: "VERIFIED", succeeded: true, verified: true },
                { id: "debloat.wu.persistent_disable", title: "Disable Windows Automatic Updates (Persistent Control)", outcome: "VERIFIED", succeeded: true, verified: true, requiresRestart: true },
              ]
            : [
                { id: "debloat.appx.widgets_platform_runtime", title: "Remove Windows Widgets Platform Runtime", outcome: "VERIFIED", succeeded: true, verified: true },
                { id: "debloat.ui.start_phone_link_disable", title: "Disable Phone Link Integration in Start Menu", outcome: "VERIFIED", succeeded: true, verified: true },
              ],
          updatedWindowsUpdateStatus: {
            isSupported: true,
            isDisabled: wuEnabled,
            state: wuEnabled ? "Disabled" : "Active",
            lastBatchId: wuEnabled ? "wu_batch_debloat" : "",
          },
        };
      }
      if (route === "debloat:wu-restore") {
        return {
          success: true,
          outcome: "RESTORED",
          requiresRestart: true,
          message: "Restored Windows Update defaults.",
          updatedStatus: { isSupported: true, isDisabled: false, state: "Active" },
        };
      }
      return {};
    });
  });

  it("removes standalone WU card and hidden Debloat WU modal checkbox so WU lives exclusively in main Optimization Catalog", async () => {
    render(
      <>
        <DebloatCenterPage />
        <OptimizationModalHost />
      </>,
    );

    // 1. Standalone Windows Update card MUST NOT exist on the page
    await screen.findByText(/Remove Windows Widgets Platform Runtime/i);
    expect(screen.queryByTestId("debloat-windows-update-control")).not.toBeInTheDocument();

    // 2. Click Run Debloat -> opens DEBLOAT OPTIMIZATION CONFIRMATION without duplicate WU checkbox
    fireEvent.click(screen.getByRole("button", { name: /^Run Debloat$/i }));
    const modal = await screen.findByTestId("universal-confirm-modal");
    expect(modal).toBeInTheDocument();
    expect(screen.getByText("DEBLOAT OPTIMIZATION CONFIRMATION")).toBeInTheDocument();
    expect(screen.queryByText(/OPTIMIZATION OPTIMIZATION/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("checkbox", { name: /Also disable automatic Windows Updates \(HIGH RISK\)/i })).not.toBeInTheDocument();

    // 3. Declining (Cancel) causes ZERO execution requests
    fireEvent.click(screen.getByRole("button", { name: /^CANCEL$/i }));
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("debloat:unified-execute", expect.anything(), expect.anything());

    // 4. Re-open and confirm -> executes debloat without modifying Windows Update
    fireEvent.click(screen.getByRole("button", { name: /^Run Debloat$/i }));
    await screen.findByTestId("universal-confirm-modal");
    fireEvent.click(screen.getByRole("button", { name: /CONFIRM & OPTIMIZE/i }));

    await waitFor(() => {
      expect(mockSendHostRequest).toHaveBeenCalledWith(
        "debloat:unified-execute",
        expect.not.objectContaining({
          includeWindowsUpdateDisable: true,
        }),
        180000,
      );
    });
  }, 15000);
});
