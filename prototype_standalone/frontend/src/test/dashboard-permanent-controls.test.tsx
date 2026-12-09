import { describe, it, expect, vi, beforeEach } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";

const mockSendHostRequest = vi.fn();

vi.mock("@tanstack/react-router", () => ({
  Link: ({ children, ...props }: Record<string, unknown>) => <a {...props}>{children as React.ReactNode}</a>,
  useNavigate: () => vi.fn(),
  useLocation: () => ({ pathname: "/" }),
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
    isDevDemoAllowed: () => false,
  };
});

vi.mock("@/components/eo/useSystemScan", () => ({
  useSystemScan: () => ({
    phase: "done",
    progress: 100,
    stage: "Ready",
    result: null,
    error: null,
    start: vi.fn(),
  }),
}));

import { DashboardPage } from "@/components/eo/pages/Dashboard";
import { TooltipProvider } from "@/components/ui/tooltip";
import { resetInlineExecution } from "@/lib/eo/inlineExecutionStore";

describe("Dashboard Quick Optimize — Permanent Windows Update & Security Disable", () => {
  beforeEach(() => {
    resetInlineExecution("quick:wu-disable");
    resetInlineExecution("quick:security-disable");
    mockSendHostRequest.mockReset();
    mockSendHostRequest.mockImplementation(async (route: string) => {
      if (route === "system:scan") {
        return {
          timestampUtc: new Date().toISOString(),
          readings: {
            cpu: { loadPct: 22, tempC: 45, model: "Test CPU", cores: 8, threads: 16 },
            ram: { usedGb: 8, totalGb: 16, spec: "16 GB" },
            gpu: { loadPct: 5, vramUsedGb: 1, vramTotalGb: 8, tempC: 40, model: "Test GPU" },
            storage: { usedGb: 100, totalGb: 500, healthPct: 99, model: "NVMe" },
            latency: { dpcUs: 50, timerMs: 1.0 },
          },
        };
      }
      if (route === "auto:get-state") return { enabled: false, history: [], tasks: [] };
      if (route === "restorepoint:status") return { enabled: false, points: [] };
      if (route === "thermals:sample") return null;
      if (route === "debloat:wu-status") {
        return {
          isSupported: true,
          isDisabled: false,
          state: "Active",
          initialStateSummary: "Active (3/3 services enabled)",
        };
      }
      if (route === "security:status") {
        return {
          isSupported: true,
          tamperProtectionActive: false,
          state: "Active",
          allComponentsDisabled: false,
          summaryMessage: "2/16 disabled/already disabled, 14 active",
          components: [
            { id: "defender.realtime", name: "Real-Time Protection", status: "ACTIVE" },
            { id: "firewall.domain", name: "Windows Firewall — Domain Profile", status: "ACTIVE" },
          ],
        };
      }
      if (route === "debloat:wu-disable") {
        return {
          success: true,
          outcome: "VERIFIED",
          verified: true,
          message: "Disabled and verified via readback.",
        };
      }
      if (route === "security:disable") {
        return {
          success: true,
          outcome: "PARTIAL",
          verified: false,
          disabledCount: 12,
          alreadyDisabledCount: 2,
          blockedCount: 1,
          unsupportedCount: 1,
          failedCount: 0,
          message: "Partial completion: 12 disabled, 2 already disabled, 1 blocked, 1 unsupported.",
          components: [
            { id: "defender.av_config", name: "Antivirus Protection & Core Service (WinDefend)", status: "BLOCKED", reason: "WinDefend PPL active" },
          ],
        };
      }
      return {};
    });
  });

  it("renders both cards with matching Quick Optimize card UI and executes independently only after explicit confirmation", async () => {
    render(
      <TooltipProvider>
        <DashboardPage />
      </TooltipProvider>,
    );

    const wuBtn = await screen.findByRole("button", { name: /Permanent Windows Update Disable/i });
    const secBtn = await screen.findByRole("button", { name: /Permanent Windows Security Disable/i });
    expect(wuBtn).toBeInTheDocument();
    expect(secBtn).toBeInTheDocument();

    // Exact categories and descriptions
    expect(screen.getByText("WINDOWS UPDATE")).toBeInTheDocument();
    expect(screen.getByText("Disable automatic Windows updates with persistent configuration")).toBeInTheDocument();
    expect(screen.getByText("WINDOWS SECURITY")).toBeInTheDocument();
    expect(screen.getByText("Disable Windows Security protections and related security components")).toBeInTheDocument();

    // 1. Clicking Card A opens confirmation modal without executing immediately
    fireEvent.click(wuBtn);
    expect(await screen.findByText("Permanent Windows Update Disable?")).toBeInTheDocument();
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("debloat:wu-disable", expect.anything(), expect.anything());

    // Confirm button disabled until acknowledgement checked
    const wuConfirmBtn = screen.getByRole("button", { name: /^Disable Windows Updates$/i });
    expect(wuConfirmBtn).toBeDisabled();

    fireEvent.click(screen.getByRole("checkbox", { name: /security patches and Windows updates will no longer install automatically/i }));
    await waitFor(() => expect(wuConfirmBtn).not.toBeDisabled());
    fireEvent.click(wuConfirmBtn);

    await waitFor(() => {
      expect(mockSendHostRequest).toHaveBeenCalledWith("debloat:wu-disable", { confirmed: true }, 120000);
    });
    expect(await screen.findByText("Completed")).toBeInTheDocument();
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("security:disable", expect.anything(), expect.anything());

    // 2. Clicking Card B requires two-step explicit confirmation with malware/ransomware warning, and reports PARTIAL honestly
    fireEvent.click(secBtn);
    expect(await screen.findByText(/Disabling Windows Security protections substantially increases exposure/i)).toBeInTheDocument();
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("security:disable", expect.anything(), expect.anything());

    const step1Continue = screen.getByRole("button", { name: /Continue to Final Confirmation/i });
    expect(step1Continue).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { name: /malware, ransomware, malicious downloads, and network attacks/i }));
    expect(step1Continue).not.toBeDisabled();
    fireEvent.click(step1Continue);

    // Step 2: Still has NOT executed yet
    expect(mockSendHostRequest).not.toHaveBeenCalledWith("security:disable", expect.anything(), expect.anything());
    const finalDisableBtn = await screen.findByRole("button", { name: /Disable Windows Security Permanently/i });
    expect(finalDisableBtn).toBeDisabled();
    fireEvent.click(screen.getByRole("checkbox", { name: /Final confirmation/i }));
    expect(finalDisableBtn).not.toBeDisabled();
    fireEvent.click(finalDisableBtn);

    await waitFor(() => {
      expect(mockSendHostRequest).toHaveBeenCalledWith(
        "security:disable",
        { confirmed: true, warningAcknowledged: true },
        120000,
      );
    });
    expect(await screen.findByText("Partially Disabled")).toBeInTheDocument();
  }, 15000);
});
