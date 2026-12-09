import { useEffect, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";

/**
 * App-wide tooltips, matching the sidebar tip (same surface, intent delay, instant neighbour swap,
 * immediate dismissal). One document-level listener upgrades every `title` / `data-tip` element, so
 * pages need no per-control wiring. Native titles are moved to `data-eo-title` on first hover so the
 * browser tip never doubles up; icon-only controls keep their accessible name via aria-label.
 * The sidebar rail and status details keep their own tips.
 */
const INTENT_MS = 120;
const GRACE_MS = 300;
const GAP = 8;
const EDGE = 8;
const SEL = "[title]:not(svg [title]):not(title), [data-eo-title], [data-tip], [data-eo-status-tip]";
const statusDetails = new WeakMap<HTMLElement, ReactNode>();
export function registerStatusTooltip(el: HTMLElement, details: ReactNode) {
  statusDetails.set(el, details);
  return () => { statusDetails.delete(el); };
}

type Tip = { x: number; y: number; side: "top" | "bottom"; text: ReactNode; rich: boolean; instant: boolean };

function textFor(el: HTMLElement): string {
  const t = el.getAttribute("title");
  if (t !== null) {
    el.removeAttribute("title");
    if (t.trim()) {
      el.dataset["eoTitle"] = t;
      if (!el.hasAttribute("aria-label") && !el.textContent?.trim()) el.setAttribute("aria-label", t);
    }
  }
  return (el.dataset["tip"] ?? el.dataset["eoTitle"] ?? "").trim();
}

function findTrigger(target: EventTarget | null): HTMLElement | null {
  const el = (target as Element | null)?.closest?.<HTMLElement>(SEL) ?? null;
  if (!el) return null;
  // Sidebar rail and status displays own their tooltips.
  if (el.closest("[data-tip-label], .eo-st-tip, .eo-dock-tip, .eo-gtip")) return null;
  return el;
}

export function GlobalTooltip() {
  const [tip, setTip] = useState<Tip | null>(null);

  useEffect(() => {
    let timer = 0;
    let current: HTMLElement | null = null;
    let open = false;
    let closedAt = 0;

    const build = (el: HTMLElement, instant: boolean): Tip | null => {
      const details = statusDetails.get(el);
      const text = details ?? textFor(el);
      if (!text) return null;
      // A tip that only repeats the visible label adds nothing.
      const visible = (el.textContent ?? "").replace(/\s+/g, " ").trim().toLowerCase();
      if (typeof text === "string" && visible && visible === text.toLowerCase()) return null;
      const r = el.getBoundingClientRect();
      if (!r.width && !r.height) return null;
      const side = r.top > 48 ? "top" : "bottom";
      const half = details ? Math.min(140, (window.innerWidth - EDGE * 2) / 2) : 130;
      const x = Math.min(Math.max(EDGE + half, r.left + r.width / 2), window.innerWidth - EDGE - half);
      const y = side === "top" ? r.top - GAP : r.bottom + GAP;
      return { x, y, side, text, rich: Boolean(details), instant };
    };
    const show = (el: HTMLElement, instant: boolean) => {
      const next = build(el, instant);
      open = next !== null;
      setTip(next);
    };
    const hide = () => {
      window.clearTimeout(timer);
      if (open) closedAt = performance.now();
      open = false;
      current = null;
      setTip(null);
    };
    const onOver = (e: PointerEvent) => {
      if (e.pointerType === "touch") return;
      const el = findTrigger(e.target);
      if (el === current) return;
      if (!el) {
        if (current) hide();
        return;
      }
      textFor(el); // strip the native title immediately
      current = el;
      window.clearTimeout(timer);
      if (open || performance.now() - closedAt < GRACE_MS) show(el, true);
      else timer = window.setTimeout(() => current === el && show(el, false), INTENT_MS);
    };
    const onOut = (e: PointerEvent) => {
      if (!current) return;
      const to = e.relatedTarget as Node | null;
      if (to && current.contains(to)) return;
      if (to && findTrigger(to)) return; // onOver swaps to the neighbour
      hide();
    };
    const onFocus = (e: FocusEvent) => {
      const el = findTrigger(e.target);
      if (!el || !(e.target as Element).matches(":focus-visible")) return;
      current = el;
      window.clearTimeout(timer);
      show(el, true);
    };
    const onKey = (e: KeyboardEvent) => e.key === "Escape" && hide();

    document.addEventListener("pointerover", onOver);
    document.addEventListener("pointerout", onOut);
    document.addEventListener("pointerdown", hide, true);
    document.addEventListener("scroll", hide, { capture: true, passive: true });
    document.addEventListener("focusin", onFocus);
    document.addEventListener("focusout", hide);
    document.addEventListener("keydown", onKey);
    window.addEventListener("blur", hide);
    window.addEventListener("resize", hide);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener("pointerover", onOver);
      document.removeEventListener("pointerout", onOut);
      document.removeEventListener("pointerdown", hide, true);
      document.removeEventListener("scroll", hide, { capture: true });
      document.removeEventListener("focusin", onFocus);
      document.removeEventListener("focusout", hide);
      document.removeEventListener("keydown", onKey);
      window.removeEventListener("blur", hide);
      window.removeEventListener("resize", hide);
    };
  }, []);

  if (!tip || typeof document === "undefined") return null;
  return createPortal(
    <div
      className="eo-dock-tip eo-gtip"
      role="tooltip"
      data-side={tip.side}
      data-instant={tip.instant ? "" : undefined}
      data-rich={tip.rich || undefined}
      style={{ left: tip.x, top: tip.y }}
    >
      <div className="eo-dock-tip-body">
        {tip.rich ? <div className="eo-status-details">{tip.text}</div> : <span>{tip.text}</span>}
      </div>
    </div>,
    document.body,
  );
}
