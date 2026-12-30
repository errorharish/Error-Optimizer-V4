import { useState } from "react";
import { act, fireEvent, render, screen, cleanup } from "@testing-library/react";
import { afterEach, beforeEach, describe, it, expect, onTestFinished, vi } from "vitest";
import { DemoProvider, useDemo, RunButton, isOptimization } from "@/components/optimizer/engine";
import { nexus } from "@/lib/demo";
import { Startup, Telemetry } from "@/components/optimizer/workspaces";
import { AutoConfigDialog } from "@/components/optimizer/auto-config";
import { Backup, Settings } from "@/components/optimizer/advanced";
import { useProcessMonitor } from "@/components/optimizer/process-monitor";
import { Workload } from "@/components/optimizer/workload";
import { chartDomain, smoothPath } from "@/components/optimizer/shared";
function Harness() {
  const { state, update, run, jobs } = useDemo();
  return (
    <>
      <button
        onClick={() =>
          run({
            id: "auto-run",
            name: "Manual optimization",
            risk: "Low",
            group: "Demo",
            description: "Test",
          })
        }
      >
        Manual
      </button>
      <button
        onClick={() =>
          update((s) => ({ ...s, auto: { ...s.auto, enabled: true, interval: 10, paused: false } }))
        }
      >
        Enable
      </button>
      <button onClick={() => update((s) => ({ ...s, auto: { ...s.auto, paused: true } }))}>
        Pause
      </button>
      <button onClick={() => update((s) => ({ ...s, auto: { ...s.auto, enabled: false } }))}>
        Disable
      </button>
      <button
        onClick={() =>
          run({
            id: "risk",
            name: "Risk operation",
            risk: "Medium",
            group: "Demo",
            description: "Test",
          })
        }
      >
        Risk
      </button>
      <output data-testid="count">{state.activity.length}</output>
      <output data-testid="status">{jobs["auto-run"]?.status ?? "idle"}</output>
    </>
  );
}
beforeEach(() => {
  localStorage.clear();
  vi.useFakeTimers();
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.useRealTimers();
});
async function tick(ms: number) {
  await act(async () => {
    vi.advanceTimersByTime(ms);
  });
}
describe("Execution lifecycle", () => {
  it("changes startup state with its toggle and keeps essentials protected", () => {
    render(
      <DemoProvider>
        <Startup />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByRole("switch", { name: "Disable Discord" }));
    expect(screen.getByRole("switch", { name: "Enable Discord" })).toHaveAttribute(
      "aria-checked",
      "false",
    );
    expect(screen.getByRole("switch", { name: "Disable Windows Security" })).toBeDisabled();
    expect(screen.getByRole("switch", { name: "Disable Windows Security" })).toHaveAttribute(
      "aria-checked",
      "true",
    );
  });
  it("starts a new run with one click after completion", async () => {
    const done = vi.fn();
    render(
      <DemoProvider>
        <RunButton
          op={{
            id: "repeat",
            name: "Repeatable optimization",
            risk: "Low",
            group: "Demo",
            description: "Test",
          }}
          optimization
          done={done}
        />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByRole("button", { name: /Optimize/ }));
    expect(screen.getByRole("button")).toBeDisabled();
    await tick(1800);
    expect(done).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("status").textContent).toContain("PC unchanged");
    fireEvent.click(screen.getByRole("button"));
    await tick(1800);
    expect(done).toHaveBeenCalledTimes(2);
  });
  it("allows another one-click attempt after an inline validation failure", async () => {
    render(
      <DemoProvider>
        <RunButton
          op={{
            id: "blocked",
            name: "Blocked optimization",
            risk: "Low",
            group: "Demo",
            description: "Test",
            eligible: false,
          }}
          optimization
        />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByRole("button", { name: /Optimize/ }));
    expect(screen.getByRole("status").textContent).toContain("not eligible");
    expect(screen.getByRole("button")).not.toBeDisabled();
  });
  it("allows manual runs when recurring scheduling is disabled", async () => {
    render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Manual"));
    await tick(1800);
    expect(screen.getByTestId("status").textContent).toBe("completed");
    expect(screen.getByTestId("count").textContent).toBe("1");
  });
  it("ignores duplicate manual execution while busy", async () => {
    render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Manual"));
    fireEvent.click(screen.getByText("Manual"));
    await tick(1800);
    expect(screen.getByTestId("count").textContent).toBe("1");
  });
  it("cancels an active scheduled run when paused", async () => {
    render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Enable"));
    await tick(10000);
    expect(screen.getByTestId("status").textContent).toBe("running");
    fireEvent.click(screen.getByText("Pause"));
    await tick(2000);
    expect(screen.getByTestId("status").textContent).toBe("idle");
    expect(screen.getByTestId("count").textContent).toBe("0");
  });
  it("stops recurring scheduling when disabled", async () => {
    render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Enable"));
    fireEvent.click(screen.getByText("Disable"));
    await tick(20000);
    expect(screen.getByTestId("count").textContent).toBe("0");
  });
  it("cancel never executes a medium risk operation", async () => {
    render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Risk"));
    fireEvent.click(screen.getByText("Cancel"));
    await tick(2000);
    expect(screen.getByTestId("count").textContent).toBe("0");
  });
  it("clears active timers on unmount", () => {
    const interval = vi.spyOn(globalThis, "setInterval");
    const clear = vi.spyOn(globalThis, "clearInterval");
    const view = render(
      <DemoProvider>
        <Harness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByText("Manual"));
    const operationTimer = interval.mock.results.at(-1)?.value;
    expect(operationTimer).toBeDefined();
    view.unmount();
    expect(clear).toHaveBeenCalledWith(operationTimer);
    interval.mockRestore();
    clear.mockRestore();
  });
});

function ConfigHarness() {
  const { state } = useDemo();
  return (
    <>
      <AutoConfigDialog open onOpenChange={() => {}} returnFocus={() => {}} />
      <output data-testid="auto">{`${state.auto.interval}|${state.auto.tasks.length}`}</output>
    </>
  );
}
describe("Auto Optimization settings", () => {
  const render_ = () =>
    render(
      <DemoProvider>
        <ConfigHarness />
      </DemoProvider>,
    );
  const edit = () => {
    fireEvent.click(screen.getByRole("radio", { name: "Every 5 minutes" }));
    fireEvent.click(screen.getByRole("checkbox", { name: "Cache Cleanup" }));
  };
  it("changes nothing until saved, and Cancel discards the edits", () => {
    render_();
    edit();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.getByTestId("auto").textContent).toBe("60|3");
  });
  it("stays open and unsaved when the backup switch is flipped", () => {
    render_();
    fireEvent.click(screen.getByRole("radio", { name: "Every 5 minutes" }));
    fireEvent.click(screen.getByRole("switch", { name: "Automation backup" }));
    expect(screen.getByRole("switch", { name: "Automation backup" })).toHaveAttribute(
      "aria-checked",
      "false",
    );
    expect(screen.getByTestId("auto").textContent).toBe("60|3");
  });
  it("applies the edits on Save", () => {
    render_();
    edit();
    fireEvent.click(screen.getByRole("button", { name: "Save changes" }));
    expect(screen.getByTestId("auto").textContent).toBe("300|2");
  });
});

/** Delays of the scan timers (10 seconds or longer) that are still running. */
function trackScanTimers() {
  const set = vi.spyOn(globalThis, "setInterval");
  const clear = vi.spyOn(globalThis, "clearInterval");
  return () =>
    set.mock.calls.flatMap(([, ms], i) => {
      const id = set.mock.results[i]?.value;
      return (ms ?? 0) >= 10000 && !clear.mock.calls.some(([c]) => c === id) ? [ms] : [];
    });
}
function MonitorHarness() {
  const { state, update, run } = useDemo();
  const monitor = useProcessMonitor();
  const save = (enabled: boolean, scanInterval: number) =>
    update((s) => ({
      ...s,
      scanInterval,
      settings: { ...s.settings, aiProcessEngine: enabled },
    }));
  return (
    <>
      <button onClick={() => save(true, 60)}>On 60</button>
      <button onClick={() => save(true, 300)}>On 300</button>
      <button onClick={() => save(false, 60)}>Off</button>
      <button
        onClick={() =>
          run(
            { id: "process-scan", name: "Scan", risk: "Low", group: "Demo", description: "Test" },
            monitor.markScanned,
          )
        }
      >
        Scan now
      </button>
      <output data-testid="last">{state.lastProcessScan}</output>
    </>
  );
}
describe("Process monitoring schedule", () => {
  const last = () => screen.getByTestId("last").textContent;
  const click = (name: string) => fireEvent.click(screen.getByRole("button", { name }));
  const start = () =>
    render(
      <DemoProvider>
        <MonitorHarness />
      </DemoProvider>,
    );
  it("does not schedule when off, and manual scan still works", async () => {
    start();
    click("Off");
    await tick(600000);
    expect(last()).toBe("");
    click("Scan now");
    await tick(1800);
    expect(last()).not.toBe("");
  });
  it("keeps exactly one fixed 60s timer, ignores legacy interval changes, and removes it when off", async () => {
    const active = trackScanTimers();
    start();
    click("On 60");
    expect(active()).toEqual([60000]);
    await tick(20000);
    click("On 300");
    expect(active()).toEqual([60000]);
    await tick(39000);
    expect(last()).toBe("");
    await tick(1000);
    expect(last()).not.toBe("");
    click("Off");
    expect(active()).toEqual([]);
  });
  it("skips a scheduled scan while a manual scan is running", async () => {
    start();
    click("On 60");
    await tick(59000);
    click("Scan now");
    await tick(1000);
    expect(last()).toBe("");
  });
  it("removes its timer when the page closes", () => {
    const active = trackScanTimers();
    const view = start();
    click("On 60");
    view.unmount();
    expect(active()).toEqual([]);
  });
});

/** Opens a project Choice dropdown and picks an option, as a keyboard user would. */
const pick = (label: string, option: string) => {
  fireEvent.keyDown(screen.getByRole("combobox", { name: label }), { key: "Enter" });
  fireEvent.click(screen.getByRole("option", { name: option }));
};

function AddAppHarness() {
  const { state } = useDemo();
  return (
    <>
      <Workload />
      <output data-testid="custom">
        {state.customApps.map((a) => `${a.name}:${a.profile}`).join(",")}
      </output>
    </>
  );
}
describe("Add custom application", () => {
  const custom = () => screen.getByTestId("custom").textContent;
  const open = () => {
    render(
      <DemoProvider>
        <AddAppHarness />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByRole("button", { name: "Add custom app" }));
  };
  const chooseFile = (name = "Kdenlive.exe") => {
    const file = new File(["demo"], name, { type: "application/x-msdownload" });
    fireEvent.change(screen.getByLabelText("Application File"), { target: { files: [file] } });
  };
  const add = () => fireEvent.click(screen.getByRole("button", { name: "Add Application" }));
  it("requires an application file", () => {
    open();
    add();
    expect(screen.getByText("Select an application file before adding.")).toBeInTheDocument();
    expect(custom()).toBe("");
  });
  it("requires an application name", () => {
    open();
    chooseFile();
    fireEvent.change(screen.getByLabelText("Application Name"), { target: { value: "" } });
    add();
    expect(screen.getByRole("alert")).toHaveTextContent("Application name is required.");
    expect(custom()).toBe("");
  });
  it("shows the selected file and adds the app under the chosen category", () => {
    open();
    chooseFile();
    expect(screen.getByTestId("selected-file-details")).toHaveTextContent("Kdenlive.exe");
    pick("Workload Category", "Creative");
    add();
    expect(custom()).toBe("Kdenlive:creative");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
  it("rejects a duplicate name", () => {
    open();
    chooseFile();
    add();
    fireEvent.click(screen.getByRole("button", { name: "Add custom app" }));
    chooseFile();
    add();
    expect(screen.getByRole("alert")).toHaveTextContent("already in the inventory");
    expect(custom()).toBe("Kdenlive:gaming");
  });
  it("adds nothing on Cancel", () => {
    open();
    chooseFile();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(custom()).toBe("");
  });
  it("adds and filters an AI Workload application", () => {
    open();
    chooseFile("LocalModel.exe");
    pick("Workload Category", "AI Workload");
    add();
    expect(custom()).toBe("LocalModel:ai");
    fireEvent.click(screen.getByRole("button", { name: "AI Workload" }));
    expect(screen.getByText("LocalModel")).toBeInTheDocument();
  });
  it("shows only the running workloads and inventory panels", () => {
    render(
      <DemoProvider>
        <AddAppHarness />
      </DemoProvider>,
    );
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual([
      "Currently running workflows",
      "Installed workload inventory",
    ]);
    expect(screen.queryByText("AI Workload Optimization")).not.toBeInTheDocument();
    expect(screen.queryByRole("switch")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Optimize" })).not.toBeInTheDocument();
  });
});

describe("Chart scale", () => {
  it("keeps every sample inside a scale that stays within the metric's limits", () => {
    const [lo, hi] = chartDomain([22, 24, 31], 0, 100);
    expect(lo).toBeLessThanOrEqual(22);
    expect(hi).toBeGreaterThanOrEqual(31);
    expect(chartDomain([1, 2], 0, 100)[0]).toBe(0);
    expect(chartDomain([97, 99], 0, 100)[1]).toBe(100);
  });
  it("draws a curve that passes through the first and last sample", () => {
    const path = smoothPath([0, 10, 20], [5, 9, 2]);
    expect(path.startsWith("M 0 5")).toBe(true);
    expect(path.endsWith("20 2")).toBe(true);
  });
});

describe("System telemetry and health", () => {
  it("shows percentage health scores and updates after the simulated scan", async () => {
    render(
      <DemoProvider>
        <Telemetry />
      </DemoProvider>,
    );
    expect(screen.getByTestId("overall-health-score")).toHaveTextContent("%");
    expect(screen.queryByText("✓ Passed")).not.toBeInTheDocument();
    expect(screen.getAllByRole("progressbar")).toHaveLength(5);
    fireEvent.click(screen.getByRole("button", { name: /Run System Health Check/ }));
    expect(screen.getByTestId("health-scan-progress")).toBeInTheDocument();
    await tick(1800);
    expect(screen.getByTestId("health-report")).toHaveAttribute("data-revision", "1");
    expect(screen.queryByTestId("health-scan-progress")).not.toBeInTheDocument();
  });
  it("advances shared graph values and pauses them with one control", async () => {
    // A fixed step: a random one can round to the same reading and look frozen.
    const random = vi.spyOn(Math, "random").mockReturnValue(0.9);
    onTestFinished(() => random.mockRestore());
    render(
      <DemoProvider>
        <Telemetry />
      </DemoProvider>,
    );
    const value = screen.getByTestId("telemetry-cpu-value");
    const chart = screen.getByTestId("telemetry-cpu-chart");
    const before = chart.getAttribute("data-latest");
    await tick(1200);
    expect(chart.getAttribute("data-latest")).not.toBe(before);
    expect(value).toHaveTextContent(`${Number(chart.getAttribute("data-latest")).toFixed(0)}%`);
    fireEvent.click(screen.getByRole("button", { name: "Pause live graphs" }));
    const paused = chart.getAttribute("data-latest");
    await tick(2400);
    expect(chart.getAttribute("data-latest")).toBe(paused);
  });
});

describe("Requested backup and license controls", () => {
  it("renders Restore All Backups without Create Backup", () => {
    render(
      <DemoProvider>
        <Backup />
      </DemoProvider>,
    );
    expect(screen.queryByRole("button", { name: "Create Backup" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Restore All Backups" })).toBeInTheDocument();
  });

  it("runs the licence update check only as a labelled demo operation", async () => {
    render(
      <DemoProvider>
        <Settings />
      </DemoProvider>,
    );
    fireEvent.click(screen.getByRole("button", { name: "Check for Updates" }));
    await tick(1800);
    expect(
      screen.getByText("Demo update check completed. No update service is connected."),
    ).toBeInTheDocument();
  });
});

describe("Button-specific interaction rules", () => {
  it("keeps optimization progress inside its own button without starting other operations", async () => {
    const { container } = render(
      <DemoProvider>
        <RunButton
          optimization
          label="First optimize"
          op={{
            id: "first",
            name: "First optimization",
            description: "Demo",
            risk: "Low",
            group: "Demo",
          }}
        />
        <RunButton
          optimization
          label="Second optimize"
          op={{
            id: "second",
            name: "Second optimization",
            description: "Demo",
            risk: "Low",
            group: "Demo",
          }}
        />
      </DemoProvider>,
    );
    const first = screen.getByRole("button", { name: /First optimize/ });
    const second = screen.getByRole("button", { name: /Second optimize/ });
    fireEvent.click(first);
    await tick(350);
    expect(first).toHaveAttribute("aria-busy", "true");
    expect(first).toHaveTextContent("Demo optimizing…");
    expect(first).not.toHaveTextContent("%");
    expect(second).toHaveAttribute("aria-busy", "false");
    expect(second).toBeEnabled();
    expect(
      container.querySelector(".operation-percent, .operation-fill, .operation-bar"),
    ).toBeNull();
    fireEvent.click(second);
    await tick(1400);
    expect(first).toHaveAttribute("data-state", "completed");
    expect(second).toHaveAttribute("data-state", "running");
    await tick(350);
    expect(second).toHaveAttribute("data-state", "completed");
  });

  it.each([
    ["Check for Updates", "Checking updates…", "Demo check done"],
    ["Refresh telemetry", "Refreshing…", "Demo refreshed"],
    ["Restore All Backups", "Demo restoring…", "Demo restored"],
    ["Restore Backup", "Demo restoring…", "Demo restored"],
    ["Hardware scan", "Demo scanning…", "Demo scan done"],
    ["Rebuild Icon Cache", "Demo cleaning…", "Demo cleanup done"],
    ["Restore Before Hardware scan", "Demo restoring…", "Demo restored"],
    ["Activate Clean Scan plan", "Demo activating…", "Demo activated"],
    ["Create power plan", "Demo creating…", "Demo plan created"],
    ["Schedule RAM demo restart", "Demo scheduling…", "Demo scheduled"],
    ["Memory Diagnostics Scheduler", "Demo scheduling…", "Demo scheduled"],
  ])(
    "gives %s its own feedback without optimization progress",
    async (name, running, completed) => {
      const { container } = render(
        <DemoProvider>
          <RunButton
            label={name}
            op={{ id: "action", name, description: "Demo", risk: "Low", group: "Demo" }}
          />
        </DemoProvider>,
      );
      const button = screen.getByRole("button", { name });
      fireEvent.click(button);
      await tick(350);
      expect(button).toHaveTextContent(running);
      expect(button).toBeDisabled();
      expect(
        container.querySelector(".operation-fill, .operation-bar, .operation-percent"),
      ).toBeNull();
      expect(button).not.toHaveTextContent("%");
      await tick(1400);
      expect(button).toHaveTextContent(completed);
      expect(button).toBeEnabled();
    },
  );

  it("uses optimization progress only for the NEXUS modules that optimize", () => {
    expect(nexus.filter((op) => !isOptimization(op)).map((op) => op.name)).toEqual([
      "BIOS Safe",
      "Debloat",
      "Memory Cleanup",
      "Temporary File Cleanup",
      "Cache Cleanup",
      "Permanent Windows Update Disable",
      "Permanent Windows Security Disable",
    ]);
  });
});
