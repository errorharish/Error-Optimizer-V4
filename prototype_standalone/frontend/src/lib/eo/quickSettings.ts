// Quick Settings (User Profile): one Motion choice mapped onto the global motion settings.
import type { AppSettings } from "./settings";

export const MOTION_MODES = ["Full", "Reduced", "Off"] as const;
export type MotionMode = (typeof MOTION_MODES)[number];

type MotionFields = Pick<AppSettings, "uiAnimations" | "pageTransitions" | "reducedMotion">;

/** Off = animations disabled; Reduced = reduce motion on; otherwise Full. */
export function motionModeOf(s: MotionFields): MotionMode {
  if (!s.uiAnimations) return "Off";
  if (s.reducedMotion) return "Reduced";
  return "Full";
}

export function motionPatch(mode: MotionMode): MotionFields {
  if (mode === "Off") return { uiAnimations: false, pageTransitions: false, reducedMotion: false };
  if (mode === "Reduced") return { uiAnimations: true, pageTransitions: true, reducedMotion: true };
  return { uiAnimations: true, pageTransitions: true, reducedMotion: false };
}

/** What the UI actually runs: the system's reduce-motion setting lowers Full to Reduced; Off always stays Off. */
export function effectiveMotion(mode: MotionMode, systemReduced: boolean): MotionMode {
  return systemReduced && mode === "Full" ? "Reduced" : mode;
}
