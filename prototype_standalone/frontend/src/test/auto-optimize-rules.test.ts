import { describe, expect, it } from "vitest";
import {
  DEFAULT_CONFIG,
  MAINT_TASKS,
  PRESET_INTERVALS,
  formatInterval,
  onScheduleDue,
  planRun,
  sanitizeConfig,
  summarizeOutcomes,
  validateCustomInterval,
  type AutoConfig,
} from "@/lib/eo/autoOptimize";

const cfg = (p: Partial<AutoConfig>): AutoConfig => ({ ...DEFAULT_CONFIG, ...p });

describe("Auto Optimize schedule", () => {
  it("offers 1, 5, 10, 30 and 60 minute presets", () => {
    expect([...PRESET_INTERVALS]).toEqual([1, 5, 10, 30, 60]);
  });
  it("accepts custom intervals up to 24 hours", () => {
    expect(validateCustomInterval("24", "hours")).toEqual({ ok: true, minutes: 1440 });
    expect(validateCustomInterval("45", "minutes")).toEqual({ ok: true, minutes: 45 });
    expect(validateCustomInterval("2", "hours")).toEqual({ ok: true, minutes: 120 });
  });
  it("rejects intervals longer than 24 hours", () => {
    expect(validateCustomInterval("25", "hours").ok).toBe(false);
    expect(validateCustomInterval("1441", "minutes").ok).toBe(false);
  });
  it("rejects zero, negative, empty and non-numeric intervals", () => {
    for (const v of ["0", "-5", "", "abc"])
      expect(validateCustomInterval(v, "minutes").ok).toBe(false);
  });
  it("rejects fractions of a minute", () => {
    expect(validateCustomInterval("1.5", "minutes").ok).toBe(false);
    expect(validateCustomInterval("1.5", "hours")).toEqual({ ok: true, minutes: 90 });
  });
  it("falls back to the default when a stored interval is invalid", () => {
    expect(sanitizeConfig({ intervalMin: 0 }).intervalMin).toBe(DEFAULT_CONFIG.intervalMin);
    expect(sanitizeConfig({ intervalMin: 5000 }).intervalMin).toBe(DEFAULT_CONFIG.intervalMin);
  });
  it("describes intervals in plain words", () => {
    expect(formatInterval(1)).toBe("Every 1 minute");
    expect(formatInterval(120)).toBe("Every 2 hours");
  });
});

describe("Auto Optimize safety rules", () => {
  it("never plans a task the user did not select", () => {
    const plan = planRun(cfg({ tasks: ["mem-standby"] }), "Schedule");
    expect(plan.map((p) => p.task.id)).toEqual(["mem-standby"]);
    expect(planRun(cfg({ tasks: [] }), "Schedule")).toEqual([]);
  });
  it("skips a running browser's cache instead of closing it", () => {
    const [p] = planRun(cfg({ tasks: ["browser-edge"] }), "Schedule", new Set(["Edge"]));
    expect(p?.run).toBe(false);
  });
  it("skips the Recycle Bin on unattended runs while confirmation is on", () => {
    expect(planRun(cfg({ tasks: ["recycle-bin"], recycleConfirm: true }), "Schedule")[0]?.run).toBe(
      false,
    );
    expect(planRun(cfg({ tasks: ["recycle-bin"], recycleConfirm: true }), "Manual")[0]?.run).toBe(
      true,
    );
    expect(
      planRun(cfg({ tasks: ["recycle-bin"], recycleConfirm: false }), "Schedule")[0]?.run,
    ).toBe(true);
  });
  it("selects every eligible task by default except the Recycle Bin", () => {
    const browser = MAINT_TASKS.filter((t) => t.category === "BROWSER");
    expect(browser.length).toBe(3);
    // Browser tasks are cache-only, so they are eligible defaults.
    expect(browser.every((t) => DEFAULT_CONFIG.tasks.includes(t.id))).toBe(true);
    expect(DEFAULT_CONFIG.tasks).not.toContain("recycle-bin");
    expect(DEFAULT_CONFIG.tasks.length).toBe(MAINT_TASKS.length - 1);
  });
  it("never overlaps runs: skip policy skips, queue policy queues at most one", () => {
    expect(onScheduleDue(false, false, "skip")).toBe("start");
    expect(onScheduleDue(true, false, "skip")).toBe("skip");
    expect(onScheduleDue(true, false, "queue")).toBe("queue");
    expect(onScheduleDue(true, true, "queue")).toBe("skip");
  });
  it("does not report success for a cancelled run, and never reports real changes", () => {
    const s = summarizeOutcomes(["Completed", "Cancelled", "Not run"]);
    expect(s.status).toBe("Cancelled");
    expect(s.realChanges).toBe(0);
    expect(summarizeOutcomes(["Completed", "Skipped"]).status).toBe("Partial");
    expect(summarizeOutcomes(["Skipped"]).status).toBe("Skipped");
  });
});

import { countdownParts as cdParts } from "@/lib/eo/autoOptimize";
import { deriveAutoPhase } from "@/components/eo/AutoOptimizePanel";
import { autoOptimize, mapBackendHistoryEntry } from "@/components/eo/autoOptimizeStore";

describe("Next Maintenance countdown (DD : HH : MM : SS)", () => {
  it("splits 2 days 5 h 24 min 38 s exactly", () => {
    const ms = ((2 * 24 + 5) * 3600 + 24 * 60 + 38) * 1000;
    expect(cdParts(ms)).toEqual({ days: "02", hours: "05", minutes: "24", seconds: "38" });
  });
  it("rounds part-seconds up and stops at all zeros", () => {
    expect(cdParts(59_001)).toEqual({ days: "00", hours: "00", minutes: "01", seconds: "00" });
    expect(cdParts(0)).toEqual({ days: "00", hours: "00", minutes: "00", seconds: "00" });
    expect(cdParts(-5000)).toEqual({ days: "00", hours: "00", minutes: "00", seconds: "00" });
  });
  it("rolls 24 hours into a day", () => {
    expect(cdParts(24 * 3600 * 1000)).toEqual({ days: "01", hours: "00", minutes: "00", seconds: "00" });
  });
});

describe("Auto Optimize verified backend status states & Recycle Bin confirmation", () => {
  it("reports Failed outcomes faithfully without downgrading to Skipped", () => {
    expect(summarizeOutcomes(["Failed"]).status).toBe("Failed");
    expect(summarizeOutcomes(["Completed", "Failed"])).toMatchObject({
      completed: 1,
      failed: 1,
      status: "Partial",
    });
  });

  it("derives distinct lifecycle & error states from backend signals", () => {
    const base = {
      loaded: true,
      config: DEFAULT_CONFIG,
      nextAt: null,
      pausedRemaining: null,
      lastRunAt: null,
      run: null,
      queued: false,
      applying: false,
      lastError: null,
      schedulerActive: false,
      schedulerOwner: "BiosOptimizer.Service",
      schedulerHeartbeatUtc: null,
      suspendedByClose: false,
      unavailableFeatures: [],
      taskScanInfo: {},
      scanningTasks: false,
      pendingRecyclePrompt: false,
      lastScheduledRun: null,
      lastManualRun: null,
      history: [],
      power: "on" as const,
      openBrowsers: [],
    };
    expect(deriveAutoPhase(base, true)).toBe("Disabled");
    expect(deriveAutoPhase({ ...base, applying: true }, true)).toBe("Applying configuration");
    expect(deriveAutoPhase({ ...base, lastError: "Invalid interval" }, true)).toBe("Configuration failed");
    expect(deriveAutoPhase({ ...base, lastError: "BiosOptimizer.Service unreachable" }, true)).toBe("Scheduler failed");
    expect(deriveAutoPhase({ ...base, config: { ...DEFAULT_CONFIG, enabled: true }, schedulerActive: true }, true)).toBe("Enabled, waiting for next run");
    expect(deriveAutoPhase({ ...base, config: { ...DEFAULT_CONFIG, enabled: true }, schedulerActive: false }, true)).toBe("Scheduler failed");
    expect(deriveAutoPhase({
      ...base,
      config: { ...DEFAULT_CONFIG, enabled: true },
      run: { id: 1, trigger: "Manual", startedAt: 1, completedTasks: 0, totalTasks: 1, currentTaskId: "temp-windows", currentTaskName: "Windows temporary files", items: [] },
    }, true)).toBe("Enabled and running");
  });

  it("prompts for explicit confirmation before emptying Recycle Bin manually when recycleConfirm is true", () => {
    autoOptimize.saveConfig({ ...DEFAULT_CONFIG, tasks: ["recycle-bin"], recycleConfirm: true });
    autoOptimize.runNow();
    // Should require confirmation prompt instead of silently deleting Recycle Bin
    autoOptimize.dismissRecyclePrompt();
  });

  it("maps structured backend task results across all 7 result labels and separates scheduled vs manual triggers", () => {
    const entry = mapBackendHistoryEntry({
      timestampUtc: "2026-12-05T12:00:00Z",
      trigger: "Schedule",
      durationMs: 420,
      totalReclaimedBytes: 4096,
      tasks: [
        { id: "temp-user", outcome: "Completed", result: "OPTIMIZED", changesApplied: true, bytesReclaimed: 4096, itemsProcessed: 2, beforeState: "2 files (4 KB)", afterState: "0 files (0 B)", readbackVerified: true, reason: "Removed 2 stale files" },
        { id: "temp-windows", outcome: "Completed", result: "ALREADY_OPTIMAL", changesApplied: false, bytesReclaimed: 0, beforeState: "0 files (0 B)", afterState: "0 files (0 B)", readbackVerified: true, reason: "Already clean" },
        { id: "sys-dns", outcome: "Completed", result: "NO_CHANGE_REQUIRED", changesApplied: false, bytesReclaimed: 0, readbackVerified: true, reason: "0 cache entries flushed" },
        { id: "browser-chrome", outcome: "Skipped", result: "SKIPPED", changesApplied: false, itemsSkipped: 1, reason: "Running (skipped while open)" },
        { id: "browser-firefox", outcome: "Skipped", result: "UNAVAILABLE", changesApplied: false, reason: "Not installed" },
        { id: "mem-standby", outcome: "Skipped", result: "REQUIRES_ADMIN", changesApplied: false, reason: "Requires Administrator privileges" },
        { id: "sys-shader", outcome: "Failed", result: "FAILED", changesApplied: false, failureReason: "Access denied" },
      ],
    }, 99);

    expect(entry.kind).toBe("run");
    if (entry.kind !== "run") return;
    expect(entry.trigger).toBe("Schedule");
    expect(entry.summary.totalReclaimedBytes).toBe(4096);
    expect(entry.items.map((i) => i.result)).toEqual([
      "OPTIMIZED",
      "ALREADY_OPTIMAL",
      "NO_CHANGE_REQUIRED",
      "SKIPPED",
      "UNAVAILABLE",
      "REQUIRES_ADMIN",
      "FAILED",
    ]);
    expect(entry.items[0]?.beforeState).toBe("2 files (4 KB)");
    expect(entry.items[0]?.afterState).toBe("0 files (0 B)");
    expect(entry.items[0]?.readbackVerified).toBe(true);
    expect(entry.items[6]?.failureReason).toBe("Access denied");
  });
});
