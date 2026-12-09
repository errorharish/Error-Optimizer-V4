import { useEffect, useRef } from "react";
import { createRenderer, type FluidMotion, type FluidRenderer } from "@/components/ui/fluid-utils/renderer";
import { useAppearance } from "./Appearance";

/**
 * The one global background: a single fluid canvas fixed behind the shell. It ignores pointer
 * hits so controls stay clickable; the renderer reads pointer movement from the window instead.
 */
export function FluidBackground() {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const rendererRef = useRef<FluidRenderer | null>(null);
  // Motion Off stops the simulation loop (no frames run), Reduced slows it; not just hidden.
  const motion = useAppearance().motion.toLowerCase() as FluidMotion;
  const motionRef = useRef(motion);
  motionRef.current = motion;

  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const renderer = createRenderer({ canvas, motion: motionRef.current });
    rendererRef.current = renderer;
    void renderer.ready;
    return () => {
      renderer.dispose();
      rendererRef.current = null;
    };
  }, []);

  useEffect(() => {
    rendererRef.current?.setMotion(motion);
  }, [motion]);

  return (
    <div aria-hidden="true" className="eo-fluid-bg">
      <canvas ref={canvasRef} data-testid="fluid-canvas" className="block h-full w-full touch-none" />
    </div>
  );
}
