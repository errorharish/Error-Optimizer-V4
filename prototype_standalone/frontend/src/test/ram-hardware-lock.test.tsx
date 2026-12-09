import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { resetPageScans } from "@/lib/eo/pageScan";
import { buildRamTierOptions, RAM_TIER_KB_MAP, resolveEligibleRamTier } from "@/lib/eo/registryValues";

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

import { RegistryValuesRamPage } from "@/components/eo/pages/SystemPages";

function makeScanPayload(ramGb: number | null) {
  const hwAvail = ramGb !== null && resolveEligibleRamTier(ramGb) !== null;
  const eligibleTier = hwAvail ? resolveEligibleRamTier(ramGb) : null;
  const kb = eligibleTier ? RAM_TIER_KB_MAP[eligibleTier]! : 0;
  return [
    {
      id: "val.svchost.split_threshold",
      name: "SvcHostSplitThresholdInKB",
      status: hwAvail ? "Recommended" : "NotApplicable",
      isApplicable: hwAvail,
      isHardwareCompatible: hwAvail,
      restartRequired: true,
      currentValueDisplay: "0x00380000 (Default)",
      candidateValueDisplay: hwAvail ? `0x${(kb >>> 0).toString(16).toUpperCase().padStart(8, "0")} (${kb.toLocaleString()} KB)` : "Unavailable",
      detectedInstalledRamGb: ramGb ?? 0,
      eligibleRamTierGb: eligibleTier,
      recommendedRamTierGb: eligibleTier ?? 0,
      recommendedSplitThresholdKb: kb,
      hardwareDetectionAvailable: hwAvail,
      hardwareDetectionStatus: hwAvail ? "DETECTED" : "HARDWARE DETECTION UNAVAILABLE",
      whyApplicable: hwAvail ? `Matches detected ${eligibleTier} GB installed physical RAM.` : "HARDWARE DETECTION UNAVAILABLE — Physical RAM capacity could not be detected.",
      svchostCount: 68,
      svchostMemoryMb: 540.2,
      ramTierOptions: buildRamTierOptions(eligibleTier),
    },
  ];
}

describe("RAM Registry Hardware-Locked Selection", () => {
  beforeEach(() => {
    resetPageScans();
    mockSendHostRequest.mockReset();
    if (typeof Element !== "undefined" && !Element.prototype.scrollIntoView) {
      Element.prototype.scrollIntoView = vi.fn();
    }
  });

  it.each([8, 16, 24, 32, 64])(
    "auto-selects exact %i GB tier, marks only 1 tier ELIGIBLE, and rejects all mismatched tiers in UI",
    async (profileGb) => {
      mockSendHostRequest.mockImplementation(async (cmd: string) => {
        if (cmd === "registry:ram-scan") return makeScanPayload(profileGb);
        throw new Error(`Unexpected IPC call: ${cmd}`);
      });

      render(<RegistryValuesRamPage />);

      await waitFor(() => {
        expect(screen.getByText(`DETECTED: ${profileGb} GB · SELECTED: ${profileGb} GB`)).toBeInTheDocument();
      });

      // RAM TIER ELIGIBILITY MATRIX section and tier tile grid must be completely absent
      expect(screen.queryByText(/RAM TIER ELIGIBILITY MATRIX/i)).toBeNull();
      expect(screen.queryByRole("list", { name: /RAM tier eligibility/i })).toBeNull();

      // Preserved Installed Physical RAM Tier UI + dropdown options still enforce eligibility
      const selectBtn = screen.getByRole("button", { name: /Installed RAM size/i });
      expect(selectBtn).toHaveTextContent(`${profileGb} GB · ELIGIBLE`);
      fireEvent.click(selectBtn);

      const listbox = await screen.findByRole("listbox", { name: /Installed RAM size/i });
      const options = within(listbox).getAllByRole("option");
      const eligibleOpts = options.filter((o) => o.textContent?.includes("ELIGIBLE") && !o.textContent?.includes("INELIGIBLE"));
      expect(eligibleOpts).toHaveLength(1);
      expect(eligibleOpts[0]).toHaveTextContent(`${profileGb} GB`);

      // Attempt to select a mismatched tier -> rejected, detected tier retained, explanation shown
      const targetMismatch = profileGb === 16 ? 32 : 16;
      const mismatchOpt = options.find((o) => o.textContent?.includes(`${targetMismatch} GB`))!;
      fireEvent.click(mismatchOpt);

      expect(screen.getByRole("alert")).toHaveTextContent("Selected RAM size must match installed physical RAM");
      expect(screen.getByText(`DETECTED: ${profileGb} GB · SELECTED: ${profileGb} GB`)).toBeInTheDocument();
      expect(mockSendHostRequest).not.toHaveBeenCalledWith("registry:ram-apply", expect.anything(), expect.anything());
    },
  );

  it("disables mutation and displays HARDWARE DETECTION UNAVAILABLE when detection fails or is ambiguous", async () => {
    mockSendHostRequest.mockImplementation(async (cmd: string) => {
      if (cmd === "registry:ram-scan") return makeScanPayload(null);
      return null;
    });

    render(<RegistryValuesRamPage />);

    await waitFor(() => {
      expect(screen.getAllByText("HARDWARE DETECTION UNAVAILABLE").length).toBeGreaterThan(0);
    });

    expect(screen.queryByText(/RAM TIER ELIGIBILITY MATRIX/i)).toBeNull();
    expect(screen.queryByRole("list", { name: /RAM tier eligibility/i })).toBeNull();
    expect(screen.getByRole("button", { name: /Installed RAM size/i })).toBeDisabled();

    const applyBtn = screen.getByRole("button", { name: /Apply RAM Value/i });
    expect(applyBtn).toBeDisabled();
    const restoreBtn = screen.getByRole("button", { name: /Restore RAM Default/i });
    expect(restoreBtn).toBeDisabled();
  });
});
