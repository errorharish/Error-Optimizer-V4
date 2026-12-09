/**
 * Global scroll reveal: one IntersectionObserver + one MutationObserver for the whole app.
 * Content that starts below the fold waits hidden (opacity + `translate`, never `transform`, so
 * card tilt/hover transforms are untouched) and fades up when it scrolls into view, once.
 * The implicit root (viewport) already respects every clipping scroll container, so nested
 * catalogs, #main-content and dialogs all work with one observer.
 */
export const REVEAL_SELECTOR = [
  ".eo-opt", ".eo-card", ".eo-metric", ".eo-hwm", ".eo-quick", ".eo-nav-tile", ".eo-sum-tile",
  ".eo-stat", ".eo-check-row", ".eo-run-row", ".eo-history-row", ".eo-set-tile", ".eo-module-link",
  ".eo-apk-section", "tbody > tr", "[role='dialog'] li",
].join(",");

/** Stagger for the n-th element revealed in one batch: gaps shrink, capped (HyperFrames waterfall). */
export function revealDelay(index: number): number {
  const steps = [0, 60, 110, 150, 182, 208, 228];
  return steps[Math.min(Math.max(index, 0), steps.length - 1)] ?? 0;
}

const PENDING = "data-sr";

function motionAllowed(): boolean {
  const root = document.documentElement;
  if (root.dataset["motion"] === "reduced" || root.dataset["eoLite"] === "on") return false;
  return !window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}

export function startScrollReveal(container: HTMLElement): () => void {
  const seen = new WeakSet<Element>();
  let queued = false;

  const io = new IntersectionObserver((entries) => {
    const entering = entries.filter((e) => e.isIntersecting).map((e) => e.target as HTMLElement);
    entering.sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top);
    entering.forEach((el, i) => {
      io.unobserve(el);
      el.style.transitionDelay = `${revealDelay(i)}ms`;
      el.setAttribute(PENDING, "in");
      el.addEventListener("transitionend", () => { el.style.transitionDelay = ""; el.removeAttribute(PENDING); }, { once: true });
    });
  }, { rootMargin: "0px 0px -6% 0px", threshold: 0.01 });

  function scan() {
    queued = false;
    if (!motionAllowed()) return;
    const fold = window.innerHeight;
    container.querySelectorAll<HTMLElement>(REVEAL_SELECTOR).forEach((el) => {
      if (seen.has(el)) return;
      seen.add(el);
      // Already on screen (or inside a block that will reveal itself): leave it to the page entrance.
      if (el.parentElement?.closest(`[${PENDING}="wait"]`)) return;
      const r = el.getBoundingClientRect();
      if (r.height === 0 || r.top < fold) {
        const clip = el.closest<HTMLElement>(".eo-opt-col, [role='dialog']");
        const clipBottom = clip ? clip.getBoundingClientRect().bottom : fold;
        if (r.height === 0 || r.top < clipBottom) return;
      }
      el.setAttribute(PENDING, "wait");
      io.observe(el);
    });
  }
  const queue = () => { if (!queued) { queued = true; requestAnimationFrame(scan); } };

  const mo = new MutationObserver(queue);
  mo.observe(container, { childList: true, subtree: true });
  queue();

  return () => {
    mo.disconnect();
    io.disconnect();
    container.querySelectorAll(`[${PENDING}]`).forEach((el) => el.removeAttribute(PENDING));
  };
}
