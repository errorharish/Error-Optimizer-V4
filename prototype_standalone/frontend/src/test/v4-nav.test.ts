import { describe, expect, it } from "vitest";
import {
  DOCK_PARENT,
  PAGES,
  PROFILE_MENU,
  V4_NAV,
  V4_NAV_BOTTOM,
  V4_REDIRECTS,
  dockSlugFor,
  isProfileMenuSlug,
  isSharedSlug,
  pageBySlug,
} from "@/lib/eo/registry";
import { PAGE_COMPONENTS } from "@/components/eo/pageMap";

describe("V4 vertical sidebar", () => {
  it("opens on the unified Dashboard", () => {
    expect(V4_NAV[0]?.slug).toBe("");
  });
  it("lists only V4 pages and covers every in-dock destination", () => {
    for (const n of V4_NAV) expect(pageBySlug(n.slug)?.suite).toBe("V4");
    const dockPages = PAGES.filter((p) => p.inDock).map((p) => p.slug);
    expect(V4_NAV.map((n) => n.slug)).toEqual(dockPages);
    expect(V4_NAV).toHaveLength(16);
  });
  it("includes the approved Phase 2 dock destinations in order", () => {
    expect(V4_NAV.map((n) => n.slug)).toEqual([
      "",
      "system-info",
      "input-optimizer",
      "registry-tweak",
      "registry-values",
      "startup-manager",
      "network",
      "storage",
      "tools",
      "apex",
      "debloat",
      "emulator-debloater",
      "bios-safe",
      "core-optimization",
      "ai-optimization",
      "backup-restore",
    ]);
  });
  it("preserves legacy V3/V4 redirects and resolves every redirect target to a valid page", () => {
    expect(V4_REDIRECTS).toEqual({
      normal: "apex",
      pro: "apex",
      ultimate: "apex",
      "max-performance": "apex",
      "apex-optimization": "apex",
      "v4-dashboard": "",
      "v4-max-performance": "apex",
      "v4-core-optimizer": "core-optimization",
      "emulator-optimization": "",
      "emulator-advanced": "",
      "emulator-modules": "",
      "emulator-deployer": "emulator-debloater",
      "low-end-steam": "",
    });
    for (const to of Object.values(V4_REDIRECTS)) {
      expect(pageBySlug(to)?.suite).toBe("V4");
      expect(PAGE_COMPONENTS[to]).toBeTypeOf("function");
    }
  });
  it("registers the Profile menu destinations and resolves non-dock parents accurately", () => {
    expect(PROFILE_MENU.map((m) => m.slug)).toEqual(["profile", "settings", "about"]);
    for (const m of PROFILE_MENU) {
      expect(isProfileMenuSlug(m.slug)).toBe(true);
      expect(pageBySlug(m.slug)?.inDock).toBe(false);
      expect(PAGE_COMPONENTS[m.slug]).toBeTypeOf("function");
    }
    expect(dockSlugFor("one-click")).toBe(DOCK_PARENT["one-click"]);
    expect(dockSlugFor("registry-values-ram")).toBe("registry-values");
    expect(dockSlugFor("settings")).toBeNull();
  });
  it("ends with Settings, Backup & Restore, About in that order", () => {
    expect(V4_NAV_BOTTOM.map((n) => n.slug)).toEqual(["settings", "backup-restore", "about"]);
  });
  it("bottom items open the one shared page (no duplicate copies)", () => {
    for (const n of V4_NAV_BOTTOM) {
      expect(isSharedSlug(n.slug)).toBe(true);
      expect(PAGES.filter((p) => p.slug === n.slug)).toHaveLength(1);
    }
  });
});
