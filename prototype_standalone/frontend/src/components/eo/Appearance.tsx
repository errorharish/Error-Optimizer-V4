// Motion & display preferences (UI animations, page transitions, reduced motion, depth). Values
// are saved in settingsStore so they survive reloads and are shared by V3 and V4; this provider
// writes the matching data-* attributes on <html>.
import { createContext, useContext, useEffect, useState, type ReactNode } from "react";
import { setSettings, useSettings } from "./settingsStore";
import type { DepthOption } from "@/lib/eo/settings";
import { effectiveMotion, motionModeOf, motionPatch, type MotionMode } from "@/lib/eo/quickSettings";

const AppearanceContext = createContext({
  reduced: false,
  systemReduced: false,
  /** The one Motion preference the user chose (Full / Reduced / Off). */
  motionMode: "Full" as MotionMode,
  /** What actually runs after the system reduce-motion setting is applied. */
  motion: "Full" as MotionMode,
  /** Saves the Motion preference; resolves false when it could not be saved on this device. */
  setMotion: (_: MotionMode): Promise<boolean> => Promise.resolve(false),
  animations: true,
  transitions: true,
  depth: "MEDIUM (3D)" as string,
  lightweight: false,
  setLightweight: (_: boolean) => {},
  setReduced: (_: boolean) => {},
  setAnimations: (_: boolean) => {},
  setTransitions: (_: boolean) => {},
  setDepth: (_: string) => {},
});

export function AppearanceProvider({ children }: { children: ReactNode }) {
  const s = useSettings();
  const [systemReduced, setSystemReduced] = useState(false);
  useEffect(() => {
    const query = window.matchMedia("(prefers-reduced-motion: reduce)");
    const update = () => setSystemReduced(query.matches);
    update();
    query.addEventListener("change", update);
    return () => query.removeEventListener("change", update);
  }, []);
  const motionMode = motionModeOf(s);
  const motion = effectiveMotion(motionMode, systemReduced);
  useEffect(() => {
    const root = document.documentElement;
    // full | reduced | off — every motion rule in styles.css and the fluid background key off this.
    root.dataset["motion"] = motion.toLowerCase();
    root.dataset["transitions"] = s.pageTransitions ? "on" : "off";
    root.dataset["depth"] = s.depth.startsWith("LOW") ? "flat" : s.depth.startsWith("HIGH") ? "deep" : "subtle";
    root.dataset["eoLite"] = s.lightweight ? "on" : "off";
  }, [motion, s.pageTransitions, s.depth, s.lightweight]);
  return (
    <AppearanceContext.Provider
      value={{
        reduced: s.reducedMotion,
        systemReduced,
        motionMode,
        motion,
        setMotion: (m) => setSettings(motionPatch(m)),
        animations: s.uiAnimations,
        transitions: s.pageTransitions,
        depth: s.depth,
        lightweight: s.lightweight,
        setLightweight: (v) => setSettings({ lightweight: v }),
        setReduced: (v) => setSettings({ reducedMotion: v }),
        setAnimations: (v) => setSettings({ uiAnimations: v }),
        setTransitions: (v) => setSettings({ pageTransitions: v }),
        setDepth: (v) => setSettings({ depth: v as DepthOption }),
      }}
    >
      {children}
    </AppearanceContext.Provider>
  );
}

export const useAppearance = () => useContext(AppearanceContext);
