import { describe, expect, it } from "vitest";
import { PAGES, V4_TABS } from "@/lib/eo/registry";
import { ONE_CLICK_ACTIONS } from "@/lib/eo/data";
import { filterRecommendations } from "@/lib/eo/recommendations";
import { PAGE_COMPONENTS } from "@/components/eo/pageMap";

describe("Preserved prototype rules", () => {
  it("keeps all 25 unique approved registered destinations (excluding removed performance-tuning)", () => {
    expect(PAGES).toHaveLength(25);
    expect(new Set(PAGES.map((p) => p.routeKey)).size).toBe(25);
    expect(new Set(PAGES.map((p) => p.slug)).size).toBe(25);
    expect(PAGES.some((p) => p.slug === "performance-tuning")).toBe(false);
    expect(PAGE_COMPONENTS["performance-tuning"]).toBeUndefined();
  });
  it("keeps the canonical V4 tab registry", () => {
    expect(V4_TABS).toEqual(["core-optimization"]);
  });
  it("preserves the eight one-click execution identities", () => {
    expect(ONE_CLICK_ACTIONS.map((a) => a.id)).toEqual([
      "visual-tweaks",
      "bcd-platform-timers",
      "shader-cache",
      "fast-clean",
      "deep-clean",
      "background-workload",
      "ram-standby",
      "power-performance",
    ]);
  });
  it("limits restart recommendations to the supplied restart action", () => {
    expect(filterRecommendations(null, "Requires Restart", "").map((a) => a.id)).toEqual([
      "bcd-platform-timers",
    ]);
  });
  it("does not fabricate optional, optimized or protected recommendation rows", () => {
    for (const filter of ["Optional", "Already Optimized", "Protected Items"])
      expect(filterRecommendations(null, filter, "")).toEqual([]);
  });
});
