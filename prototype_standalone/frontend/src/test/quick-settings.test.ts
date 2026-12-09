import { describe, expect, it } from "vitest";
import { MOTION_MODES, effectiveMotion, motionModeOf, motionPatch } from "@/lib/eo/quickSettings";

describe("Quick Settings motion", () => {
  it("each choice round-trips through the global settings", () => {
    for (const m of MOTION_MODES) expect(motionModeOf(motionPatch(m))).toBe(m);
  });
  it("Off disables UI animations and page transitions", () => {
    expect(motionPatch("Off")).toMatchObject({ uiAnimations: false, pageTransitions: false });
  });
  it("the system reduce-motion setting lowers Full to Reduced but never raises Off", () => {
    expect(effectiveMotion("Full", true)).toBe("Reduced");
    expect(effectiveMotion("Off", true)).toBe("Off");
    expect(effectiveMotion("Reduced", false)).toBe("Reduced");
    expect(effectiveMotion("Full", false)).toBe("Full");
  });
});
