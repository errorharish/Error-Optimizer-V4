import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  RouterProvider,
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
} from "@tanstack/react-router";
import { TooltipProvider } from "@/components/ui/tooltip";
import { resetPageScans } from "@/lib/eo/pageScan";

const mockSendHostRequest = vi.fn();

vi.mock("@/lib/eo/nativeBridge", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/nativeBridge")>()),
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));
vi.mock("@/lib/eo/connectionStore", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/connectionStore")>()),
  isBackendConnected: () => true,
  reconnectBackend: vi.fn(async () => {}),
  useFeatureConnection: () => ({ available: true, mode: "windows-service", reason: "OK" }),
}));
vi.mock("@/lib/eo/hostRpc", () => ({
  assertHostActionSucceeded: vi.fn(),
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
}));

import { RegistryTweakPage } from "@/components/eo/pages/SystemPages";

function renderWithRouter(ui: React.ReactElement) {
  const root = createRootRoute({ component: () => <TooltipProvider>{ui}</TooltipProvider> });
  const index = createRoute({ getParentRoute: () => root, path: "/", component: () => null });
  const page = createRoute({ getParentRoute: () => root, path: "/$page", component: () => null });
  const router = createRouter({
    routeTree: root.addChildren([index, page]),
    history: createMemoryHistory({ initialEntries: ["/registry-tweak"] }),
  });
  return render(<RouterProvider router={router} />);
}

describe("Registry Intelligence unique catalog & summary counts", () => {
  beforeEach(() => {
    resetPageScans();
    mockSendHostRequest.mockReset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("displays exact backend summary counts without duplicate ownership entries", async () => {
    const planPayload = {
      moduleId: "RegistryIntelligence",
      totalCatalogCount: 5,
      eligibleCount: 2,
      alreadyOptimizedCount: 2,
      ineligibleCount: 1,
      optimizedCount: 1,
      items: [
        {
          id: "tweak.network.lanman_bw",
          name: "Disable SMB Network Bandwidth Throttling",
          category: "Network",
          risk: "Low",
          eligibilityState: "ELIGIBLE",
          requiresAdmin: true,
          target: "HKLM\\SYSTEM\\CurrentControlSet\\Services\\LanmanWorkstation\\Parameters\\DisableBandwidthThrottling",
          valueType: "REG_DWORD",
          currentValue: "NOT SET (Default)",
          targetValue: "1 (Unthrottled SMB)",
          isApplied: false,
          reason: "Applicable to current system registry and ready to optimize",
        },
        {
          id: "tweak.privacy.publish_activities",
          name: "Disable Publishing User Timeline Activities",
          category: "Privacy",
          risk: "Low",
          eligibilityState: "ELIGIBLE",
          requiresAdmin: true,
          target: "HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\System\\PublishUserActivities",
          valueType: "REG_DWORD",
          currentValue: "NOT SET (Default)",
          targetValue: "0 (Disabled)",
          isApplied: false,
          reason: "Applicable to current system registry and ready to optimize",
        },
      ],
      excludedItems: [
        {
          id: "tweak.privacy.upload_activities",
          name: "Disable Uploading User Timeline Activities",
          category: "Privacy",
          risk: "Low",
          eligibilityState: "ALREADY_OPTIMIZED",
          target: "HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\System\\UploadUserActivities",
          valueType: "REG_DWORD",
          currentValue: "0",
          targetValue: "0 (Disabled)",
          isApplied: true,
          reason: "Applied and verified via registry readback.",
        },
        {
          id: "tweak.power.faststartup",
          name: "Disable Fast Startup (Hiberboot)",
          category: "Power",
          risk: "Medium",
          eligibilityState: "ALREADY_OPTIMIZED",
          target: "HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Power\\HiberbootEnabled",
          valueType: "REG_DWORD",
          currentValue: "0",
          targetValue: "0 (Disabled)",
          isApplied: false,
          reason: "Already configured to optimal target value '0 (Disabled)'",
        },
        {
          id: "tweak.gpu.preemption",
          name: "Disable GPU Preemption",
          category: "GPU",
          risk: "High",
          eligibilityState: "NOT_APPLICABLE",
          target: "HKLM\\SYSTEM\\CurrentControlSet\\Control\\GraphicsDrivers\\Scheduler\\EnablePreemption",
          valueType: "REG_DWORD",
          currentValue: "NOT CONFIGURED",
          targetValue: "0 (Disabled)",
          isApplied: false,
          reason: "Value does not exist on this subsystem.",
        },
      ],
    };

    mockSendHostRequest.mockImplementation(async (action: string) => {
      if (action === "registry:tweaks-scan") return planPayload;
      return {};
    });

    renderWithRouter(<RegistryTweakPage />);

    await waitFor(() => {
      expect(screen.getByText("Disable SMB Network Bandwidth Throttling")).toBeTruthy();
      expect(screen.getByText("Disable Publishing User Timeline Activities")).toBeTruthy();
    });

    // Verify mutually exclusive canonical summary labels match backend counts (2 Eligible + 2 Optimized + 1 Ineligible = 5 Total)
    expect(screen.getByText("Catalog Items")).toBeTruthy();
    expect(screen.getByText("5")).toBeTruthy();
    expect(screen.getByText("Eligible")).toBeTruthy();
    expect(screen.getByText("Optimized")).toBeTruthy();
    expect(screen.getByText("Ineligible")).toBeTruthy();
    expect(screen.getByText("Selected")).toBeTruthy();
    expect(screen.queryByText("Already Optimal")).toBeNull();
    expect(screen.getByText(/50% optimal · 1 applied by EO/i)).toBeTruthy();

    // Ensure duplicate warnings never appear anywhere
    expect(screen.queryByText(/Authoritative owner is/i)).toBeNull();
    expect(screen.queryByText(/Cross-page duplication/i)).toBeNull();

    // Open transparency details modal and verify real path & value readback fields render
    const detailButtons = screen.getAllByRole("button", { name: /Details/i });
    await act(async () => {
      fireEvent.click(detailButtons[0]!);
    });
    expect(screen.getByText(/DisableBandwidthThrottling/)).toBeTruthy();
    expect(screen.getByText("1 (Unthrottled SMB)")).toBeTruthy();
  });

  it("shows an honest empty state when zero eligible unique optimizations exist", async () => {
    mockSendHostRequest.mockImplementation(async (action: string) => {
      if (action === "registry:tweaks-scan") {
        return {
          moduleId: "RegistryIntelligence",
          totalCatalogCount: 2,
          eligibleCount: 0,
          alreadyOptimizedCount: 1,
          ineligibleCount: 1,
          optimizedCount: 0,
          items: [],
          excludedItems: [
            {
              id: "tweak.power.faststartup",
              name: "Disable Fast Startup (Hiberboot)",
              category: "Power",
              risk: "Medium",
              eligibilityState: "ALREADY_OPTIMIZED",
              isApplied: false,
              reason: "Already configured to optimal target value '0 (Disabled)'",
            },
            {
              id: "tweak.gpu.preemption",
              name: "Disable GPU Preemption",
              category: "GPU",
              risk: "High",
              eligibilityState: "NOT_APPLICABLE",
              isApplied: false,
              reason: "Value does not exist on this subsystem.",
            },
          ],
        };
      }
      return {};
    });

    renderWithRouter(<RegistryTweakPage />);

    await waitFor(() => {
      expect(screen.getByText(/No eligible Registry Intelligence optimizations are actionable on this machine/i)).toBeTruthy();
    });
  });
});
