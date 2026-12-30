import { useEffect, useId, useRef, useState } from "react";
import { useDemo } from "./engine";

const RADIUS = 52;
const CIRCUMFERENCE = 2 * Math.PI * RADIUS;
const ARC = CIRCUMFERENCE * 0.75;

/** Eases a displayed number towards its target; jumps straight there when motion is off. */
function useCountUp(target: number, animate: boolean, duration = 1100) {
  const [value, setValue] = useState(0);
  const current = useRef(0);
  useEffect(() => {
    if (!animate || window.matchMedia?.("(prefers-reduced-motion: reduce)").matches) {
      current.current = target;
      setValue(target);
      return;
    }
    const start = current.current;
    let frame = 0;
    let begin: number | undefined;
    const tick = (now: number) => {
      begin ??= now;
      const t = Math.min(1, (now - begin) / duration);
      current.current = start + (target - start) * (1 - Math.pow(1 - t, 3));
      setValue(current.current);
      if (t < 1) frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(frame);
  }, [target, animate, duration]);
  return value;
}

const TICK_RADIUS = 43;
const TICK_GAP = (2 * Math.PI * TICK_RADIUS * 0.75) / 30 - 1;
const TICKS = `${Array.from({ length: 30 }, () => `1 ${TICK_GAP}`).join(" ")} 0 ${2 * Math.PI * TICK_RADIUS}`;

export function ScoreRing() {
  const { state, hydrated, desktop } = useDemo();
  const rawScore = desktop.isDesktop ? desktop.health.score : state.score;
  const targetScore = rawScore ?? 0;
  const value = useCountUp(
    hydrated ? targetScore : 0,
    state.settings["Animations & Motions"] !== false,
  );
  const gradient = `score-${useId().replace(/:/g, "")}`;
  const scoreLabel =
    rawScore === null
      ? "Measuring"
      : targetScore >= 85
        ? "Optimal"
        : targetScore >= 70
          ? "Good"
          : "Needs Attention";
  return (
    <div
      className="score-ring"
      role="img"
      aria-label={
        rawScore === null
          ? "Performance score measuring"
          : `Performance score ${targetScore} out of 100`
      }
      data-score={rawScore ?? undefined}
    >
      <svg viewBox="0 0 120 120" aria-hidden="true">
        <defs>
          <linearGradient id={gradient} x1="0" y1="0" x2="1" y2="1">
            <stop offset="0%" stopColor="currentColor" stopOpacity=".35" />
            <stop offset="100%" stopColor="currentColor" />
          </linearGradient>
        </defs>
        <circle className="gauge-ticks" cx="60" cy="60" r={TICK_RADIUS} strokeDasharray={TICKS} />
        <circle
          className="score-track"
          cx="60"
          cy="60"
          r={RADIUS}
          strokeDasharray={`${ARC} ${CIRCUMFERENCE}`}
        />
        <circle
          className="score-value"
          cx="60"
          cy="60"
          r={RADIUS}
          stroke={`url(#${gradient})`}
          strokeDasharray={`${(ARC * value) / 100} ${CIRCUMFERENCE}`}
        />
      </svg>
      <div aria-hidden="true">
        <b>
          <span data-testid="score-number">{rawScore === null ? "—" : Math.round(value)}</span>
          <small>/100</small>
        </b>
        <em>{scoreLabel}</em>
      </div>
    </div>
  );
}

/** Compact radial gauge for the simulated overall health score. */
export function HealthGauge({ score, tone, busy }: { score: number; tone: string; busy: boolean }) {
  const { state, hydrated } = useDemo();
  const value = useCountUp(
    hydrated ? score : 0,
    state.settings["Animations & Motions"] !== false,
    900,
  );
  const gradient = `gauge-${useId().replace(/:/g, "")}`;
  return (
    <div
      className={`health-gauge health-tone-${tone}${busy ? " is-scanning" : ""}`}
      role="progressbar"
      aria-label="Overall system health score"
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={score}
    >
      <svg viewBox="0 0 120 120" aria-hidden="true">
        <defs>
          <linearGradient id={gradient} x1="0" y1="0" x2="1" y2="1">
            <stop offset="0%" stopColor="currentColor" stopOpacity=".35" />
            <stop offset="100%" stopColor="currentColor" />
          </linearGradient>
        </defs>
        <circle className="gauge-ticks" cx="60" cy="60" r={TICK_RADIUS} strokeDasharray={TICKS} />
        <circle
          className="gauge-track"
          cx="60"
          cy="60"
          r={RADIUS}
          strokeDasharray={`${ARC} ${CIRCUMFERENCE}`}
        />
        <circle
          className="gauge-value"
          cx="60"
          cy="60"
          r={RADIUS}
          stroke={`url(#${gradient})`}
          strokeDasharray={`${(ARC * value) / 100} ${CIRCUMFERENCE}`}
        />
      </svg>
      <div>
        <strong data-testid="overall-health-score">
          {Math.round(value)}
          <small>%</small>
        </strong>
        <span>Overall</span>
      </div>
    </div>
  );
}
