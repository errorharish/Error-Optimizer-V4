import { describe, it, expect, vi } from "vitest";
import React from "react";
import { render, screen, fireEvent, within } from "@testing-library/react";

vi.mock("@tanstack/react-router", () => ({
  Link: ({ children, ...props }: any) => <a {...props}>{children}</a>,
  useNavigate: () => vi.fn(),
  useLocation: () => ({ pathname: "/" }),
}));
import { PageErrorBoundary } from "../components/eo/PageErrorBoundary";
import { AiOptimizationPage } from "../components/eo/pages/MiscPages";
import { AiProcessKillerPanel, deriveIntelDecision, deriveIntelState } from "../components/eo/AiProcessKillerPanel";
import { WorkloadOptimizationPanel } from "../components/eo/WorkloadOptimizationPanel";
import {
  normalizeProcessKillerStatus,
  normalizePowerPlanResponse,
  normalizePowerPlanItem,
  normalizeResolvedWorkload,
  normalizeOptimizationPlan,
  normalizeAutoOptimizeRun,
  deriveAiEngineControlState,
} from "../lib/eo/aiOptimizationNormalizer";
import { TooltipProvider } from "../components/ui/tooltip";
import {
  summarizeWorkloads,
  resolveWorkloads,
  getCategoryRule,
} from "../lib/eo/workload/optimizer";

describe("AI Optimization Global UI Runtime Error Hardening Test Suite (14 Scenarios)", () => {
  // Scenario 1: Valid AI Optimization response
  it("Scenario 1: parses valid AI Optimization responses cleanly", () => {
    const validStatus = normalizeProcessKillerStatus({
      isEnabled: true,
      autoActivationEnabled: true,
      autoCleanupEnabled: true,
      managedApplications: [
        {
          id: "app-discord",
          displayName: "Discord",
          publisher: "Discord Inc.",
          installPath: "C:\\Discord",
          mainExecutablePath: "C:\\Discord\\Discord.exe",
          mainProcessNames: ["Discord.exe"],
          isRunning: true,
          activeProcessCount: 2,
          activeProcessIds: [1001, 1002],
          totalCpuPercent: 1.2,
          totalWorkingSetMb: 240,
          isExcluded: false,
          state: "Running",
          gracePeriodRemainingSeconds: 0,
          components: [
            {
              id: "comp-discord-helper",
              name: "DiscordHelper.exe",
              displayName: "Discord Helper",
              type: "HelperProcess",
              appId: "app-discord",
              classification: "OptionalBackground",
              currentRunningState: "Running",
              currentStartupType: "Automatic",
              originalStartupType: "Automatic",
              originalRunningState: "Running",
              isShared: false,
              sharedWithAppIds: [],
              dependentServices: [],
              servicesDependedOn: [],
              confidence: "High",
              isRequiredForApp: false,
            },
          ],
        },
      ],
    });

    expect(validStatus.managedApplications.length).toBe(1);
    expect(validStatus.managedApplications[0]!.components.length).toBe(1);
    expect(validStatus.managedApplications[0]!.components[0]!.displayName).toBe("Discord Helper");
  });

  // Scenario 2: Empty recommendations
  it("Scenario 2: handles empty recommendations and collections without throwing", () => {
    const emptyStatus = normalizeProcessKillerStatus({
      managedApplications: [],
      protectedComponents: [],
      activeSessions: [],
      recentActivity: [],
    });

    expect(emptyStatus.managedApplications).toEqual([]);
    expect(emptyStatus.protectedComponents).toEqual([]);
    expect(emptyStatus.activeSessions).toEqual([]);
    expect(emptyStatus.recentActivity).toEqual([]);

    const summary = summarizeWorkloads([]);
    expect(summary.running).toBe(0);
    expect(summary.optimized).toBe(0);
    expect(summary.autoActions).toBe(0);
  });

  // Scenario 3: Missing optional collection
  it("Scenario 3: handles null/undefined optional collections seamlessly", () => {
    const statusWithNulls = normalizeProcessKillerStatus({
      managedApplications: null,
      protectedComponents: undefined,
      activeSessions: null,
      recentActivity: undefined,
    });

    expect(Array.isArray(statusWithNulls.managedApplications)).toBe(true);
    expect(Array.isArray(statusWithNulls.protectedComponents)).toBe(true);
    expect(Array.isArray(statusWithNulls.activeSessions)).toBe(true);
    expect(Array.isArray(statusWithNulls.recentActivity)).toBe(true);

    // App with null components inside
    const statusWithAppNullComps = normalizeProcessKillerStatus({
      managedApplications: [
        {
          id: "app-1",
          displayName: "App Without Comps",
          components: null,
        },
      ],
    });
    expect(Array.isArray(statusWithAppNullComps.managedApplications[0]!.components)).toBe(true);
    expect(statusWithAppNullComps.managedApplications[0]!.components.length).toBe(0);
  });

  // Scenario 4: Missing required collection
  it("Scenario 4: provides complete default contract when required collections are omitted", () => {
    const bareObject = normalizeProcessKillerStatus({});
    expect(bareObject.isEnabled).toBe(true);
    expect(bareObject.managedApplications).toBeInstanceOf(Array);
    expect(bareObject.protectedComponents).toBeInstanceOf(Array);
    expect(bareObject.activeSessions).toBeInstanceOf(Array);
    expect(bareObject.recentActivity).toBeInstanceOf(Array);
  });

  // Scenario 5: Null backend response
  it("Scenario 5: safely falls back to default structure on null backend response", () => {
    const nullStatus = normalizeProcessKillerStatus(null);
    expect(nullStatus.isEnabled).toBe(true);
    expect(nullStatus.managedApplications).toEqual([]);

    const nullPower = normalizePowerPlanResponse(null);
    expect(nullPower.plans).toEqual([]);
  });

  // Scenario 6: IPC failure / timeout
  it("Scenario 6: PageErrorBoundary isolates runtime crashes gracefully", () => {
    const ProblemChild = () => {
      throw new Error("Simulated IPC Network Timeout");
    };

    render(
      <PageErrorBoundary page="ai-optimization">
        <ProblemChild />
      </PageErrorBoundary>,
    );

    expect(screen.getByText(/Failed to load AI-OPTIMIZATION/i)).toBeDefined();
    expect(screen.getByText(/RECOVERABLE ERROR/i)).toBeDefined();
    expect(screen.getAllByText(/Simulated IPC Network Timeout/i).length).toBeGreaterThan(0);
  });

  // Scenario 7: Delayed response & Lovable 4-column intelligence table baseline
  it("Scenario 7: renders initial default Lovable intelligence table cleanly during delayed responses", () => {
    const { container } = render(<AiProcessKillerPanel />);
    expect(container).toBeDefined();
    expect(screen.getByText(/Scanning for installed applications/i)).toBeDefined();
    expect(screen.getByText(/MANAGED APPLICATIONS/i)).toBeDefined();
    expect(screen.getByPlaceholderText(/Search application or component/i)).toBeDefined();
    expect(screen.getByText(/Application \/ Component/i)).toBeDefined();
    expect(screen.getByText(/^Decision$/i)).toBeDefined();
  });

  // Scenario 7b: Derive intelligence state truthfully when C# BuildStatusFromSummary leaves Confidence = Unknown
  it("Scenario 7b: preserves backend Protected/Active/Inactive classifications over default Unknown confidence", () => {
    const protState = deriveIntelState({
      id: "1",
      name: "dwm.exe",
      displayName: "Desktop Window Manager",
      type: "BackgroundProcess",
      appId: "Windows",
      classification: "Protected",
      currentRunningState: "Running",
      currentStartupType: "Automatic",
      originalStartupType: "Automatic",
      originalRunningState: "Running",
      isShared: false,
      sharedWithAppIds: [],
      dependentServices: [],
      servicesDependedOn: [],
      confidence: "Unknown",
      isRequiredForApp: true,
    });
    expect(protState).toBe("Protected");
    expect(deriveIntelDecision(protState)).toBe("Protected");

    const unwantedState = deriveIntelState({
      id: "2",
      name: "eobackgroundtestworker",
      displayName: "EO Test Worker",
      type: "BackgroundProcess",
      appId: "eobackgroundtestworker",
      classification: "Inactive",
      currentRunningState: "Running",
      currentStartupType: "Unknown",
      originalStartupType: "Unknown",
      originalRunningState: "Unknown",
      isShared: false,
      sharedWithAppIds: [],
      dependentServices: [],
      servicesDependedOn: [],
      confidence: "Unknown",
      isRequiredForApp: false,
    });
    expect(unwantedState).toBe("Unwanted Background");
    expect(deriveIntelDecision(unwantedState)).toBe("Eligible");

    const activeState = deriveIntelState({
      id: "3",
      name: "chrome.exe",
      displayName: "Google Chrome",
      type: "BackgroundProcess",
      appId: "Google Chrome",
      classification: "Active",
      currentRunningState: "Running",
      currentStartupType: "Unknown",
      originalStartupType: "Unknown",
      originalRunningState: "Unknown",
      isShared: false,
      sharedWithAppIds: [],
      dependentServices: [],
      servicesDependedOn: [],
      confidence: "Unknown",
      isRequiredForApp: true,
    });
    expect(activeState).toBe("Active");
    expect(deriveIntelDecision(activeState)).toBe("Keep Running");
  });

  // Scenario 8: Invalid recommendation item / invalid power plan (null guid/name)
  it("Scenario 8: handles invalid power plans with null guid or name", () => {
    const badPlan = normalizePowerPlanItem({
      name: null,
      guid: undefined,
      planType: null,
    });

    expect(badPlan.name).toBe("Windows Power Plan");
    expect(typeof badPlan.name.toLowerCase()).toBe("string");
    expect(badPlan.guid).toBe("381b4222-f694-41f0-9685-ff5bb260df2e");
    expect(typeof badPlan.guid.toLowerCase()).toBe("string");
  });

  // Scenario 9: Missing risk metadata
  it("Scenario 9: provides safe fallback when plan risk metadata is missing", () => {
    const plan = normalizeOptimizationPlan({
      actions: null,
      notes: null,
      risk: undefined,
    });

    expect(plan.risk).toBe("Safe");
    expect(plan.actions).toEqual([]);
    expect(plan.notes).toEqual([]);

    // Verify summarizeWorkloads handles missing w.plan or undefined actions
    const summary = summarizeWorkloads([
      {
        pid: 999,
        appId: "app",
        name: "Test",
        exe: "test.exe",
        category: "GAMES",
        startedAt: Date.now(),
        origin: "EXTERNAL",
        paused: false,
        foreground: true,
        status: "OPTIMIZED",
        plan: null as any,
        contention: false,
      },
    ]);
    expect(summary.autoActions).toBe(0);
    expect(summary.safe).toBe(0);
  });

  // Scenario 10: Unknown workload category
  it("Scenario 10: maps unknown or lowercase workload categories to safe rules without crashing", () => {
    expect(getCategoryRule("UTILITY").cores).toBe(6);
    expect(getCategoryRule("BENCHMARK").cores).toBe(6);
    expect(getCategoryRule("games").cores).toBe(6);
    expect(getCategoryRule("creative").cores).toBe(6);
    expect(getCategoryRule("video ai").cores).toBe(4);
    expect(getCategoryRule(null).cores).toBe(6);

    const workloads: any[] = [
      {
        pid: 1234,
        appId: "unknown-app",
        name: "Unknown App",
        exe: "unknown.exe",
        category: "CUSTOM_UNKNOWN_CAT",
        startedAt: Date.now(),
        origin: "EXTERNAL",
        foreground: true,
        status: "OPTIMIZED",
        plan: {
          priority: "HIGH",
          affinity: [2, 3],
          memory: "Protected",
          gpu: "Default",
          actions: ["Priority Boost"],
          notes: ["Running"],
          risk: "Safe",
        },
        contention: false,
      },
    ];

    expect(() => summarizeWorkloads(workloads)).not.toThrow();
    const sum = summarizeWorkloads(workloads);
    expect(sum.running).toBe(1);
    expect(sum.memMb).toBeGreaterThan(0);

    const running = [
      {
        pid: 5678,
        appId: "test-app",
        name: "Test App",
        exe: "test.exe",
        category: "BENCHMARK_PRO" as any,
        startedAt: Date.now(),
        origin: "EXTERNAL" as const,
        paused: false,
      },
    ];

    expect(() => resolveWorkloads(running, 5678)).not.toThrow();
    const resolved = resolveWorkloads(running, 5678);
    expect(resolved.length).toBe(1);
    expect(resolved[0]!.plan.priority).toBe("HIGH");
  });

  // Scenario 11: Route navigation during loading
  it("Scenario 11: mounts and unmounts WorkloadOptimizationPanel cleanly", () => {
    const { unmount } = render(<WorkloadOptimizationPanel />);
    expect(() => unmount()).not.toThrow();
  });

  // Scenario 12: Retry after failure via PageErrorBoundary
  it("Scenario 12: PageErrorBoundary offers a working Retry action", () => {
    let shouldFail = true;
    const FlakyComponent = () => {
      if (shouldFail) {
        throw new Error("Temporary Bridge Disconnect");
      }
      return <div>Recovered Successfully</div>;
    };

    render(
      <PageErrorBoundary page="ai-workload">
        <FlakyComponent />
      </PageErrorBoundary>,
    );

    expect(screen.getAllByText(/Temporary Bridge Disconnect/i).length).toBeGreaterThan(0);

    shouldFail = false;
    const retryBtn = screen.getByRole("button", { name: /Retry this page/i });
    fireEvent.click(retryBtn);

    expect(screen.getByText(/Recovered Successfully/i)).toBeDefined();
  });

  // Scenario 13: Confirmation modal rendering
  it("Scenario 13: modal states in WorkloadOptimizationPanel render safely", () => {
    const { container } = render(<WorkloadOptimizationPanel />);
    const addBtn = screen.getByRole("button", { name: /\+ Add custom app/i });
    fireEvent.click(addBtn);

    expect(screen.getByText(/Add Custom Application/i)).toBeDefined();
    expect(screen.getByText(/Executable path/i)).toBeDefined();
  });

  // Scenario 14: Backend response contract mismatch (PascalCase vs camelCase)
  it("Scenario 14: parses PascalCase C# backend response seamlessly", () => {
    const pascalStatus = normalizeProcessKillerStatus({
      IsEnabled: true,
      AutoActivationEnabled: true,
      ManagedApplications: [
        {
          Id: "app-pascal",
          DisplayName: "Pascal C# Process",
          Publisher: "Enterprise Co.",
          MainExecutablePath: "C:\\App\\app.exe",
          Components: [
            {
              Id: "comp-pascal-service",
              Name: "PascalService",
              DisplayName: "Pascal Service Worker",
              Type: "WindowsService",
              Classification: "RequiredRuntime",
              IsShared: true,
            },
          ],
        },
      ],
      ProtectedComponents: [
        {
          Id: "prot-1",
          DisplayName: "Protected Kernel",
          Name: "kernel.sys",
        },
      ],
      ActiveSessions: [
        {
          SessionId: "sess-1",
          AppId: "app-pascal",
          DisplayName: "Pascal Session",
          MainPids: [4321],
        },
      ],
      RecentActivity: [
        {
          Id: "act-1",
          AppName: "Pascal App",
          ComponentName: "Service",
          Action: "Start",
        },
      ],
    });

    expect(pascalStatus.isEnabled).toBe(true);
    expect(pascalStatus.managedApplications.length).toBe(1);
    expect(pascalStatus.managedApplications[0]!.id).toBe("app-pascal");
    expect(pascalStatus.managedApplications[0]!.displayName).toBe("Pascal C# Process");
    expect(pascalStatus.managedApplications[0]!.components.length).toBe(1);
    expect(pascalStatus.managedApplications[0]!.components[0]!.displayName).toBe("Pascal Service Worker");
    expect(pascalStatus.managedApplications[0]!.components[0]!.isShared).toBe(true);
    expect(pascalStatus.protectedComponents.length).toBe(1);
    expect(pascalStatus.activeSessions!.length).toBe(1);
    expect(pascalStatus.activeSessions![0]!.mainPids).toEqual([4321]);
    expect(pascalStatus.recentActivity.length).toBe(1);

    // Also verify AutoOptimize PascalCase
    const pascalAutoRun = normalizeAutoOptimizeRun({
      Trigger: "Scheduled",
      Items: [
        {
          TaskId: "task-1",
          Name: "Cache Flush",
          State: "Done",
        },
      ],
    });
    expect(pascalAutoRun).not.toBeNull();
    expect(pascalAutoRun!.trigger).toBe("Scheduled");
    expect(pascalAutoRun!.items.length).toBe(1);
    expect(pascalAutoRun!.items[0]!.name).toBe("Cache Flush");
  });

  it("Scenario 15: top panel displays only Analysis, Hardware Context, Rule Governance and compact AI Engine Controls", () => {
    render(
      <TooltipProvider>
        <AiOptimizationPage />
      </TooltipProvider>,
    );

    const overview = screen.getByRole("group", { name: /AI analysis overview/i });
    expect(overview.textContent).toContain("Analysis");
    expect(overview.textContent).toContain("Hardware context");
    expect(overview.textContent).toContain("Rule governance");

    // Removed elements must not appear in the top analysis overview panel
    const qTop = within(overview);
    expect(qTop.queryByText(/Active workloads/i)).toBeNull();
    expect(qTop.queryByText(/Background apps/i)).toBeNull();
    expect(qTop.queryByText(/Auto actions/i)).toBeNull();
    expect(qTop.queryByText(/PK services monitored/i)).toBeNull();
    expect(qTop.queryByText(/Pending actions/i)).toBeNull();
    expect(qTop.queryByText(/Workload risk/i)).toBeNull();
    expect(qTop.queryByText(/Auto Optimize/i)).toBeNull();
    expect(screen.queryByText(/^Active workloads$/i)).toBeNull();
    expect(screen.queryByText(/^Auto actions$/i)).toBeNull();
    expect(screen.queryByText(/PK services monitored/i)).toBeNull();
    expect(screen.queryByText(/Pending actions/i)).toBeNull();
    expect(screen.queryByText(/Workload risk/i)).toBeNull();

    // Compact AI Engine Controls directly below
    const controls = screen.getByRole("group", { name: /AI engine controls/i });
    expect(controls.textContent).toContain("AI Workload Optimization");
    expect(controls.textContent).toContain("AI Power Plan");
    expect(controls.textContent).toContain("AI Process Killer");
    expect(controls.textContent).toContain("Automatically detect active workloads and apply supported workload-aware optimizations.");
    expect(controls.textContent).toContain("Automatically manage the appropriate Windows power plan based on workload and power policies.");
    expect(controls.textContent).toContain("Monitor and safely govern eligible third-party background processes and startup services.");
  });

  it("Scenario 16: deriveAiEngineControlState distinguishes Enabled, Disabled, Starting, Running, Unavailable without optimism", () => {
    const base = {
      backendConnected: true,
      configVerification: "verified" as const,
      savingFeature: null,
      settings: {
        aiOptimizationEnabled: true,
        aiFeatures: { workload: true, powerPlan: true, processKiller: true },
        policies: { processKillerAutoStart: true },
      },
      workload: { scanning: false, lastScanAt: null, scanError: null },
      power: { autoGovernorRunning: false, scanning: false },
      processKiller: { hasLoaded: false, status: null },
    };

    expect(deriveAiEngineControlState("workload", { ...base, backendConnected: false }).status).toBe("Unavailable");
    expect(deriveAiEngineControlState("powerPlan", { ...base, configVerification: "failed" }).status).toBe("Unavailable");
    expect(deriveAiEngineControlState("processKiller", { ...base, configVerification: "checking" }).status).toBe("Starting");
    expect(deriveAiEngineControlState("workload", { ...base, savingFeature: "workload" }).status).toBe("Starting");
    expect(
      deriveAiEngineControlState("powerPlan", {
        ...base,
        settings: { ...base.settings, aiOptimizationEnabled: false },
      }).status,
    ).toBe("Disabled");
    expect(
      deriveAiEngineControlState("workload", {
        ...base,
        settings: { ...base.settings, aiFeatures: { ...base.settings.aiFeatures, workload: false } },
      }).status,
    ).toBe("Disabled");
    expect(deriveAiEngineControlState("powerPlan", base).status).toBe("Enabled");
    expect(deriveAiEngineControlState("powerPlan", { ...base, power: { autoGovernorRunning: true, scanning: false } }).status).toBe("Running");
    expect(deriveAiEngineControlState("workload", { ...base, workload: { scanning: false, lastScanAt: 123, scanError: null } }).status).toBe("Running");
  });
});
