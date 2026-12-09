// Declarative stage registrations feed one persistent, root-mounted optimization surface.
// Switching stages never remounts the backdrop or dialog and never schedules execution.
import { useEffect, useId, useLayoutEffect, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { X } from "lucide-react";
import { Btn } from "./kit";
import { StatusIndicator } from "./StatusIndicator";

export type ModalTone = "info" | "pos" | "warn" | "err";
interface FrameProps {
  open: boolean;
  closable: boolean;
  onClose: () => void;
  closeLabel: string;
  title: string;
  subtitle: string;
  icon: ReactNode;
  tone: ModalTone;
  statusLabel: string;
  statusActive?: boolean | undefined;
  kind: "confirm" | "progress" | "result";
  testId: string;
  children: ReactNode;
  footer: ReactNode;
  wide?: boolean | undefined;
  /** Progress presentation ("universal" compact or "category"); styling only. */
  variant?: string | undefined;
}
const frames = new Map<symbol, FrameProps>();
const listeners = new Set<() => void>();
let owner: symbol | null = null;
let snapshot: FrameProps | null = null;
function publish() {
  if (owner === null || !frames.get(owner)?.open) {
    owner = Array.from(frames).find(([, p]) => p.open)?.[0] ?? null;
  }
  snapshot = owner === null ? null : frames.get(owner) ?? null;
  listeners.forEach((notify) => notify());
}
const subscribe = (notify: () => void) => { listeners.add(notify); return () => { listeners.delete(notify); }; };

/** Registration only: all pages share OptimizationModalHost in the document wrapper. */
export function OptimizationModalFrame(props: FrameProps) {
  const id = useRef(Symbol("optimization-stage"));
  useLayoutEffect(() => { frames.set(id.current, props); publish(); });
  useLayoutEffect(() => {
    const key = id.current;
    return () => { frames.delete(key); publish(); };
  }, []);
  return null;
}

function useContentArea(active: boolean) {
  const [pad, setPad] = useState<{ top: number; right: number; bottom: number; left: number } | null>(null);
  useLayoutEffect(() => {
    if (!active) return;
    const measure = () => {
      const r = document.getElementById("main-content")?.getBoundingClientRect();
      if (!r || r.width < 520 || r.height < 360) { setPad(null); return; }
      const g = 16;
      setPad({ top: r.top + g, left: r.left + g, right: window.innerWidth - r.right + g, bottom: window.innerHeight - r.bottom + g });
    };
    measure();
    window.addEventListener("resize", measure);
    const area = document.getElementById("main-content");
    const observer = typeof ResizeObserver !== "undefined" ? new ResizeObserver(measure) : null;
    if (area) observer?.observe(area);
    return () => { window.removeEventListener("resize", measure); observer?.disconnect(); };
  }, [active]);
  return pad;
}

/** Mount exactly once; keep the last stage inert during exit and retain focus across handoffs. */
export function OptimizationModalHost() {
  const active = useSyncExternalStore(subscribe, () => snapshot, () => null);
  const [held, setHeld] = useState<FrameProps | null>(null);
  const view = active ?? held;
  const visible = view !== null;
  const exiting = active === null;
  const dialog = useRef<HTMLDivElement>(null);
  const current = useRef(active);
  current.current = active;
  const titleId = useId(), subId = useId();
  const pad = useContentArea(visible);

  useLayoutEffect(() => {
    if (active) { setHeld(active); return; }
    if (!held) return;
    const reduced = window.matchMedia?.("(prefers-reduced-motion: reduce)").matches || document.documentElement.dataset["motion"] !== "full" || document.documentElement.dataset["eoLite"] === "on";
    const duration = parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--duration-opt-exit")) || 150;
    const timer = window.setTimeout(() => setHeld(null), reduced ? 0 : duration);
    return () => window.clearTimeout(timer);
  }, [active, held]);

  useEffect(() => {
    if (!visible) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const elements = () => Array.from(dialog.current?.querySelectorAll<HTMLElement>('button:not([disabled]), a[href], input:not([disabled]), [tabindex]:not([tabindex="-1"])') ?? []);
    const handle = (e: KeyboardEvent) => {
      if (e.key === "Escape") { e.preventDefault(); if (current.current?.closable) current.current.onClose(); return; }
      if (e.key !== "Tab") return;
      if (!current.current) { e.preventDefault(); return; }
      const els = elements(), first = els[0], last = els.at(-1);
      if (!dialog.current?.contains(document.activeElement)) { e.preventDefault(); first?.focus(); }
      else if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last?.focus(); }
      else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first?.focus(); }
    };
    window.addEventListener("keydown", handle);
    return () => { window.removeEventListener("keydown", handle); if (previous?.isConnected) previous.focus(); };
  }, [visible]);

  useEffect(() => {
    if (!active) return;
    const buttons = dialog.current?.querySelectorAll<HTMLElement>(".eo-upm-foot button:not([disabled])");
    const target = active.kind === "confirm" ? buttons?.[0] : buttons?.[buttons.length - 1];
    (target ?? dialog.current)?.focus();
  }, [active?.kind, visible]);

  if (!view || typeof document === "undefined") return null;
  return createPortal(
    <div className="eo-upm-overlay" data-kind={view.kind} data-exiting={exiting ? "" : undefined}
      style={pad ? { paddingTop: pad.top, paddingRight: pad.right, paddingBottom: pad.bottom, paddingLeft: pad.left } : undefined}
      onClick={() => { if (active?.closable) active.onClose(); }}>
      <div ref={dialog} role="dialog" aria-modal="true" aria-labelledby={titleId} aria-describedby={subId}
        tabIndex={-1} inert={exiting} className="eo-upm" data-tone={view.tone} data-kind={view.kind} data-variant={view.variant} data-testid={view.testId} onClick={(event) => event.stopPropagation()}>
        <header className="eo-upm-head">
          <span className="eo-upm-icon" aria-hidden="true">{view.icon}</span>
          <div className="min-w-0 flex-1"><h2 id={titleId} className="eo-upm-title">{view.title}</h2><p id={subId} className="eo-upm-sub">{view.subtitle}</p></div>
          <span className="eo-upm-status"><StatusIndicator tone={view.tone} size="sm" active={view.statusActive ?? false}>{view.statusLabel}</StatusIndicator></span>
          <Btn variant="quiet" size="icon" label={view.closeLabel} title={view.closeLabel} disabled={!view.closable} disabledReason="This step cannot be interrupted safely" onClick={() => { if (active?.closable) active.onClose(); }}><X className="h-4 w-4" /></Btn>
        </header>
        <div key={view.kind} className="eo-upm-body">{view.children}</div>
        <footer key={`${view.kind}-footer`} className="eo-upm-foot">{view.footer}</footer>
      </div>
    </div>, document.body,
  );
}
