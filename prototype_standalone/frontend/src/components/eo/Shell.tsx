import { FluidBackground } from "@/components/eo/FluidBackground";
import { startScrollReveal } from "@/lib/eo/scrollReveal";
import { startScrollEdgeFade } from "@/lib/eo/scrollEdgeFade";
import { GlobalTooltip } from "./GlobalTooltip";
import { isDesktopApp, minimizeWindow, closeWindow, dragWindow } from "@/lib/eo/nativeBridge";
import { Link, useLocation, useNavigate, useRouter } from "@tanstack/react-router";
import { Circle, Zap } from "lucide-react";
import { ICONS } from "./icons";
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { cn } from "@/lib/utils";
import { Btn, Modal, btnProps } from "./kit";
import { getAppPrefs, setAppPrefs, useAppPrefs } from "./appPrefsStore";
import { restoreTarget } from "@/lib/eo/appPrefs";
import { AutoChip } from "./AutoChip";
import { GlobalServiceStatus } from "./ServiceStatus";
import { SmartSearch } from "./SmartSearch";
import { ProfileMenu } from "./ProfileMenu";
import { createPortal } from "react-dom";
import { initTheme, onThemePersistFailure } from "./themeStore";
import { toast } from "sonner";
import { warmPageModules } from "./pageMap";
import { useAutoOptimizeBoot } from "./autoOptimizeStore";
import { PAGES, dockSlugFor, hrefFor, pageBySlug } from "@/lib/eo/registry";

function Icon({ name, className }: { name: string; className?: string }) {
  const C = ICONS[name] ?? Circle;
  return <C aria-hidden="true" className={className} />;
}

const DOCK_LABEL: Record<string, string> = {
  Dashboard: "DASHBOARD",
  InputOptimizer: "INPUT",
  SystemInfo: "SYSTEM",
  RegistryTweak: "REGISTRY",
  RegistryValues: "VALUES",
  StartupManager: "STARTUP",
  Network: "NETWORK",
  Storage: "STORAGE",
  Tools: "TOOLS",
  Apex: "APEX OPTIMIZATION",
  Debloat: "DEBLOAT",
  EmulatorDebloater: "EMULATOR DEBLOATER",
  BiosSafe: "BIOS",
  CoreOptimization: "CORE",
  AiOptimization: "AI",
  BackupRestore: "BACKUP",
  Settings: "SETTINGS",
  About: "ABOUT",
};


type Box = { x: number; y: number; w: number; h: number } | null;

/** Measures the item marked data-active="true" inside the nav so one shared indicator
 *  slides between items instead of each item painting its own. A ResizeObserver keeps it
 *  glued to the item while the dock collapses/expands or the window resizes. */
function useActiveBox(deps: unknown[]) {
  const ref = useRef<HTMLElement>(null);
  const [box, setBox] = useState<Box>(null);
  const measure = useCallback(() => {
    const el = ref.current?.querySelector<HTMLElement>('[data-active="true"]');
    setBox((prev) => {
      if (!el) return null;
      const next = { x: el.offsetLeft, y: el.offsetTop, w: el.offsetWidth, h: el.offsetHeight };
      return prev &&
        prev.x === next.x &&
        prev.y === next.y &&
        prev.w === next.w &&
        prev.h === next.h
        ? prev
        : next;
    });
  }, []);
  useEffect(() => {
    measure();
    const nav = ref.current;
    if (!nav) return;
    const active = nav.querySelector<HTMLElement>('[data-active="true"]');
    if (active && nav.scrollHeight > nav.clientHeight) {
      const reduce = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
      active.scrollIntoView({ block: "nearest", behavior: reduce ? "auto" : "smooth" });
    }
    const ro = new ResizeObserver(measure);
    ro.observe(nav);
    nav.querySelectorAll(".eo-nav-item").forEach((n) => ro.observe(n));
    return () => ro.disconnect();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, deps);
  return { ref, box };
}

export function Shell({ children }: { children: ReactNode }) {
  const loc = useLocation();
  const navigate = useNavigate();
  useAutoOptimizeBoot();
  const slug = loc.pathname.replace(/^\//, "");
  const page = pageBySlug(slug);
  const isBlueprint = slug === "blueprint";
  const dock = PAGES.filter((p) => p.inDock).map((p) => ({
    slug: p.slug,
    key: p.routeKey,
    title: p.title,
    tooltip: p.tooltip,
    icon: p.icon,
    label: DOCK_LABEL[p.routeKey] ?? p.title,
    group: String(p.dockGroup ?? 0),
  }));
  // The dock expands on hover/keyboard focus and collapses when the pointer genuinely leaves.
  const [collapsed, setCollapsed] = useState(true);
  const dockRef = useRef<HTMLDivElement>(null);
  // While the dock width animates, the indicator tracks the item frame by frame.
  const [resizing, setResizing] = useState(false);
  const resizeTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const leaveTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const suppressTap = useRef(false);
  const setDock = (next: boolean) => {
    clearTimeout(leaveTimer.current);
    setCollapsed((c) => {
      if (c === next) return c;
      setResizing(true);
      clearTimeout(resizeTimer.current);
      resizeTimer.current = setTimeout(() => setResizing(false), 360);
      return next;
    });
  };
  const expandDock = () => setDock(false);
  // A short grace period absorbs boundary jitter so rapid edge crossings never flicker.
  const scheduleCollapse = () => {
    clearTimeout(leaveTimer.current);
    leaveTimer.current = setTimeout(() => {
      // Keyboard users keep the dock open while focus is inside it.
      if (dockRef.current?.querySelector(":focus-visible")) return;
      setDock(true);
    }, 120);
  };
  // Touch: first tap on the collapsed dock expands it; tapping outside collapses it.
  useEffect(() => {
    if (collapsed) return;
    const onDown = (e: PointerEvent) => {
      if (e.pointerType !== "mouse" && !dockRef.current?.contains(e.target as Node)) setDock(true);
    };
    document.addEventListener("pointerdown", onDown);
    return () => document.removeEventListener("pointerdown", onDown);
  }, [collapsed]);
  useEffect(() => () => clearTimeout(leaveTimer.current), []);
  useEffect(() => () => clearTimeout(resizeTimer.current), []);
  // The indicator starts sliding the moment an item is clicked, not when the page finishes
  // loading; it falls back to the real route once navigation resolves (or is cancelled).
  const router = useRouter();
  const [target, setTarget] = useState<string | null>(null);
  useEffect(() => setTarget(null), [slug]);
  // After navigating from outside the dock (e.g. the User Profile menu), collapse it unless the
  // pointer or focus is still inside it.
  useEffect(() => {
    const el = dockRef.current;
    if (!el || el.matches(":hover") || el.contains(document.activeElement)) return;
    setDock(true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [slug]);
  useEffect(() => router.subscribe("onResolved", () => setTarget(null)), [router]);
  const visualSlug = target ?? dockSlugFor(slug);
  const dockBox = useActiveBox([visualSlug, collapsed]);
  useEffect(() => {
    onThemePersistFailure(() => toast.error("Theme not saved on this device", { description: "It stays applied for this session." }));
    initTheme();
    return () => onThemePersistFailure(null);
  }, []);
  // General → Remember last opened page: reopen it once at startup, then keep it current.
  const restored = useRef(false);
  useEffect(() => {
    if (!restored.current) {
      restored.current = true;
      const to = restoreTarget(slug, getAppPrefs(), (s) => !!pageBySlug(s));
      if (to) {
        void navigate({ to: "/$page", params: { page: to } });
        return;
      }
    }
    if (slug === "" || pageBySlug(slug)) setAppPrefs({ lastPage: slug });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [slug]);
  // General → Ask before closing.
  const prefs = useAppPrefs();
  const [confirmClose, setConfirmClose] = useState(false);
  const requestClose = () => (prefs.confirmExit ? setConfirmClose(true) : closeWindow());
  // The shell mounts: warm background page modules for instant route transitions.
  useEffect(() => {
    warmPageModules();
  }, []);

  // One app-wide scroll reveal for page content and dialogs (src/lib/eo/scrollReveal.ts).
  useEffect(() => startScrollReveal(document.body), []);
  useEffect(() => startScrollEdgeFade(document.body), []);

  return (
    <div className="relative isolate flex h-screen flex-col overflow-hidden">
      <FluidBackground />
      <Modal
        open={confirmClose}
        onClose={() => setConfirmClose(false)}
        title="Close ERROR OPTIMIZER?"
        tone="warning"
        width="max-w-sm"
        footer={
          <>
            <Btn onClick={() => setConfirmClose(false)}>Cancel</Btn>
            <Btn variant="danger" onClick={() => { setConfirmClose(false); closeWindow(); }}>Close</Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">You can turn this question off in Settings → General.</p>
      </Modal>
      <a
        href="#main-content"
        className="eo-skip"
        onClick={(e) => {
          e.preventDefault();
          const el = document.getElementById("main-content");
          el?.scrollIntoView({ behavior: "smooth" });
          el?.focus();
        }}
      >
        Skip to page content
      </a>
      {/* ── Compact title bar (42px) ── */}
      <header
        className="eo-shell-header relative z-(--z-float) flex shrink-0 items-center justify-between px-3 select-none"
        style={{ WebkitAppRegion: "drag" } as React.CSSProperties}
        onMouseDown={(e) => {
          if (
            e.button === 0 &&
            !(e.target as HTMLElement).closest("button, a, input, select, [data-no-drag]")
          ) {
            dragWindow();
          }
        }}
      >
        {/* Global Smart Search: one shared search across all pages. */}
        <div
          className="eo-ss-slot"
          data-no-drag="true"
          style={{ WebkitAppRegion: "no-drag" } as React.CSSProperties}
        >
          <SmartSearch />
        </div>
        <div
          className="eo-nav-status-card"
          data-no-drag="true"
          style={{ WebkitAppRegion: "no-drag" } as React.CSSProperties}
        >
          <AutoChip />
          <GlobalServiceStatus />
          {isDesktopApp() && (
            <div className="flex h-7 items-center gap-1 pl-2 border-l border-border/40">
              <button
                type="button"
                onClick={minimizeWindow}
                {...btnProps("quiet", "icon-sm")}
                className="eo-btn eo-win-btn inline-flex h-7 w-7 items-center justify-center p-0 leading-none"
                aria-label="Minimize"
                title="Minimize"
              >
                ─
              </button>
              <button
                type="button"
                onClick={requestClose}
                {...btnProps("quiet", "icon-sm")}
                className="eo-btn eo-win-btn inline-flex h-7 w-7 items-center justify-center p-0 leading-none"
                data-window="close"
                aria-label="Close"
                title="Close"
              >
                ✕
              </button>
            </div>
          )}
        </div>
      </header>

      <div className="eo-shell-workspace flex min-h-0 flex-1">
        {/* A fixed compact rail reserves space; expansion floats over content without resizing it. */}
        {
          <div
            id="eo-navigation-dock"
            ref={dockRef}
            className="eo-dock flex flex-col"
            data-collapsed={collapsed}
            onPointerEnter={(e) => {
              if (e.pointerType === "mouse") expandDock();
            }}
            onPointerLeave={(e) => {
              if (e.pointerType === "mouse") scheduleCollapse();
            }}
            onPointerDownCapture={(e) => {
              if (e.pointerType !== "mouse" && collapsed) {
                suppressTap.current = true;
                expandDock();
              }
            }}
            onClickCapture={(e) => {
              if (suppressTap.current) {
                suppressTap.current = false;
                e.preventDefault();
                e.stopPropagation();
              }
            }}
            onFocus={expandDock}
            onBlur={(e) => {
              if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setDock(true);
            }}
            data-resizing={resizing ? "true" : undefined}
          >
            <Link to="/" className="eo-dock-logo" aria-label="ERROR OPTIMIZER — Dashboard" data-tip-label="ERROR OPTIMIZER">
              <span className="eo-logo-mark" aria-hidden="true">
                <Zap className="h-3.5 w-3.5" />
              </span>
              <span className="eo-dock-logo-text">
                <span className="eo-shell-brand">ERROR OPTIMIZER</span>
                <span className="eo-logo-edition">V4 · Professional</span>
              </span>
            </Link>
            <nav
              ref={dockBox.ref}
              aria-label="Navigation pages"
              data-suite="V4"
              className="eo-dock-nav eo-scroll-fade relative flex min-h-0 flex-1 flex-col items-center overflow-y-auto"
            >
              {dockBox.box && (
                <span
                  aria-hidden="true"
                  className="eo-dock-indicator"
                  style={{
                    transform: `translate(${dockBox.box.x}px, ${dockBox.box.y}px)`,
                    width: dockBox.box.w,
                    height: dockBox.box.h,
                  }}
                />
              )}
              {dock.map((p, i) => {
                const active = slug === p.slug;
                return (
                    <Link
                      key={p.key}
                      to={hrefFor(p.slug) as never}
                      data-tip-label={p.label}
                      data-tip-text={p.tooltip}
                      aria-label={p.title}
                      aria-current={active ? "page" : visualSlug === p.slug ? "true" : undefined}
                      data-active={visualSlug === p.slug ? "true" : undefined}
                      onClick={(e) => {
                        if (
                          e.button === 0 &&
                          !e.metaKey &&
                          !e.ctrlKey &&
                          !e.shiftKey &&
                          !e.altKey
                        ) {
                          setTarget(p.slug);
                        }
                      }}
                      style={{ "--i": i } as React.CSSProperties}
                      className="eo-nav-item eo-dock-enter relative flex shrink-0 items-center rounded-lg"
                    >
                      <Icon name={p.icon} className="h-4 w-4" />
                      <span className="eo-nav-label font-semibold">{p.label}</span>
                    </Link>
                );
              })}
            </nav>
            <DockTooltip navRef={dockBox.ref} collapsed={collapsed} />
            <GlobalTooltip />
            <ProfileMenu />
          </div>
        }

        <main
          id="main-content"
          tabIndex={-1}
          className="min-w-0 flex-1 overflow-y-auto outline-none"
        >
          <div key={loc.pathname} className="eo-page-content eo-enter mx-auto max-w-[1440px]">
            {children}
          </div>
        </main>
      </div>
    </div>
  );
}

/**
 * Sidebar tooltips. Native `title` tips wait ~1s and flicker between items, so the dock uses one
 * portaled tip driven by event delegation (no Shell re-render). The first tip waits a short intent
 * delay so sweeping past the rail shows nothing; once one is visible, neighbours swap instantly
 * without animation. Keyboard focus shows it immediately. Expanded labels only show the extra
 * description, never a duplicate of the visible label.
 */
const TIP_INTENT_MS = 120;
const TIP_GRACE_MS = 300;

function DockTooltip({
  navRef,
  collapsed,
}: {
  navRef: React.RefObject<HTMLElement | null>;
  collapsed: boolean;
}) {
  const [tip, setTip] = useState<{ x: number; y: number; label: string; text: string; instant: boolean } | null>(
    null,
  );
  const collapsedRef = useRef(collapsed);
  collapsedRef.current = collapsed;

  useEffect(() => {
    setTip(null);
  }, [collapsed]);

  useEffect(() => {
    const nav = navRef.current;
    if (!nav) return;
    let timer = 0;
    let current: HTMLElement | null = null;
    let open = false;
    let closedAt = 0;

    const build = (el: HTMLElement, instant: boolean) => {
      const label = el.dataset["tipLabel"] ?? "";
      const text = el.dataset["tipText"] ?? "";
      const showLabel = collapsedRef.current;
      const extra = text && text.toLowerCase() !== label.toLowerCase() ? text : "";
      if (!showLabel && !extra) return null;
      const r = el.getBoundingClientRect();
      return { x: r.right + 10, y: r.top + r.height / 2, label: showLabel ? label : "", text: extra, instant };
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
      const el = (e.target as Element | null)?.closest<HTMLElement>("[data-tip-label]");
      if (!el || el === current) return;
      current = el;
      window.clearTimeout(timer);
      if (open || performance.now() - closedAt < TIP_GRACE_MS) show(el, true);
      else timer = window.setTimeout(() => show(el, false), TIP_INTENT_MS);
    };
    const onOut = (e: PointerEvent) => {
      const to = e.relatedTarget as Node | null;
      if (to && nav.contains(to) && (to as Element).closest?.("[data-tip-label]")) return;
      hide();
    };
    const onFocus = (e: FocusEvent) => {
      const el = (e.target as Element | null)?.closest<HTMLElement>("[data-tip-label]");
      if (!el || !el.matches(":focus-visible")) return;
      current = el;
      window.clearTimeout(timer);
      show(el, true);
    };
    nav.addEventListener("pointerover", onOver);
    nav.addEventListener("pointerout", onOut);
    nav.addEventListener("pointerdown", hide);
    nav.addEventListener("scroll", hide, { passive: true });
    nav.addEventListener("focusin", onFocus);
    nav.addEventListener("focusout", hide);
    window.addEventListener("blur", hide);
    return () => {
      window.clearTimeout(timer);
      nav.removeEventListener("pointerover", onOver);
      nav.removeEventListener("pointerout", onOut);
      nav.removeEventListener("pointerdown", hide);
      nav.removeEventListener("scroll", hide);
      nav.removeEventListener("focusin", onFocus);
      nav.removeEventListener("focusout", hide);
      window.removeEventListener("blur", hide);
    };
  }, [navRef]);

  if (!tip || typeof document === "undefined") return null;
  return createPortal(
    <div
      className="eo-dock-tip"
      role="tooltip"
      data-instant={tip.instant ? "" : undefined}
      style={{ left: tip.x, top: tip.y }}
    >
      <div className="eo-dock-tip-body">
        {tip.label && <strong>{tip.label}</strong>}
        {tip.text && <span>{tip.text}</span>}
      </div>
    </div>,
    document.body,
  );
}
