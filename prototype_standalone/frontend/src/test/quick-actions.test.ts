import { describe, expect, it } from "vitest";
import {
  NAV_SHORTCUTS,
  QUICK_ACTIONS,
  QUICK_OPTIMIZE,
  canStartQuick,
  navigatesAway,
} from "@/lib/eo/quickActions";
import { PAGES } from "@/lib/eo/registry";

describe("Dashboard navigation shortcuts and Quick Optimize", () => {
  it("navigation shortcuts open their existing pages", () => {
    const routes = Object.fromEntries(NAV_SHORTCUTS.map((a) => [a.title, a.to]));
    expect(routes).toEqual({
      "One-Click Optimize": "one-click",
      "Core Optimization": "core-optimization",
      "Startup Manager": "startup-manager",
      "View Telemetry": "system-info",
    });
    for (const a of NAV_SHORTCUTS) {
      expect(
        PAGES.some((p) => p.slug === a.to),
        a.id,
      ).toBe(true);
      expect(a.steps).toHaveLength(0);
    }
  });

  it("only navigation shortcuts leave the Dashboard; Quick Optimize never does", () => {
    expect(
      QUICK_ACTIONS.filter(navigatesAway)
        .map((a) => a.id)
        .sort(),
    ).toEqual(["boost", "one-click", "startup", "telemetry"].sort());
    for (const a of QUICK_OPTIMIZE) {
      expect(navigatesAway(a), a.id).toBe(false);
      expect(a.to).toBeUndefined();
    }
  });

  it("Quick Optimize holds the in-place maintenance and permanent control actions", () => {
    expect(QUICK_OPTIMIZE.map((a) => a.title)).toEqual([
      "Memory Cleanup",
      "Temporary File Cleanup",
      "Cache Cleanup",
      "Network Boost",
      "Permanent Windows Update Disable",
      "Permanent Windows Security Disable",
    ]);

    const wu = QUICK_OPTIMIZE.find((a) => a.id === "wu-disable")!;
    expect(wu.cat).toBe("WINDOWS UPDATE");
    expect(wu.desc).toBe("Disable automatic Windows updates with persistent configuration");
    expect(wu.flow).toBe("wu-disable");

    const sec = QUICK_OPTIMIZE.find((a) => a.id === "security-disable")!;
    expect(sec.cat).toBe("WINDOWS SECURITY");
    expect(sec.desc).toBe("Disable Windows Security protections and related security components");
    expect(sec.flow).toBe("security-disable");
  });

  it("each Quick Optimize action runs only its own steps", () => {
    for (const a of QUICK_OPTIMIZE) {
      expect(a.steps.length > 0 || a.flow === "restore-point", a.id).toBe(true);
    }
    const temp = QUICK_OPTIMIZE.find((a) => a.id === "temp")!;
    expect(temp.steps.some((s) => /standby|cache/i.test(s.t))).toBe(false);
    const ram = QUICK_OPTIMIZE.find((a) => a.id === "ram")!;
    expect(ram.steps.some((s) => /temp/i.test(s.t))).toBe(false);
  });


  it("refuses to start a second run while one is running", () => {
    expect(canStartQuick(null)).toBe(true);
    expect(canStartQuick("temp")).toBe(false);
  });

});
