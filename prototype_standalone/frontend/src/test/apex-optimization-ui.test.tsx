import { describe, it, expect, vi, beforeEach } from "vitest";
import React from "react";
import { render, screen, waitFor } from "@testing-library/react";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", () => ({
  Link: ({ children, ...props }: any) => <a {...props}>{children}</a>,
  useNavigate: () => vi.fn(),
  useLocation: () => ({ pathname: "/apex" }),
}));

vi.mock("../lib/eo/hostRpc", async () => {
  const actual = await vi.importActual<typeof import("../lib/eo/hostRpc")>("../lib/eo/hostRpc");
  return {
    ...actual,
    sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
  };
});

vi.mock("../lib/eo/nativeBridge", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../lib/eo/nativeBridge")>();
  return {
    ...actual,
    hasNativeBackend: () => true,
    useIsBackendConnected: () => true,
    isBackendConnected: () => true,
    isDesktopApp: () => true,
    isDevDemoAllowed: () => false,
  };
});

import { ApexOptimizationPage, normalizeApexPlan } from "../components/eo/pages/ApexOptimization";
import { TooltipProvider } from "../components/ui/tooltip";

describe("APEX Optimization UI Panel Removal & Count Parity Tests", () => {
  beforeEach(() => {
    mockSendHostRequest.mockReset();
  });

  it("completely removes ACTIVE STRATEGY PROFILE selector while resolving backend strategy and non-overlapping counts", async () => {
    const samplePlan = {
      planId: "plan-ui-1",
      selectedProfile: "MaximumPerformance",
      workloadFocus: "Universal",
      deduplicatedCount: 2,
      hardwareProfile: {
        cpuName: "Test Desktop CPU",
        physicalCores: 8,
        logicalProcessors: 16,
        gpuName: "Test Discrete GPU",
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
          candidateId: "elig_1",
          displayName: "Eligible Registry Tweak",
          categoryName: "CpuScheduling",
          originProfile: "Pro",
          target: "HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\\NtfsDisableLastAccessUpdate",
          actionType: "SetRegistryValue",
          risk: "Low",
          supportsBackup: true,
          isEligible: true,
          isAlreadyOptimal: false,
          isProtected: false,
          eligibilityStatus: "ELIGIBLE",
        },
        {
          candidateId: "opt_1",
          displayName: "Already Optimal Tweak",
          categoryName: "MemoryCache",
          originProfile: "Normal",
          target: "HKLM\\SOFTWARE\\Test\\Opt",
          actionType: "SetRegistryValue",
          risk: "Safe",
          isEligible: false,
          isAlreadyOptimal: true,
          isProtected: false,
          eligibilityStatus: "ALREADY_OPTIMIZED",
        },
        {
          candidateId: "prot_1",
          displayName: "Protected Defender Service",
          categoryName: "SystemIntegrity",
          originProfile: "Normal",
          target: "WinDefend",
          actionType: "SetServiceStartup",
          risk: "High",
          isEligible: false,
          isAlreadyOptimal: false,
          isProtected: true,
          eligibilityStatus: "BLOCKED_BY_SAFETY",
          exclusionExplanation: "Protected by SafetyKernel",
        },
        {
          candidateId: "unsup_1",
          displayName: "Unsupported Hardware Feature",
          categoryName: "CpuScheduling",
          originProfile: "Ultimate",
          target: "HKLM\\SYSTEM\\AMD\\X3D",
          actionType: "SetRegistryValue",
          risk: "Safe",
          isEligible: false,
          isAlreadyOptimal: false,
          isProtected: false,
          eligibilityStatus: "UNSUPPORTED",
          exclusionExplanation: "Requires AMD 3D V-Cache",
        },
        {
          candidateId: "inelig_1",
          displayName: "Missing Service Target",
          categoryName: "BackgroundConvergence",
          originProfile: "Normal",
          target: "Fax",
          actionType: "SetServiceStartup",
          risk: "Safe",
          isEligible: false,
          isAlreadyOptimal: false,
          isProtected: false,
          eligibilityStatus: "INELIGIBLE",
          exclusionExplanation: "Target 'Fax' is missing on this host.",
        },
      ],
    };

    mockSendHostRequest.mockImplementation(async (route: string) => {
      if (route === "apex:plan") return samplePlan;
      if (route === "apex:status") return { lastOptimizationProfile: "MaximumPerformance", lastBatchId: "" };
      return {};
    });

    render(
      <TooltipProvider>
        <ApexOptimizationPage />
      </TooltipProvider>,
    );

    await waitFor(() => {
      expect(screen.getByText("Eligible Registry Tweak")).toBeTruthy();
    });

    // 1. ACTIVE STRATEGY PROFILE UI panel & selector completely removed
    expect(screen.queryByText(/ACTIVE STRATEGY PROFILE/i)).toBeNull();
    expect(screen.queryByRole("group", { name: /APEX strategy profile/i })).toBeNull();
    expect(screen.queryByText(/Select a strategy profile/i)).toBeNull();

    // 2. Backend apex:plan called without hardcoding UI-selected override
    expect(mockSendHostRequest).toHaveBeenCalledWith(
      "apex:plan",
      { workloadFocus: "Universal" },
      45000,
    );

    // 3. Summary counts display mutually exclusive buckets (5 = 1+1+1+1+1) without overlapping metadata
    expect(screen.queryByText(/unsupported · .*protected/i)).toBeNull();
    const summaryRegion = screen.getByRole("region", { name: "Catalog summary" });
    expect(summaryRegion.textContent).toContain("5");
    expect(summaryRegion.textContent).toContain("Protected");
    expect(summaryRegion.textContent).toContain("Unsupported");
    expect(summaryRegion.textContent).toContain("Ineligible");

    // 4. Backup capability metadata preserved accurately by normalizeApexPlan
    const norm = normalizeApexPlan({
      candidates: [
        { candidateId: "t1", rollbackStrategy: "Snapshot", supportsBackup: true },
        { candidateId: "t2", rollbackStrategy: "Transient", supportsBackup: false },
      ],
    });
    expect(norm?.candidates[0]?.supportsBackup).toBe(true);
    expect(norm?.candidates[1]?.supportsBackup).toBe(false);
  });
});
