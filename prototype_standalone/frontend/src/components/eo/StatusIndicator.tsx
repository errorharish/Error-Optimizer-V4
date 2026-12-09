// The one status display for V3 + V4: online/offline, connected/disconnected, running/stopped,
// connecting/detecting, error. Compact monitoring surfaces are coloured by their state,
// but remain strictly informational: a <span> with status semantics, no click
// handler, no navigation, normal cursor, no press feedback. Looks live in the "Shared status
// indicators" block of styles.css (`.eo-st`, `[data-st]`). It only displays the state it is given —
// callers pass real backend results only.
import type React from "react";
import { useEffect, useRef, type ReactNode } from "react";
import { cn } from "@/lib/utils";
import { registerStatusTooltip } from "./GlobalTooltip";

/**
 * Existing semantic tones are preserved; unavailable / unknown values get a neutral
 * presentation, never a failure colour or a live animation. Error remains crimson.
 */
export type StatusTone = "pos" | "warn" | "neg" | "err" | "info" | "muted";
export type StatusFamily = "pos" | "warn" | "neg" | "neutral";

/** Presentation only; does not modify the underlying application state. */
export function statusFamily(t: StatusTone): StatusFamily {
  return t === "muted" ? "neutral" : t === "pos" ? "pos" : t === "warn" || t === "info" ? "warn" : "neg";
}

/** Only a caller with an actual running operation may request motion. */
export function statusBreathes(tone: StatusTone, active = false): boolean {
  return active && (tone === "pos" || tone === "warn");
}

/** Exact existing status labels; other badges (risk, counts, categories) stay badges. */
export function statusLabelTone(label: string): StatusTone | undefined {
  switch (label.trim().toLowerCase()) {
    case "connected": case "online": case "running": case "optimal":
    case "applied": case "scanned": case "enabled": return "pos";
    case "scanning": case "pending": case "warning": case "connecting":
    case "paused": case "partial": case "partially applied": return "warn";
    case "disconnected": case "offline": case "stopped": return "neg";
    case "failed": case "scan failed": return "err";
    case "idle": case "not scanned": case "unavailable": case "unknown":
    case "ineligible": case "skipped": return "muted";
    default: return undefined;
  }
}

/** Maps the app's older tone names onto the shared status tones. */
export function statusTone(t: string): StatusTone {
  const state = statusLabelTone(t);
  if (state) return state;
  switch (t.toLowerCase()) {
    case "success":
    case "ok":
    case "online":
      return "pos";
    case "warning":
    case "busy":
    case "connecting":
      return "warn";
    case "danger":
    case "down":
    case "offline":
      return "neg";
    case "error":
    case "failed":
      return "err";
    case "cyan":
      return "info";
    default:
      return "muted";
  }
}

export function StatusIndicator({
  tone,
  children,
  size = "md",
  className,
  live,
  active = false,
  icon,
  label,
  reserve,
  tip,
  tipAlign = "end",
  title,
}: {
  tone: StatusTone;
  /** Status text. */
  children: ReactNode;
  size?: "sm" | "md" | "block" | undefined;
  className?: string | undefined;
  /** Announce text changes to screen readers (role="status"). */
  live?: boolean | undefined;
  /** True only while a real operation is running; unrelated to screen-reader announcements. */
  active?: boolean | undefined;
  /** Optional leading icon. */
  icon?: ReactNode | undefined;
  /** Optional muted key in front of the status text (e.g. "MSI APP PLAYER"). */
  label?: ReactNode | undefined;
  /** Longest text this status can show; reserves its width so state changes never shift layout. */
  reserve?: string | undefined;
  /** Hover / keyboard-focus details. Makes the display focusable only so the details are reachable. */
  tip?: ReactNode | undefined;
  tipAlign?: "start" | "end" | undefined;
  title?: string | undefined;
}) {
  const family = statusFamily(tone);
  const trigger = useRef<HTMLElement | null>(null);
  useEffect(() => {
    const el = trigger.current;
    if (!el || !tip) return;
    return registerStatusTooltip(el, tip);
  }, [tip]);
  // A status with details is a focusable block container; everything else stays an inline span.
  const Tag = tip ? "div" : "span";
  return (
    <Tag
      ref={tip ? (trigger as React.Ref<never>) : undefined}
      className={cn("eo-st", className)}
      data-st={family}
      data-st-tone={tone !== family ? tone : undefined}
      data-size={size}
      data-tip-align={tip ? tipAlign : undefined}
      title={title}
      tabIndex={tip ? 0 : undefined}
      data-eo-status-tip={tip ? "" : undefined}
    >
      <span aria-hidden="true" className="eo-st-dot" data-active={statusBreathes(tone, active) ? "" : undefined} />
      {icon && (
        <span aria-hidden="true" className="eo-st-icon">
          {icon}
        </span>
      )}
      {label && <span className="eo-st-key">{label}</span>}
      <span
        className="eo-st-text"
        data-reserve={reserve}
        role={live ? "status" : undefined}
        aria-live={live ? "polite" : undefined}
      >
        {typeof children === "string" ? readableStatus(children) : children}
      </span>
    </Tag>
  );
}

/** Copy only: caller tones, state transitions and operation flags are unchanged. */
export function readableStatus(text: string): string {
  const aliases: Record<string, string> = {
    "NOT CONNECTED": "Disconnected", "SERVICE ONLINE": "Connected", "SERVICE OFFLINE": "Disconnected",
    "SENSOR UNAVAILABLE": "Unavailable", "NOT SCANNED": "Not Scanned", "CHECKING SENSORS": "Checking",
    "WAITING FOR SYSTEM DATA": "Unavailable", "LIVE FEED": "Connected", "FEED PAUSED": "Paused",
  };
  const trimmed = text.trim();
  return aliases[trimmed] ?? trimmed.replace(/\b[A-Z][A-Z_]*\b/g, word => word.charAt(0) + word.slice(1).toLowerCase().replaceAll("_", " "));
}
