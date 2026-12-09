import { describe, it, expect, vi, beforeEach } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import { resetPageScans } from "@/lib/eo/pageScan";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", () => ({
  Link: ({ children, ...props }: Record<string, unknown>) => <a {...props}>{children as React.ReactNode}</a>,
  useNavigate: () => vi.fn(),
  useLocation: () => ({ pathname: "/apex" }),
}));

vi.mock("@/lib/eo/hostRpc", async () => {
  const actual = await vi.importActual<typeof import("@/lib/eo/hostRpc")>("@/lib/eo/hostRpc");
  return {
    ...actual,
    sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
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
    isDevDemoAllowed: () => false,
  };
});

import { ApexOptimizationPage } from "@/components/eo/pages/ApexOptimization";
import { OptimizationModalHost } from "@/components/eo/OptimizationModalFrame";
import { TooltipProvider } from "@/components/ui/tooltip";

describe("Main Optimization Catalog — No Duplicate Windows Update or Security Execution Entry", () => {
  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    resetPageScans();
    mockSendHostRequest.mockReset();
    mockSendHostRequest.mockImplementation(async (route: string) => {
      if (route === "apex:plan") {
        return {
          planId: "plan-no-dup-1",
          selectedProfile: "MaximumPerformance",
          workloadFocus: "Universal",
          deduplicatedCount: 0,
          hardwareProfile: {
            cpuName: "Test CPU",
            physicalCores: 8,
            logicalProcessors: 16,
            gpuName: "Test GPU",
            vramGb: 12,
            totalRamGb: 32,
            hasNvmeStorage: true,
            isOnAcPower: true,
            osName: "Windows 11",
            osBuild: "26300",
            isWindows11: true,
            isAdministrator: true,
          },
          candidates: [
            {
              candidateId: "opt.other",
              displayName: "Regular Registry Optimization",
              categoryName: "CpuScheduling",
              originProfile: "Normal",
              target: "HKLM\\SOFTWARE\\Test\\Reg",
              actionType: "SetRegistryValue",
              risk: "Low",
              supportsBackup: true,
              isEligible: true,
              isAlreadyOptimal: false,
              isProtected: false,
              eligibilityStatus: "ELIGIBLE",
            },
          ],
          eligibleCount: 1,
          alreadyOptimalCount: 0,
          protectedCount: 0,
          unsupportedCount: 0,
          ineligibleCount: 0,
          categoryCounts: { CpuScheduling: 1 },
        };
      }
      if (route === "apex:status") return { lastBatchId: "" };
      return {};
    });
  });

  it("does not render duplicate Windows Update Disable or Windows Security Disable UI controls on APEX Optimization", async () => {
    render(
      <TooltipProvider>
        <ApexOptimizationPage />
        <OptimizationModalHost />
      </TooltipProvider>,
    );

    await screen.findByText("Regular Registry Optimization");
    expect(screen.queryByText(/Disable Windows Automatic Updates/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Permanent Windows Security Disable/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Disable$/i })).not.toBeInTheDocument();
    await waitFor(() => {
      expect(mockSendHostRequest).toHaveBeenCalledWith("apex:plan", expect.anything(), 45000);
    });
  });
});
