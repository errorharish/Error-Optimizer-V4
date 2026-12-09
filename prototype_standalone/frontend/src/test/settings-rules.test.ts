import { describe, expect, it } from "vitest";
import {
  DEFAULT_SETTINGS,
  SETTINGS_CATEGORIES,
  SETTINGS_INDEX,
  aiFeatureActive,
  isCustomized,
  isStaleReply,
  needsSafetyConfirm,
  restoreDefaults,
  safetyStatus,
  sanitizeSettings,
  searchSettings,
  serviceDisabledReason,
  startupBlockedReason,
} from "@/lib/eo/settings";

describe("control center categories", () => {
  it("has the overview plus consolidated settings sections without separate AI or Auto Optimization tabs", () => {
    expect(SETTINGS_CATEGORIES.map((c) => c.label)).toEqual([
      "Overview",
      "General",
      "Appearance",
      "System Engine",
      "Optimization",
      "Startup",
      "Safety & Recovery",
      "Diagnostics",
      "System Information",
    ]);
  });

  it("every search entry opens an existing category", () => {
    const ids = new Set<string>(SETTINGS_CATEGORIES.map((c) => c.id));
    for (const e of SETTINGS_INDEX) expect(ids.has(e.category)).toBe(true);
  });
});

describe("defaults", () => {
  it("keep every safeguard on, Auto mode, 3 s updates, 7-day logs, and PK Auto-Start on", () => {
    expect(safetyStatus(DEFAULT_SETTINGS)).toBe("protected");
    expect(DEFAULT_SETTINGS.performanceMode).toBe("auto");
    expect(DEFAULT_SETTINGS.monitorIntervalSec).toBe(3);
    expect(DEFAULT_SETTINGS.logRetentionDays).toBe(7);
    expect(DEFAULT_SETTINGS.startWithWindows).toBe(false);
    expect(DEFAULT_SETTINGS.policies.processKillerAutoStart).toBe(true);
  });
  it("Restore Defaults resets preferences but keeps the last used suite", () => {
    const s = restoreDefaults({ ...DEFAULT_SETTINGS, confirmHigh: false, lastSuite: "V4" });
    expect(s.confirmHigh).toBe(true);
    expect(s.lastSuite).toBe("V4");
  });
  it("bad saved values fall back to defaults", () => {
    const s = sanitizeSettings({ monitorIntervalSec: 4, logRetentionDays: 30, performanceMode: "turbo", confirmMedium: false });
    expect(s.monitorIntervalSec).toBe(3);
    expect(s.logRetentionDays).toBe(30);
    expect(s.performanceMode).toBe("auto");
    expect(s.confirmMedium).toBe(false);
  });
});

describe("safety", () => {
  it("turning a safeguard off needs confirmation, turning it on does not", () => {
    expect(needsSafetyConfirm("confirmHigh", false)).toBe(true);
    expect(needsSafetyConfirm("autoBackup", true)).toBe(false);
  });
  it("any safeguard off reduces protection", () => {
    expect(safetyStatus({ ...DEFAULT_SETTINGS, autoBackup: false })).toBe("reduced");
  });
});

describe("settings search", () => {
  it("finds settings by name and opens their category", () => {
    expect(searchSettings("retention")[0]).toMatchObject({ id: "logs-retention", category: "logs" });
    expect(searchSettings("graphite")[0]?.category).toBe("appearance");
    expect(searchSettings("gojo")).toEqual([]);
    expect(searchSettings("cursor")).toEqual([]);
  });
  it("finds settings by category name", () => {
    expect(searchSettings("safety recovery").map((e) => e.category)).toContain("safety");
  });
  it("empty search shows nothing", () => {
    expect(searchSettings("  ")).toEqual([]);
  });
});

describe("service settings", () => {
  it("service config controls are locked while the engine is disconnected", () => {
    expect(serviceDisabledReason(false)).toMatch(/connect/i);
    expect(serviceDisabledReason(true)).toBeNull();
  });
  it("an older host reply never overwrites a newer local change", () => {
    expect(isStaleReply(1, 2)).toBe(true);
    expect(isStaleReply(2, 2)).toBe(false);
  });
  it("Restore Defaults keeps every safeguard on", () => {
    const s = restoreDefaults({ ...DEFAULT_SETTINGS, autoBackup: false, confirmMedium: false });
    expect(safetyStatus(s)).toBe("protected");
  });
});

describe("AI master and child features", () => {
  it("a child acts only while the master is on, and the master never changes saved child choices", () => {
    const off = { ...DEFAULT_SETTINGS, aiOptimizationEnabled: false, aiFeatures: { processKiller: true, powerPlan: false, workload: true } };
    expect(aiFeatureActive(off, "processKiller")).toBe(false);
    const on = { ...off, aiOptimizationEnabled: true };
    expect(aiFeatureActive(on, "processKiller")).toBe(true);
    expect(aiFeatureActive(on, "powerPlan")).toBe(false);
    expect(on.aiFeatures).toEqual(off.aiFeatures);
  });
  it("saved feature choices survive sanitizing; missing ones default on", () => {
    expect(sanitizeSettings({ aiFeatures: { powerPlan: false } }).aiFeatures).toEqual({
      processKiller: true,
      powerPlan: false,
      workload: true,
    });
  });
});

describe("startup automation", () => {
  it("a startup preference does not take effect while its feature or master is off", () => {
    const s = { ...DEFAULT_SETTINGS };
    expect(startupBlockedReason(s, false, "autoOptimize")).not.toBeNull();
    expect(startupBlockedReason(s, true, "autoOptimize")).toBeNull();
    expect(startupBlockedReason({ ...s, aiOptimizationEnabled: false }, true, "powerPlan")).not.toBeNull();
    expect(startupBlockedReason({ ...s, aiFeatures: { ...s.aiFeatures, workload: false } }, true, "workload")).not.toBeNull();
    expect(startupBlockedReason(s, true, "workload")).toBeNull();
    expect(startupBlockedReason({ ...s, aiOptimizationEnabled: false }, true, "processKillerAutoStart")).not.toBeNull();
    expect(startupBlockedReason({ ...s, aiFeatures: { ...s.aiFeatures, processKiller: false } }, true, "processKillerAutoStart")).not.toBeNull();
    expect(startupBlockedReason(s, true, "processKillerAutoStart")).toBeNull();
  });
});

describe("simplified settings", () => {
  it("search still finds sections by their old technical names", () => {
    expect(searchSettings("telemetry").some((e) => e.category === "system")).toBe(true);
    expect(searchSettings("backend").some((e) => e.category === "backend")).toBe(true);
    expect(searchSettings("restore defaults")[0]?.id).toBe("restore-defaults");
  });
  it("configuration reads Default until a preference changes", () => {
    expect(isCustomized(DEFAULT_SETTINGS)).toBe(false);
    expect(isCustomized({ ...DEFAULT_SETTINGS, lastSuite: "V4" })).toBe(false);
    expect(isCustomized({ ...DEFAULT_SETTINGS, detailedLogs: true })).toBe(true);
  });
});
