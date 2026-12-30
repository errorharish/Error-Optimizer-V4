import { describe, it, expect } from "vitest";
import {
  initialState,
  validateOperation,
  requiresConfirmation,
  isProtected,
  canRunAuto,
  nexus,
  tools,
  removablePackages,
  demoDrives,
  demoProcesses,
  cleanupCandidates,
  workloadProfiles,
  workloadInventory,
  detectedWorkloads,
  demoFiles,
  queryFiles,
  availableFiles,
  powerPlans,
  recommendedPlan,
  activePlan,
  cleanupCategories,
  categorySize,
  intervalText,
  scanSchedule,
  driveStats,
  recoverableGb,
  combinedDriveStats,
  createHealthReport,
  createTelemetry,
  advanceTelemetry,
} from "@/lib/demo";
import type { Operation } from "@/lib/demo";
const operation: Operation = {
  id: "test",
  name: "Test",
  group: "Demo",
  risk: "Low",
  description: "Demo test",
};
describe("Demo safety policy", () => {
  it("requires confirmations for medium and high risk", () => {
    expect(requiresConfirmation("Medium")).toBe(true);
    expect(requiresConfirmation("High")).toBe(true);
    expect(requiresConfirmation("Low")).toBe(false);
  });
  it("blocks ineligible operations", () =>
    expect(validateOperation({ ...operation, eligible: false }, initialState)).toContain(
      "not eligible",
    ));
  it("requires connected devices", () =>
    expect(validateOperation({ ...operation, dependencies: ["device"] }, initialState)).toContain(
      "Connect",
    ));
  it("allows device operations after demo connection", () =>
    expect(
      validateOperation(
        { ...operation, dependencies: ["device"] },
        { ...initialState, settings: { ...initialState.settings, deviceConnected: true } },
      ),
    ).toBeNull());
  it("locks advanced uninstalls in safe mode", () =>
    expect(validateOperation({ ...operation, id: "bulk-uninstall" }, initialState)).toContain(
      "locked",
    ));
  it("unlocks advanced uninstalls only with permission and safe mode disabled", () =>
    expect(
      validateOperation(
        { ...operation, id: "bulk-uninstall" },
        {
          ...initialState,
          settings: {
            ...initialState.settings,
            "Emulator Debloater Safe Mode Only": false,
            "Allow Emulator Advanced Uninstall": true,
          },
        },
      ),
    ).toBeNull());
  it("protects essential startup and system components", () => {
    for (const p of [
      "Windows Security",
      "Realtek Audio Service",
      "System",
      "svchost.exe",
      "MsMpEng.exe",
      "NVIDIA Container",
      "Windows Driver Foundation",
    ])
      expect(isProtected(p)).toBe(true);
    expect(isProtected("Steam")).toBe(false);
  });
});
describe("Recurring optimization eligibility", () => {
  const enabled = { ...initialState, auto: { ...initialState.auto, enabled: true } };
  it("runs only while enabled", () => {
    expect(canRunAuto(initialState, false)).toBe(false);
    expect(canRunAuto(enabled, false)).toBe(true);
  });
  it("pauses scheduling", () =>
    expect(canRunAuto({ ...enabled, auto: { ...enabled.auto, paused: true } }, false)).toBe(false));
  it("prevents duplicate execution", () => expect(canRunAuto(enabled, true)).toBe(false));
  it("requires at least one task", () =>
    expect(canRunAuto({ ...enabled, auto: { ...enabled.auto, tasks: [] } }, false)).toBe(false));
});
describe("Exact requested catalog", () => {
  it("includes 14 NEXUS modules and classifies disabling protections high risk", () => {
    expect(nexus).toHaveLength(14);
    expect(nexus.find((n) => n.name === "Permanent Windows Security Disable")?.risk).toBe("High");
    expect(nexus.find((n) => n.name === "Permanent Windows Update Disable")?.risk).toBe("High");
  });
  it("includes 18 tools across the exact eight groups", () => {
    expect(tools).toHaveLength(18);
    expect(new Set(tools.map((t) => t.group)).size).toBe(8);
    expect(tools.map((tool) => tool.name)).toEqual(
      expect.arrayContaining([
        "Temporary File Cleanup",
        "Cache Cleanup",
        "Rebuild Icon Cache",
        "Rebuild Thumbnail Cache",
      ]),
    );
  });
});
describe("Bulk emulator actions", () => {
  it("never target protected system packages", () => {
    const targets = removablePackages({});
    expect(targets.length).toBeGreaterThan(0);
    expect(targets).not.toContain("com.android.systemui");
    expect(targets).not.toContain("com.android.providers.media");
  });
});
describe("Protected applications", () => {
  it("can never be uninstalled, even alongside user applications", () => {
    const uninstall = { ...operation, id: "app-uninstall", targets: ["Steam", "NVIDIA Driver"] };
    expect(validateOperation(uninstall, initialState)).toContain("Protected");
    expect(validateOperation({ ...uninstall, targets: ["Steam"] }, initialState)).toBeNull();
  });
});
describe("FPS boost target", () => {
  const boost = { ...operation, id: "fps-boost", targets: ["MSI App Player 5"] };
  const linked = {
    ...initialState,
    settings: { ...initialState.settings, deviceConnected: true },
    connectedEmulator: "MSI App Player 5",
  };
  it("requires an emulator selection", () =>
    expect(validateOperation({ ...boost, targets: [] }, linked)).toContain("Select an emulator"));
  it("runs only on the connected emulator", () => {
    expect(validateOperation(boost, linked)).toBeNull();
    expect(validateOperation(boost, initialState)).toContain("not connected");
    expect(validateOperation({ ...boost, targets: ["BlueStacks 5"] }, linked)).toContain(
      "not connected",
    );
  });
});
describe("Drive figures", () => {
  it("stay consistent for every drive, before and after cleanup", () => {
    for (const drive of demoDrives) {
      for (const cleaned of [[], ["Temporary files", "Recycle bin"]]) {
        const { used, free, percent } = driveStats(drive, cleaned);
        expect(used + free).toBeCloseTo(drive.totalGb);
        expect(drive.usedGb - used).toBeCloseTo(recoverableGb(drive, cleaned, []));
        expect(percent).toBe(Math.round((used / drive.totalGb) * 100));
      }
    }
  });
  it("never counts an already cleaned category twice", () =>
    expect(recoverableGb(demoDrives[0]!, ["Temporary files"], ["Temporary files"])).toBe(0));
});
describe("Multiple selected drives", () => {
  const [c, d] = [demoDrives[0]!, demoDrives[1]!];
  it("adds capacity, used and free, and takes usage from the sums", () =>
    expect(combinedDriveStats([c, d], {})).toEqual({
      total: 2000,
      used: 1240,
      free: 760,
      percent: 62,
    }));
  it("shows zeros, never NaN, for no drives or invalid figures", () => {
    const empty = { total: 0, used: 0, free: 0, percent: 0 };
    expect(combinedDriveStats([], {})).toEqual(empty);
    expect(combinedDriveStats([{ ...c, totalGb: NaN, usedGb: NaN }], {})).toEqual(empty);
  });
  it("cleans categories without depending on a drive selection", () => {
    const clean = { ...operation, id: "storage-clean" };
    expect(validateOperation({ ...clean, targets: [] }, initialState)).toContain("Select");
    expect(validateOperation({ ...clean, targets: ["C:"] }, initialState)).toContain("available");
    expect(
      validateOperation({ ...clean, targets: ["Temporary files", "Recycle bin"] }, initialState),
    ).toBeNull();
  });
});

const explorer = { drive: "", category: "", search: "", sort: "name", descending: false } as const;
const names = (query: Partial<Parameters<typeof queryFiles>[1]>) =>
  queryFiles(demoFiles, { ...explorer, ...query });
describe("File explorer filters", () => {
  it("shows only executables on D:", () => {
    const found = names({ drive: "D:", category: "executable" });
    expect(found.length).toBeGreaterThan(0);
    expect(found.every((f) => f.drive === "D:" && f.extension === "exe")).toBe(true);
  });
  it("shows DLL files from every drive for All Drives", () => {
    const found = names({ category: "library" });
    expect(found).toHaveLength(demoFiles.filter((f) => f.extension === "dll").length);
    expect(new Set(found.map((f) => f.drive)).size).toBeGreaterThan(1);
  });
  it("combines the drive with the search", () => {
    const found = names({ drive: "E:", search: "SETUP" });
    expect(found.map((f) => f.name)).toEqual(["game-setup.exe", "setup-redist.zip"]);
  });
  it("sorts by real size and date in both directions", () => {
    const bySize = names({ sort: "size", descending: true }).map((f) => f.sizeMb);
    expect(bySize).toEqual([...bySize].sort((a, b) => b - a));
    const byDate = names({ sort: "modified" }).map((f) => f.modified);
    expect(byDate).toEqual([...byDate].sort());
  });
  it("gives every file a unique ID", () =>
    expect(new Set(demoFiles.map((f) => f.id)).size).toBe(demoFiles.length));
});
describe("Simulated file deletion", () => {
  const remove = (targets: string[]) => ({ ...operation, id: "file-delete", targets });
  const free = demoFiles.find((f) => !f.inUse)!;
  const locked = demoFiles.find((f) => f.inUse)!;
  it("needs at least one selected file", () =>
    expect(validateOperation(remove([]), initialState)).toContain("Select"));
  it("fails when every selected file is in use, and proceeds when one can be deleted", () => {
    expect(validateOperation(remove([locked.id]), initialState)).toContain("in use");
    expect(validateOperation(remove([locked.id, free.id]), initialState)).toBeNull();
  });
  it("cannot delete a file twice", () => {
    const state = { ...initialState, deletedFiles: [free.id] };
    expect(validateOperation(remove([free.id]), state)).toContain("no longer exist");
    expect(availableFiles(state.deletedFiles).map((f) => f.id)).not.toContain(free.id);
  });
});
describe("Power plans", () => {
  it("offers exactly the four reference plans", () =>
    expect(powerPlans.map((p) => p.name)).toEqual([
      "Balanced",
      "Ultimate Performance",
      "Error Optimizer AI — Battery Efficiency",
      "ERROR AI MAX PERFORMANCE",
    ]));
  it("recommends the maximum performance plan", () =>
    expect(recommendedPlan.name).toBe("ERROR AI MAX PERFORMANCE"));
  it("reads back the active plan and falls back to the standard one", () => {
    expect(activePlan(initialState).name).toBe("Balanced");
    expect(activePlan({ ...initialState, power: "ERROR AI MAX PERFORMANCE" }).name).toBe(
      "ERROR AI MAX PERFORMANCE",
    );
  });
  it("creates a demo plan only under a new name", () => {
    const create = (name: string) => ({ ...operation, id: "create-plan", targets: [name] });
    expect(validateOperation(create(""), initialState)).toContain("plan name");
    expect(validateOperation(create("Balanced"), initialState)).toContain("already exists");
    expect(validateOperation(create("My demo plan"), initialState)).toBeNull();
  });
});

describe("Storage cleanup categories", () => {
  it("offers exactly the five required categories", () =>
    expect(cleanupCategories).toEqual([
      "Temporary files",
      "Application cache",
      "Recycle bin",
      "Windows update cache",
      "Setup cache",
    ]));
  it("gives every category a simulated size", () => {
    for (const name of cleanupCategories) expect(categorySize(name)).toBeGreaterThan(0);
    expect(categorySize("Shader cache")).toBe(0);
  });
});

describe("Process monitoring schedule", () => {
  it("reads the configured interval in minutes", () => {
    expect(intervalText(60)).toBe("1 minute");
    expect(intervalText(300)).toBe("5 minutes");
  });
  it("falls back to one minute for an unsupported saved interval", () =>
    expect(scanSchedule({ ...initialState, scanInterval: 7 }).interval).toBe(60));
});

describe("Process cleanup safety", () => {
  const protectedNames = [
    "System",
    "svchost.exe",
    "MsMpEng.exe",
    "NVIDIA Container",
    "Windows Driver Foundation",
  ];
  it("never makes Windows, security or driver processes eligible", () => {
    for (const monitorMode of ["standard", "conservative"] as const) {
      const found = cleanupCandidates({ ...initialState, monitorMode });
      expect(found.length).toBeGreaterThan(0);
      for (const name of protectedNames) expect(found).not.toContain(name);
    }
  });
  it("excludes kept-running, unmonitored and already closed apps", () => {
    const found = cleanupCandidates({
      ...initialState,
      settings: { ...initialState.settings, "protected:Discord Updater": true },
      unmonitoredApps: ["Adobe Updater"],
      closedProcesses: ["Google Chrome"],
    });
    expect(found).toEqual(["Steam WebHelper"]);
  });
  it("closes only updaters and helpers in conservative mode", () => {
    const helpers = demoProcesses.filter((p) => p.helper).map((p) => p.name);
    expect(cleanupCandidates({ ...initialState, monitorMode: "conservative" })).toEqual(helpers);
  });
  it("closes nothing if a chosen app became protected during the run", () => {
    const op = { ...operation, id: "process-clean", targets: ["Discord Updater"] };
    expect(validateOperation(op, initialState)).toBeNull();
    const kept = { ...initialState, settings: { "protected:Discord Updater": true } };
    expect(validateOperation(op, kept)).toContain("Nothing was closed");
  });
});
describe("Workload filter", () => {
  const auto = { ...initialState, settings: { ...initialState.settings, workloadAuto: true } };
  const withAiApp = {
    ...initialState,
    customApps: [{ name: "Local Model Runner", profile: "ai" as const, custom: true }],
  };
  it("shows every profile under All Profiles", () => {
    const found = new Set(workloadInventory(withAiApp).map((a) => a.profile));
    expect([...found].sort()).toEqual(workloadProfiles.map((p) => p.id).sort());
  });
  it("narrows to the chosen profile", () => {
    for (const { id } of workloadProfiles) {
      const found = workloadInventory({ ...withAiApp, workloadProfile: id });
      expect(found.length).toBeGreaterThan(0);
      expect(found.every((a) => a.profile === id)).toBe(true);
    }
  });
  it("detects a running app only when auto detection is on or a scan has seen it", () => {
    const off = { ...initialState, settings: { ...initialState.settings, workloadAuto: false } };
    const running = { ...off, runningApps: ["Steam"] };
    expect(detectedWorkloads(running)).toEqual([]);
    expect(detectedWorkloads({ ...running, scannedApps: ["Steam"] }).map((a) => a.name)).toEqual([
      "Steam",
    ]);
    expect(
      detectedWorkloads({ ...running, settings: { ...running.settings, workloadAuto: true } }).map(
        (a) => a.name,
      ),
    ).toEqual(["Steam"]);
  });
  it("cannot optimize without a running workload", () =>
    expect(
      validateOperation({ ...operation, id: "workload-optimize", targets: [] }, auto),
    ).toContain("No running workload"));
});

describe("System health scores", () => {
  it("derives the overall score from five varied, bounded categories", () => {
    const report = createHealthReport(0);
    expect(report.categories).toHaveLength(5);
    expect(new Set(report.categories.map((category) => category.score)).size).toBeGreaterThan(1);
    expect(
      report.categories.every((category) => category.score >= 68 && category.score <= 99),
    ).toBe(true);
    expect(report.overall).toBe(
      Math.round(
        report.categories.reduce((total, category) => total + category.score, 0) /
          report.categories.length,
      ),
    );
  });
  it("creates a new simulated report for a later scan", () => {
    expect(createHealthReport(1)).not.toEqual(createHealthReport(0));
  });
});
describe("Shared telemetry samples", () => {
  it("keeps each current value equal to the latest graph point", () => {
    const next = advanceTelemetry(createTelemetry());
    for (const series of Object.values(next)) {
      expect(series.history).toHaveLength(24);
      expect(series.history[series.history.length - 1]).toBe(series.value);
    }
  });
});
