import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  RouterProvider,
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
} from "@tanstack/react-router";
import { applyHandshakePayload } from "@/lib/eo/connectionStore";
import { SettingsCenter } from "@/components/eo/SettingsCenter";
import { AutoOptimizePanel } from "@/components/eo/AutoOptimizePanel";
import { AutoOptimizePage } from "@/components/eo/pages/AutoOptimize";
import { AiOptimizationPage } from "@/components/eo/pages/MiscPages";
import { autoOptimize, useAutoOptimize } from "@/components/eo/autoOptimizeStore";
import { refreshSettingsFromHost, setSettings, toggleAiOptimization, toggleAutoOptimization, useSettings, useSettingsSaveStatus } from "@/components/eo/settingsStore";
import { DEFAULT_CONFIG, type AutoConfig } from "@/lib/eo/autoOptimize";
import { DEFAULT_SETTINGS, type AppSettings } from "@/lib/eo/settings";
import { TooltipProvider } from "@/components/ui/tooltip";

function renderWithRouter(ui: React.ReactElement) {
  const root = createRootRoute({ component: () => <TooltipProvider>{ui}</TooltipProvider> });
  const index = createRoute({ getParentRoute: () => root, path: "/", component: () => null });
  const page = createRoute({ getParentRoute: () => root, path: "/$page", component: () => null });
  const router = createRouter({
    routeTree: root.addChildren([index, page]),
    history: createMemoryHistory({ initialEntries: ["/"] }),
  });
  return render(<RouterProvider router={router} />);
}

function BidirectionalHarness() {
  const settings = useSettings();
  const auto = useAutoOptimize();
  const save = useSettingsSaveStatus();
  return (
    <div>
      <div data-testid="settings-auto">{String(settings.autoOptimizationEnabled)}</div>
      <div data-testid="auto-page-enabled">{String(auto.config.enabled)}</div>
      <div data-testid="auto-scheduler-active">{String(auto.schedulerActive)}</div>
      <div data-testid="auto-next-at">{auto.nextAt === null ? "null" : "scheduled"}</div>
      <div data-testid="settings-save-status">{save.status}</div>
      <div data-testid="settings-pk">{String(settings.aiFeatures.processKiller)}</div>
      <div data-testid="settings-ai-master">{String(settings.aiOptimizationEnabled)}</div>
      <SettingsCenter />
    </div>
  );
}

describe("Global Settings Ownership & End-to-End Synchronization", () => {
  const listeners = new Set<(e: { data: unknown }) => void>();
  let backendConfig: AppSettings;
  let autoState: {
    config: AutoConfig;
    schedulerActive: boolean;
    schedulerOwner: string;
    nextRunUtc: string | null;
    configVersion: number;
    isRunning: boolean;
    suspendedByClose: boolean;
    history: unknown[];
  };
  let failNextSave: string | null = null;
  let saveCallOrder: string[] = [];
  let startupExecScopes: string[] = [];
  let startupReport: {
    overallStatus: string;
    aiMasterStatus: string;
    autoMasterStatus: string;
    aiMasterEnabled: boolean;
    autoOptimizeMasterEnabled: boolean;
    engines: Record<string, { engineId: string; enabled: boolean; participated: boolean; status: string; blocked?: number; failed?: number; summary: string }>;
  };

  function emitHost(payload: unknown) {
    listeners.forEach((fn) => fn({ data: payload }));
  }

  beforeEach(() => {
    listeners.clear();
    localStorage.clear();
    failNextSave = null;
    saveCallOrder = [];
    startupExecScopes = [];
    startupReport = {
      overallStatus: "StandingBy",
      aiMasterStatus: "DISABLED",
      autoMasterStatus: "DISABLED",
      aiMasterEnabled: false,
      autoOptimizeMasterEnabled: false,
      engines: {},
    };
    backendConfig = { ...DEFAULT_SETTINGS, aiFeatures: { ...DEFAULT_SETTINGS.aiFeatures }, policies: { ...DEFAULT_SETTINGS.policies } };
    autoState = {
      config: {
        ...DEFAULT_CONFIG,
        enabled: false,
        paused: false,
        intervalMin: 30,
        tasks: [...DEFAULT_CONFIG.tasks],
        runOnWindowsStartup: false,
      },
      schedulerActive: false,
      schedulerOwner: "BiosOptimizer.Service",
      nextRunUtc: null,
      configVersion: 1,
      isRunning: false,
      suspendedByClose: false,
      history: [],
    };

    const g = globalThis as unknown as {
      window: { chrome?: { webview?: { postMessage: (d: string) => void; addEventListener: (t: string, cb: (e: { data: unknown }) => void) => void } } };
    };
    g.window.chrome = {
      webview: {
        addEventListener: (_t: string, cb: (e: { data: unknown }) => void) => {
          listeners.add(cb);
        },
        postMessage: (raw: string) => {
          const frame = JSON.parse(raw) as { id: string; action: string; payload?: Record<string, unknown> };
          queueMicrotask(() => {
            if (frame.action === "global-config:get" || frame.action === "settings:get") {
              emitHost({ id: frame.id, ok: true, result: { config: backendConfig, autoOptState: autoState } });
              return;
            }
            if (frame.action === "global-config:save" || frame.action === "settings:save") {
              if (failNextSave) {
                const err = failNextSave;
                failNextSave = null;
                emitHost({ id: frame.id, ok: false, error: err });
                return;
              }
              const patch = (frame.payload ?? {}) as Partial<AppSettings>;
              saveCallOrder.push(JSON.stringify(Object.keys(patch).sort()));
              backendConfig = {
                ...backendConfig,
                ...patch,
                policies: { ...backendConfig.policies, ...(patch.policies ?? {}) },
                aiFeatures: { ...backendConfig.aiFeatures, ...(patch.aiFeatures ?? {}) },
              };
              autoState.config.enabled = backendConfig.autoOptimizationEnabled;
              autoState.schedulerActive = backendConfig.autoOptimizationEnabled;
              autoState.nextRunUtc = backendConfig.autoOptimizationEnabled ? new Date(Date.now() + 1800_000).toISOString() : null;
              emitHost({ id: frame.id, ok: true, result: { success: true, config: backendConfig, autoOptState: autoState } });
              emitHost({ event: "global-config:changed", config: backendConfig, autoOptState: autoState });
              return;
            }
            if (frame.action === "global-config:toggle-auto-opt") {
              if (failNextSave) {
                const err = failNextSave;
                failNextSave = null;
                emitHost({ id: frame.id, ok: false, error: err });
                return;
              }
              const next = !backendConfig.autoOptimizationEnabled;
              backendConfig = { ...backendConfig, autoOptimizationEnabled: next };
              autoState.config.enabled = next;
              autoState.schedulerActive = next;
              autoState.nextRunUtc = next ? new Date(Date.now() + 1800_000).toISOString() : null;
              emitHost({ id: frame.id, ok: true, result: { autoOptimizationEnabled: next, config: backendConfig, autoOptState: autoState } });
              emitHost({ event: "global-config:changed", config: backendConfig, autoOptState: autoState });
              return;
            }
            if (frame.action === "global-config:toggle-ai") {
              const next = !backendConfig.aiOptimizationEnabled;
              backendConfig = { ...backendConfig, aiOptimizationEnabled: next, aiEnabled: next };
              emitHost({ id: frame.id, ok: true, result: { aiOptimizationEnabled: next, config: backendConfig, autoOptState: autoState } });
              emitHost({ event: "global-config:changed", config: backendConfig, autoOptState: autoState });
              return;
            }
            if (frame.action === "auto:save-config") {
              if (failNextSave) {
                const err = failNextSave;
                failNextSave = null;
                emitHost({ id: frame.id, ok: false, error: err });
                return;
              }
              const cfg = (frame.payload ?? {}) as { enabled?: boolean; intervalMin?: number; tasks?: string[] };
              const next = Boolean(cfg.enabled);
              backendConfig = { ...backendConfig, autoOptimizationEnabled: next };
              autoState = {
                ...autoState,
                config: { ...autoState.config, ...cfg, enabled: next },
                schedulerActive: next,
                nextRunUtc: next ? new Date(Date.now() + 1800_000).toISOString() : null,
              };
              emitHost({ id: frame.id, ok: true, result: autoState });
              emitHost({ event: "global-config:changed", config: backendConfig, autoOptState: autoState });
              return;
            }
            if (frame.action === "auto:get-state") {
              emitHost({ id: frame.id, ok: true, result: autoState });
              return;
            }
            if (frame.action === "auto:scan") {
              emitHost({ id: frame.id, ok: true, result: [] });
              return;
            }
            if (frame.action === "settings:startup-status") {
              emitHost({
                id: frame.id,
                ok: true,
                result: { isEnabled: backendConfig.startWithWindows, displayStatus: backendConfig.startWithWindows ? "Registered" : "Not registered", serviceInstalled: true, serviceStartMode: backendConfig.backgroundServiceEnabled ? "Automatic" : "Manual" },
              });
              return;
            }
            if (frame.action === "startup:execution-status") {
              emitHost({ id: frame.id, ok: true, result: startupReport });
              return;
            }
            if (frame.action === "startup:execute-master") {
              const p = (frame.payload ?? {}) as { scope?: string };
              const scope = p.scope ?? "all";
              startupExecScopes.push(scope);
              startupReport = {
                overallStatus: backendConfig.aiOptimizationEnabled || backendConfig.autoOptimizationEnabled ? "Succeeded" : "StandingBy",
                aiMasterStatus: backendConfig.aiOptimizationEnabled ? "ACTIVE" : "DISABLED",
                autoMasterStatus: backendConfig.autoOptimizationEnabled ? "ACTIVE" : "DISABLED",
                aiMasterEnabled: backendConfig.aiOptimizationEnabled,
                autoOptimizeMasterEnabled: backendConfig.autoOptimizationEnabled,
                engines: {
                  "AI.ProcessKiller": {
                    engineId: "AI.ProcessKiller",
                    enabled: backendConfig.aiOptimizationEnabled,
                    participated: backendConfig.aiOptimizationEnabled,
                    status: backendConfig.aiOptimizationEnabled ? "ALREADY_OPTIMIZED" : "DISABLED",
                    blocked: 7,
                    failed: 0,
                    summary: "Verified",
                  },
                  "AI.PowerPlan": {
                    engineId: "AI.PowerPlan",
                    enabled: backendConfig.aiOptimizationEnabled,
                    participated: backendConfig.aiOptimizationEnabled,
                    status: backendConfig.aiOptimizationEnabled ? "SUCCEEDED" : "DISABLED",
                    summary: "Verified",
                  },
                  "AI.Workload": {
                    engineId: "AI.Workload",
                    enabled: backendConfig.aiOptimizationEnabled,
                    participated: backendConfig.aiOptimizationEnabled,
                    status: backendConfig.aiOptimizationEnabled ? "ALREADY_OPTIMIZED" : "DISABLED",
                    summary: "Verified",
                  },
                  AutoOptimization: {
                    engineId: "AutoOptimization",
                    enabled: backendConfig.autoOptimizationEnabled,
                    participated: backendConfig.autoOptimizationEnabled,
                    status: backendConfig.autoOptimizationEnabled ? "Succeeded" : "Disabled",
                    summary: "Verified",
                  },
                },
              };
              emitHost({ id: frame.id, ok: true, result: startupReport });
              return;
            }
            if (frame.action === "ai-process-killer:get-status") {
              emitHost({
                id: frame.id,
                ok: true,
                result: {
                  isEnabled: backendConfig.aiOptimizationEnabled && backendConfig.aiFeatures.processKiller,
                  isBackgroundEngineRunning: false,
                  startupPolicyEnabled: backendConfig.policies.processKillerAutoStart,
                  masterAiEnabled: backendConfig.aiOptimizationEnabled,
                  featureEnabled: backendConfig.aiFeatures.processKiller,
                  workerState: backendConfig.aiOptimizationEnabled && backendConfig.aiFeatures.processKiller && backendConfig.policies.processKillerAutoStart
                    ? "StartupEnabled"
                    : "Disabled",
                },
              });
              return;
            }
            emitHost({ id: frame.id, ok: true, result: {} });
          });
        },
      },
    };

    applyHandshakePayload({ healthy: true, hostConnected: true, hostEngineReady: true, serviceConnected: true, backendMode: "windows-service" });
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("removes AI Optimization/Auto Optimization tabs and Run in System Tray from General, and shows the four controls in Startup", async () => {
    renderWithRouter(<BidirectionalHarness />);
    await refreshSettingsFromHost();

    // Old navigation tabs must not exist in Settings
    expect(screen.queryByRole("button", { name: /^AI Optimization\b/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /^Auto Optimization\b/i })).toBeNull();

    // General page must not contain Run in System Tray
    const generalButtons = await screen.findAllByRole("button", { name: /^General\b/i });
    fireEvent.click(generalButtons[0]!);
    await waitFor(() => {
      expect(screen.getByText("Ask before closing")).toBeTruthy();
    });
    expect(screen.queryByText("Run in System Tray")).toBeNull();

    fireEvent.click(await screen.findByRole("button", { name: /^Startup\b/i }));

    await waitFor(() => {
      expect(screen.getByRole("switch", { name: "Start with Windows" })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "Start Minimized" })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "AI Optimization" })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "Auto Optimization" })).toBeTruthy();
    });

    // Exact descriptions requested for the AI & Auto Startup controls
    expect(
      screen.getByText("Automatically execute AI Process Killer, AI Power Plan and AI Workload Optimization when Windows starts and the user signs in."),
    ).toBeTruthy();
    expect(
      screen.getByText("Automatically execute the configured Auto Optimization workflow when Windows starts and the user signs in."),
    ).toBeTruthy();

    // Exactly four switches visible in Startup; legacy service toggle removed
    const switches = screen.getAllByRole("switch");
    expect(switches.length).toBe(4);
    expect(screen.queryByText(/Start Background Service with Windows/i)).toBeNull();
    expect(screen.queryByText(/AI ENGINE STARTUP POLICIES/i)).toBeNull();

    // Start with Windows and Start Minimized update canonical backend settings (tray moves into Start Minimized)
    fireEvent.click(screen.getByRole("switch", { name: "Start with Windows" }));
    await waitFor(() => {
      expect(backendConfig.startWithWindows).toBe(true);
    });
    fireEvent.click(screen.getByRole("switch", { name: "Start Minimized" }));
    await waitFor(() => {
      expect(backendConfig.startMinimized).toBe(true);
      expect(backendConfig.runInSystemTray).toBe(true);
    });

    // Clicking AI Optimization toggles only AI master and executes scope="ai"
    const aiToggle = screen.getByRole("switch", { name: "AI Optimization" });
    const autoToggle = screen.getByRole("switch", { name: "Auto Optimization" });
    expect(aiToggle.getAttribute("aria-checked")).toBe("true");
    expect(autoToggle.getAttribute("aria-checked")).toBe("false");

    fireEvent.click(aiToggle);
    await waitFor(() => {
      expect(backendConfig.aiOptimizationEnabled).toBe(false);
      expect(backendConfig.autoOptimizationEnabled).toBe(false);
      expect(startupExecScopes).toContain("ai");
      expect(screen.getAllByText("Disabled").length).toBeGreaterThanOrEqual(2);
    });

    fireEvent.click(screen.getByRole("switch", { name: "AI Optimization" }));
    await waitFor(() => {
      expect(backendConfig.aiOptimizationEnabled).toBe(true);
      expect(backendConfig.autoOptimizationEnabled).toBe(false);
      expect(screen.getByText("Active")).toBeTruthy();
    });

    // Clicking Auto Optimization toggles only Auto master and executes scope="auto"
    fireEvent.click(screen.getByRole("switch", { name: "Auto Optimization" }));
    await waitFor(() => {
      expect(backendConfig.autoOptimizationEnabled).toBe(true);
      expect(backendConfig.aiOptimizationEnabled).toBe(true);
      expect(startupExecScopes).toContain("auto");
    });
  });

  it("synchronizes Auto Optimization bidirectionally between Settings and AutoOptimizePage", async () => {
    renderWithRouter(<BidirectionalHarness />);
    await refreshSettingsFromHost();

    await waitFor(() => {
      expect(screen.getByTestId("settings-auto").textContent).toBe("false");
      expect(screen.getByTestId("auto-page-enabled").textContent).toBe("false");
    });

    // Enable from Settings
    await act(async () => {
      await toggleAutoOptimization();
    });
    await waitFor(() => {
      expect(screen.getByTestId("settings-auto").textContent).toBe("true");
      expect(screen.getByTestId("auto-page-enabled").textContent).toBe("true");
      expect(screen.getByTestId("auto-scheduler-active").textContent).toBe("true");
      expect(screen.getByTestId("auto-next-at").textContent).toBe("scheduled");
    });

    // Disable from Settings
    await act(async () => {
      await toggleAutoOptimization();
    });
    await waitFor(() => {
      expect(screen.getByTestId("settings-auto").textContent).toBe("false");
      expect(screen.getByTestId("auto-page-enabled").textContent).toBe("false");
      expect(screen.getByTestId("auto-scheduler-active").textContent).toBe("false");
      expect(screen.getByTestId("auto-next-at").textContent).toBe("null");
    });

    // Enable from AutoOptimizePage
    await act(async () => {
      await autoOptimize.saveAndApply({ ...autoState.config, enabled: true });
    });
    await waitFor(() => {
      expect(screen.getByTestId("auto-page-enabled").textContent).toBe("true");
      expect(screen.getByTestId("settings-auto").textContent).toBe("true");
    });

    // Disable from AutoOptimizePage
    await act(async () => {
      await autoOptimize.saveAndApply({ ...autoState.config, enabled: false });
    });
    await waitFor(() => {
      expect(screen.getByTestId("auto-page-enabled").textContent).toBe("false");
      expect(screen.getByTestId("settings-auto").textContent).toBe("false");
    });
  });

  it("prevents optimistic UI mutation on failed save, preserves AI sub-toggle under master off, and serializes concurrent saves", async () => {
    renderWithRouter(<BidirectionalHarness />);
    await refreshSettingsFromHost();

    // Failed save must NOT flip confirmed state and must report error
    failNextSave = "Simulated service write failure";
    let ok = true;
    await act(async () => {
      ok = await setSettings({ detailedLogs: true });
    });
    expect(ok).toBe(false);
    expect(backendConfig.detailedLogs).toBe(false);
    expect(screen.getByTestId("settings-save-status").textContent).toBe("error");

    // Toggle AI Master off -> saved aiFeatures.processKiller stays true
    await act(async () => {
      await toggleAiOptimization();
    });
    await waitFor(() => {
      expect(screen.getByTestId("settings-ai-master").textContent).toBe("false");
      expect(screen.getByTestId("settings-pk").textContent).toBe("true");
    });

    // Concurrent setting updates serialize in FIFO order
    await act(async () => {
      await Promise.all([
        setSettings({ detailedLogs: true }),
        setSettings({ logRetentionDays: 30 }),
      ]);
    });
    expect(backendConfig.detailedLogs).toBe(true);
    expect(backendConfig.logRetentionDays).toBe(30);
  });

  it("synchronizes all three AI Engine Controls cleanly between AiOptimizationPage and canonical backend settings", async () => {
    function AiSyncHarness() {
      const settings = useSettings();
      const save = useSettingsSaveStatus();
      return (
        <div>
          <div data-testid="sync-master">{String(settings.aiOptimizationEnabled)}</div>
          <div data-testid="sync-workload">{String(settings.aiFeatures.workload)}</div>
          <div data-testid="sync-power">{String(settings.aiFeatures.powerPlan)}</div>
          <div data-testid="sync-pk">{String(settings.aiFeatures.processKiller)}</div>
          <div data-testid="sync-save">{save.status}</div>
          <AiOptimizationPage />
        </div>
      );
    }

    renderWithRouter(<AiSyncHarness />);
    await refreshSettingsFromHost();

    await waitFor(() => {
      expect(screen.getByRole("switch", { name: "AI Workload Optimization" })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "AI Power Plan" })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "AI Process Killer" })).toBeTruthy();
    });

    const aiWorkload = screen.getByRole("switch", { name: "AI Workload Optimization" }) as HTMLButtonElement;
    const aiPower = screen.getByRole("switch", { name: "AI Power Plan" }) as HTMLButtonElement;
    const aiPk = screen.getByRole("switch", { name: "AI Process Killer" }) as HTMLButtonElement;

    // 1. Toggle Workload on AI Optimization page -> persists to canonical backend & store
    fireEvent.click(aiWorkload);
    await waitFor(() => {
      expect(backendConfig.aiFeatures.workload).toBe(false);
      expect(aiWorkload.getAttribute("aria-checked")).toBe("false");
      expect(screen.getByTestId("sync-workload").textContent).toBe("false");
    });

    // 2. Toggle Power Plan -> persists cleanly without mutating others
    fireEvent.click(aiPower);
    await waitFor(() => {
      expect(backendConfig.aiFeatures.powerPlan).toBe(false);
      expect(aiPower.getAttribute("aria-checked")).toBe("false");
      expect(screen.getByTestId("sync-power").textContent).toBe("false");
    });

    // 3. Failed backend save restores/keeps last confirmed state and displays error
    failNextSave = "Simulated canonical save failure";
    fireEvent.click(aiPk);
    await waitFor(() => {
      expect(screen.getByTestId("sync-save").textContent).toBe("error");
      expect(screen.getAllByRole("alert").some((el) => el.textContent?.includes("Simulated canonical save failure"))).toBe(true);
    });
    expect(backendConfig.aiFeatures.processKiller).toBe(true);
    expect(aiPk.getAttribute("aria-checked")).toBe("true");
  });

  it("synchronizes Auto Optimize master state across Dashboard, AutoOptimizePage, and Startup Settings", async () => {
    function AutoTripleHarness() {
      const s = useSettings();
      const auto = useAutoOptimize();
      return (
        <div>
          <div data-testid="triple-settings-on">{String(s.autoOptimizationEnabled)}</div>
          <div data-testid="triple-auto-on">{String(auto.config.enabled)}</div>
          <div data-testid="triple-scheduler-active">{String(auto.schedulerActive)}</div>
          <AutoOptimizePanel />
          <AutoOptimizePage />
          <SettingsCenter />
        </div>
      );
    }

    renderWithRouter(<AutoTripleHarness />);
    await refreshSettingsFromHost();
    fireEvent.click(await screen.findByRole("button", { name: /^Startup\b/i }));

    // AI Optimization Decision Layer UI row must be removed completely
    expect(screen.queryByText(/AI Optimization Decision Layer/i)).toBeNull();

    await waitFor(() => {
      expect(screen.getByTestId("triple-settings-on").textContent).toBe("false");
      expect(screen.getByTestId("triple-auto-on").textContent).toBe("false");
      expect(screen.getByRole("button", { name: /Enable Auto Optimize/i })).toBeTruthy();
    });

    // 1. Enable from Dashboard -> AutoOptimizePage & Startup Settings update from confirmed backend
    fireEvent.click(screen.getByRole("button", { name: /Enable Auto Optimize/i }));
    await waitFor(() => {
      expect(backendConfig.autoOptimizationEnabled).toBe(true);
      expect(screen.getByTestId("triple-settings-on").textContent).toBe("true");
      expect(screen.getByTestId("triple-auto-on").textContent).toBe("true");
      expect(screen.getByRole("button", { name: /Disable Auto Optimize/i })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "Auto Optimize" }).getAttribute("aria-checked")).toBe("true");
      expect(screen.getByRole("switch", { name: "Auto Optimization" }).getAttribute("aria-checked")).toBe("true");
    });

    // 2. Disable from AutoOptimizePage master toggle -> Dashboard & Startup Settings update immediately
    fireEvent.click(screen.getByRole("switch", { name: "Auto Optimize" }));
    await waitFor(() => {
      expect(backendConfig.autoOptimizationEnabled).toBe(false);
      expect(screen.getByTestId("triple-settings-on").textContent).toBe("false");
      expect(screen.getByTestId("triple-auto-on").textContent).toBe("false");
      expect(screen.getByRole("button", { name: /Enable Auto Optimize/i })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "Auto Optimization" }).getAttribute("aria-checked")).toBe("false");
    });

    // 3. Enable from Startup Settings -> Dashboard & AutoOptimizePage update immediately
    fireEvent.click(screen.getByRole("switch", { name: "Auto Optimization" }));
    await waitFor(() => {
      expect(backendConfig.autoOptimizationEnabled).toBe(true);
      expect(screen.getByTestId("triple-settings-on").textContent).toBe("true");
      expect(screen.getByTestId("triple-auto-on").textContent).toBe("true");
      expect(screen.getByRole("button", { name: /Disable Auto Optimize/i })).toBeTruthy();
      expect(screen.getByRole("switch", { name: "Auto Optimization" }).getAttribute("aria-checked")).toBe("true");
    });

    // 4. Failed Disable from Dashboard keeps confirmed enabled state across all three pages
    failNextSave = "Simulated service disconnect";
    fireEvent.click(screen.getByRole("button", { name: /Disable Auto Optimize/i }));
    await waitFor(() => {
      expect(backendConfig.autoOptimizationEnabled).toBe(true);
      expect(screen.getByTestId("triple-settings-on").textContent).toBe("true");
      expect(screen.getByTestId("triple-auto-on").textContent).toBe("true");
    });
  }, 15000);
});
