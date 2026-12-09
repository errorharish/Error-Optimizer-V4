/**
 * Global scroll-edge fade: one controller for every vertical scroll container in the app.
 * It only tags containers with `data-sf` ("top", "bottom", "top bottom" or "") and the
 * styles.css "Scroll edge fade" block draws a CSS mask from that — purely visual, no overlay,
 * no layout change, no pointer interception. Updates are batched into one rAF per frame.
 */
export const SF_ATTR = "data-sf";
/** Pixels of slack before an edge counts as "more content". */
const EPS = 2;
/** Containers shorter than this never fade (dropdowns, small inputs). */
export const SF_MIN_HEIGHT = 96;

/** Which edges should fade, from a container's scroll metrics. */
export function edgeState(scrollTop: number, scrollHeight: number, clientHeight: number): "" | "top" | "bottom" | "top bottom" {
  if (scrollHeight - clientHeight <= EPS) return "";
  const top = scrollTop > EPS;
  const bottom = scrollTop + clientHeight < scrollHeight - EPS;
  return top && bottom ? "top bottom" : top ? "top" : bottom ? "bottom" : "";
}

const SKIP = "textarea, select, input, [data-sf-off], .eo-upm-overlay, .eo-scroll-fade-x";

function isVerticalScroller(el: HTMLElement): boolean {
  if (el.scrollHeight - el.clientHeight <= EPS || el.clientHeight < SF_MIN_HEIGHT) return false;
  if (el.matches(SKIP)) return false;
  const oy = getComputedStyle(el).overflowY;
  return oy === "auto" || oy === "scroll" || oy === "overlay";
}

export function startScrollEdgeFade(root: HTMLElement = document.body): () => void {
  const tracked = new Set<HTMLElement>();
  const dirty = new Set<HTMLElement>();
  let frame = 0;
  let discoverQueued = false;
  let lastDiscover = 0;

  const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver((entries) => {
    entries.forEach((e) => dirty.add(e.target as HTMLElement));
    queueDiscover();
    schedule();
  }) : null;

  function apply(el: HTMLElement) {
    if (!el.isConnected) { tracked.delete(el); ro?.unobserve(el); return; }
    const next = edgeState(el.scrollTop, el.scrollHeight, el.clientHeight);
    if (el.getAttribute(SF_ATTR) !== next) el.setAttribute(SF_ATTR, next);
    // Short boxes get a smaller fade so their edge rows stay usable.
    const small = el.clientHeight < 240;
    if (small !== el.hasAttribute("data-sf-small")) el.toggleAttribute("data-sf-small", small);
  }

  function flush() {
    frame = 0;
    dirty.forEach(apply);
    dirty.clear();
  }
  function schedule() { if (!frame) frame = requestAnimationFrame(flush); }

  function track(el: HTMLElement) {
    if (tracked.has(el)) return;
    tracked.add(el);
    ro?.observe(el);
    // Content size changes inside a scroller don't resize the scroller itself.
    const child = el.firstElementChild;
    if (child) ro?.observe(child);
    dirty.add(el);
  }

  function discover() {
    discoverQueued = false;
    lastDiscover = performance.now();
    root.querySelectorAll<HTMLElement>("*").forEach((el) => {
      if (tracked.has(el)) return;
      if (isVerticalScroller(el)) track(el);
    });
    // Containers that stopped overflowing lose their fade; watch each one's current content.
    tracked.forEach((el) => { dirty.add(el); const c = el.firstElementChild; if (c) ro?.observe(c); });
    schedule();
  }
  function queueDiscover() {
    if (discoverQueued) return;
    discoverQueued = true;
    const wait = Math.max(0, 250 - (performance.now() - lastDiscover));
    window.setTimeout(() => requestAnimationFrame(discover), wait);
  }

  // Scroll does not bubble; one capture listener sees every container.
  const onScroll = (e: Event) => {
    const t = e.target;
    if (!(t instanceof HTMLElement)) return;
    if (!tracked.has(t)) { if (isVerticalScroller(t)) track(t); else return; }
    dirty.add(t);
    schedule();
  };
  // A ResizeObserver on a scroller's own child is gone when that child is replaced.
  const mo = new MutationObserver(() => queueDiscover());

  document.addEventListener("scroll", onScroll, { capture: true, passive: true });
  window.addEventListener("resize", queueDiscover);
  mo.observe(root, { childList: true, subtree: true });
  discover();

  return () => {
    document.removeEventListener("scroll", onScroll, { capture: true });
    window.removeEventListener("resize", queueDiscover);
    mo.disconnect();
    ro?.disconnect();
    if (frame) cancelAnimationFrame(frame);
    tracked.forEach((el) => { el.removeAttribute(SF_ATTR); el.removeAttribute("data-sf-small"); });
    tracked.clear();
  };
}
