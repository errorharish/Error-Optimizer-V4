import { useDeferredValue, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Link, useNavigate, useRouterState } from "@tanstack/react-router";
import {
  Activity,
  LayoutDashboard,
  Cpu,
  Zap,
  SlidersHorizontal,
  Rocket,
  HardDrive,
  Wrench,
  Network,
  MonitorSmartphone,
  BrainCircuit,
  ArchiveRestore,
  Settings,
  ShieldCheck,
  ChevronRight,
  Search,
  ArrowUpRight,
  Command,
  Pause,
  Play,
  Minus,
  X,
} from "lucide-react";
import { postHostFireAndForget } from "@/lib/eo/hostRpc";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { useDemo, RunButton, isOptimization, useTelemetry, type Job } from "./engine";
import { createHealthReport, type Operation, type Risk } from "@/lib/demo";
export const navigation = [
  { name: "Dashboard", path: "/dashboard", icon: LayoutDashboard },
  { name: "System Telemetry", path: "/telemetry", icon: Activity },
  { name: "NEXUS", path: "/nexus", icon: Zap },
  { name: "Registry Values", path: "/registry", icon: SlidersHorizontal },
  { name: "Startup Manager", path: "/startup", icon: Rocket },
  { name: "Storage Optimizer", path: "/storage", icon: HardDrive },
  { name: "Tools", path: "/tools", icon: Wrench },
  { name: "System Utilities", path: "/utilities", icon: Network },
  { name: "Emulator Debloater", path: "/emulator", icon: MonitorSmartphone },
  { name: "AI Optimization", path: "/ai", icon: BrainCircuit },
  { name: "Backup", path: "/backup", icon: ArchiveRestore },
  { name: "Settings", path: "/settings", icon: Settings },
] as const;
const navigationGroups = [
  { label: "WORKSPACE", items: navigation.slice(0, 2) },
  { label: "OPTIMIZATION", items: navigation.slice(2, 10) },
  { label: "MANAGEMENT", items: navigation.slice(10) },
];
export function Logo() {
  return (
    <div className="logo-mark">
      <img src="./app-logo.png" alt="ERROR OPTIMIZER V4" className="brand-logo-img" />
    </div>
  );
}
export function Shell({ children }: { children: ReactNode }) {
  const path = useRouterState({ select: (s) => s.location.pathname });
  const navigate = useNavigate();
  const { hydrated, state, desktop } = useDemo();
  const [query, setQuery] = useState("");
  const deferredQuery = useDeferredValue(query);
  const [searchOpen, setSearchOpen] = useState(false);
  const [activeIdx, setActiveIdx] = useState(0);
  const searchRef = useRef<HTMLInputElement>(null);
  const searchWrapRef = useRef<HTMLDivElement>(null);
  const light = !!state.settings["themeLight"];
  const neutral = !!state.settings["accentNeutral"];
  const sage = !neutral && !!state.settings["accentSage"];
  const still = state.settings["Animations & Motions"] === false;
  // Applied to <html> so dialogs and dropdowns, which render outside the shell, match too.
  useEffect(() => {
    const root = document.documentElement.classList;
    root.toggle("light-theme", light);
    root.toggle("accent-neutral", neutral);
    root.toggle("accent-sage", sage);
    root.toggle("no-motion", still);
  }, [light, neutral, sage, still]);
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setSearchOpen(true);
        searchRef.current?.focus();
      }
    };
    const onPointerDown = (event: MouseEvent) => {
      if (searchWrapRef.current && !searchWrapRef.current.contains(event.target as Node)) {
        setSearchOpen(false);
      }
    };
    window.addEventListener("keydown", onKey);
    document.addEventListener("mousedown", onPointerDown);
    return () => {
      window.removeEventListener("keydown", onKey);
      document.removeEventListener("mousedown", onPointerDown);
    };
  }, []);
  const trimmedQuery = deferredQuery.trim().toLowerCase();
  const searchMatches = useMemo(
    () => (trimmedQuery ? navigation.filter((n) => n.name.toLowerCase().includes(trimmedQuery)) : []),
    [trimmedQuery],
  );
  const current = navigation.find((n) => n.path === path)?.name ?? "Dashboard";
  return (
    <div className="app-shell">
      <aside className="sidebar">
        <div className="brand">
          <Logo />
          <div>
            <b>ERROR OPTIMIZER</b>
            <span>
              V4 <i>PRO</i>
            </span>
          </div>
        </div>
        <nav aria-label="Primary navigation">
          {navigationGroups.map((group) => (
            <div className="nav-group" key={group.label}>
              <div className="sidebar-label">{group.label}</div>
              {group.items.map((n) => (
                <Link
                  key={n.path}
                  to={n.path}
                  className={path === n.path ? "nav-item active" : "nav-item"}
                  aria-current={path === n.path ? "page" : undefined}
                >
                  <n.icon size={17} />
                  <span>{n.name}</span>
                  {n.name === "NEXUS" && <span className="nav-count">14</span>}
                </Link>
              ))}
            </div>
          ))}
        </nav>
        <div className="sidebar-bottom">
          <div className="sidebar-version">
            <span>Version 4.0.0</span>
            <span className="sidebar-channel">Stable</span>
          </div>
        </div>
      </aside>
      <div className="workspace">
        <header
          className="topbar"
          onMouseDown={(e) => {
            if (!desktop.isDesktop || e.button !== 0) return;
            const target = e.target as HTMLElement | null;
            if (target?.closest("button, a, input, select, textarea, kbd, .search-results, [role='button']")) {
              return;
            }
            postHostFireAndForget("window:drag");
          }}
        >
          <div className="crumb">
            <MonitorSmartphone size={16} />
            <span>Workspace</span>
            <ChevronRight size={13} />
            <b>{current}</b>
          </div>
          <div className="topbar-right">
            <div className="global-search" ref={searchWrapRef}>
              <Search size={14} />
              <input
                ref={searchRef}
                onFocus={() => setSearchOpen(true)}
                onKeyDown={(e) => {
                  if (e.key === "Escape") {
                    setQuery("");
                    setSearchOpen(false);
                    setActiveIdx(0);
                    searchRef.current?.blur();
                  } else if (e.key === "ArrowDown" && searchMatches.length > 0) {
                    e.preventDefault();
                    setActiveIdx((i) => (i + 1) % searchMatches.length);
                  } else if (e.key === "ArrowUp" && searchMatches.length > 0) {
                    e.preventDefault();
                    setActiveIdx((i) => (i - 1 + searchMatches.length) % searchMatches.length);
                  } else if (e.key === "Enter" && searchMatches.length > 0) {
                    e.preventDefault();
                    const picked = searchMatches[Math.min(activeIdx, searchMatches.length - 1)];
                    if (picked) {
                      void navigate({ to: picked.path });
                      setQuery("");
                      setSearchOpen(false);
                      setActiveIdx(0);
                    }
                  }
                }}
                aria-label="Search pages"
                placeholder="Search anything..."
                value={query}
                onChange={(e) => {
                  setQuery(e.target.value);
                  setSearchOpen(true);
                  setActiveIdx(0);
                }}
              />
              <kbd>Ctrl K</kbd>
              {searchOpen && trimmedQuery && (
                <div className="search-results">
                  {searchMatches.map((n, idx) => (
                    <Link
                      key={n.path}
                      to={n.path}
                      aria-current={idx === activeIdx ? "true" : undefined}
                      onClick={() => {
                        setQuery("");
                        setSearchOpen(false);
                        setActiveIdx(0);
                      }}
                    >
                      {n.name}
                      <ChevronRight size={14} />
                    </Link>
                  ))}
                  {!searchMatches.length && <p>No matching pages</p>}
                </div>
              )}
            </div>
            <span className="demo-badge">
              <span className="status-dot" />
              {desktop.isDesktop
                ? desktop.connection.serviceConnected
                  ? "Windows service connected"
                  : desktop.connection.hostConnected
                    ? "In-process engine active"
                    : "Connecting…"
                : "Demo Mode"}
            </span>
            <Link
              to="/settings"
              aria-label="Open Settings"
              title="Settings"
              className="header-settings"
            >
              <Settings size={18} aria-hidden="true" />
            </Link>
            {desktop.isDesktop && (
              <div className="win-controls" aria-label="Window controls">
                <span className="win-ctrl-divider" aria-hidden="true" />
                <button
                  type="button"
                  className="win-ctrl-btn"
                  aria-label="Minimize"
                  title="Minimize"
                  onClick={() => postHostFireAndForget("window:minimize")}
                >
                  <Minus size={16} strokeWidth={2} aria-hidden="true" />
                </button>
                <button
                  type="button"
                  className="win-ctrl-btn close"
                  aria-label="Close"
                  title="Close"
                  onClick={() => postHostFireAndForget("window:close")}
                >
                  <X size={16} strokeWidth={2} aria-hidden="true" />
                </button>
              </div>
            )}
          </div>
        </header>
        <main>
          {hydrated && (
            <span className="sr-only" data-testid="demo-ready">
              Demo ready
            </span>
          )}
          {children}
          <footer>
            <span>
              <ShieldCheck size={13} />{" "}
              {desktop.isDesktop
                ? "Windows backend connected · SafetyKernel & transactional backup active."
                : "All operations are simulated. Your PC is never modified."}
            </span>
            <span>
              ERROR OPTIMIZER V4 <span className="footer-dot">•</span> Built for better performance
            </span>
          </footer>
        </main>
      </div>
    </div>
  );
}
export function PageHeader({
  title,
  subtitle,
  eyebrow = "YOUR SYSTEM, AT ITS BEST",
  children,
}: {
  title: string;
  subtitle: string;
  eyebrow?: string;
  children?: ReactNode;
}) {
  return (
    <div className="page-header">
      <div>
        <span className="eyebrow">{eyebrow}</span>
        <h1>{title}</h1>
        <p>{subtitle}</p>
      </div>
      <div className="actions">{children}</div>
    </div>
  );
}
export function Card({
  title,
  icon,
  children,
  extra,
  className = "",
}: {
  title?: ReactNode;
  icon?: ReactNode;
  children: ReactNode;
  extra?: ReactNode;
  className?: string;
}) {
  return (
    <section className={`panel ${className}`}>
      {title && (
        <div className="panel-heading">
          <h2>
            {icon}
            {title}
          </h2>
          {extra}
        </div>
      )}
      {children}
    </section>
  );
}
export function Badge({ risk }: { risk: Risk }) {
  return <span className={`risk risk-${risk.toLowerCase()}`}>{risk} risk</span>;
}
export function Choice({
  label,
  value,
  options,
  onChange,
  placeholder,
  disabled = false,
}: {
  label: string;
  value: string;
  options: string[];
  onChange: (value: string) => void;
  placeholder?: string;
  disabled?: boolean;
}) {
  return (
    <div className="choice">
      <label>{label}</label>
      <Select value={value} onValueChange={onChange} disabled={disabled}>
        <SelectTrigger aria-label={label}>
          <SelectValue placeholder={placeholder} />
        </SelectTrigger>
        <SelectContent>
          {options.map((o) => (
            <SelectItem key={o} value={o}>
              {o}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </div>
  );
}
export function Toggle({
  label,
  checked,
  onChange,
  disabled = false,
}: {
  label: string;
  checked: boolean;
  onChange: () => void;
  disabled?: boolean;
}) {
  return (
    <button
      // Without this, a switch inside a settings form would submit it.
      type="button"
      role="switch"
      aria-label={label}
      aria-checked={checked}
      disabled={disabled}
      className={`toggle ${checked ? "on" : ""}`}
      onClick={onChange}
    >
      <span />
    </button>
  );
}
export function SearchField({
  value,
  onChange,
  placeholder = "Search inventory...",
}: {
  value: string;
  onChange: (s: string) => void;
  placeholder?: string;
}) {
  return (
    <div className="search-field">
      <Search size={15} />
      <input
        aria-label={placeholder}
        placeholder={placeholder}
        value={value}
        onChange={(e) => onChange(e.target.value)}
      />
    </div>
  );
}
export function OperationCard({
  op,
  done,
  showRisk = false,
  payload,
  onResult,
}: {
  op: Operation;
  done?: () => void;
  showRisk?: boolean;
  payload?: unknown;
  onResult?: (res: unknown) => void;
}) {
  return (
    <Card className={`operation-card ${showRisk ? "with-risk" : ""}`}>
      {showRisk && <Badge risk={op.risk} />}
      <h3>{op.name}</h3>
      <p className="operation-description">{op.description}</p>
      <RunButton
        op={op}
        {...(payload !== undefined ? { payload } : {})}
        label={
          op.id.startsWith("tool-")
            ? "Run tool"
            : op.id === "bulk-disable"
              ? "Disable packages"
              : op.id === "bulk-uninstall"
                ? "Uninstall packages"
                : "Optimize"
        }
        optimization={isOptimization(op)}
        {...(done ? { done } : {})}
        {...(onResult ? { onResult } : {})}
      />
    </Card>
  );
}
export function Catalog({
  operations,
  columns = 3,
  showRisk = false,
}: {
  operations: Operation[];
  columns?: 2 | 3;
  showRisk?: boolean;
}) {
  const [query, setQuery] = useState("");
  const [risk, setRisk] = useState("All risk levels");
  const filtered = operations.filter(
    (o) =>
      o.name.toLowerCase().includes(query.toLowerCase()) &&
      (risk === "All risk levels" || o.risk === risk),
  );
  return (
    <>
      <div className="toolbar">
        <SearchField value={query} onChange={setQuery} placeholder="Search optimizations..." />
        <Choice
          label="Risk filter"
          value={risk}
          options={["All risk levels", "Low", "Medium", "High"]}
          onChange={setRisk}
        />
        <span className="muted">{moduleCount(filtered.length)} available</span>
      </div>
      {[...new Set(filtered.map((o) => o.group))].map((group) => (
        <div key={group} className="catalog-group">
          <div className="section-label">
            {group}
            <span>{moduleCount(filtered.filter((o) => o.group === group).length)}</span>
          </div>
          <div className={`module-grid columns-${columns}`}>
            {filtered
              .filter((o) => o.group === group)
              .map((op) => (
                <OperationCard key={op.id} op={op} showRisk={showRisk} />
              ))}
          </div>
        </div>
      ))}
      {!filtered.length && <p className="empty-activity">No modules match your filters.</p>}
    </>
  );
}
const moduleCount = (n: number) => `${n} ${n === 1 ? "module" : "modules"}`;
export function Inventory({
  headers,
  rows,
  rowKeys,
}: {
  headers: string[];
  rows: ReactNode[][];
  /** Stable identity per row, so a running button stays with its row when others are added. */
  rowKeys?: string[];
}) {
  return (
    <div className="table-wrap">
      <table>
        <thead>
          <tr>
            {headers.map((h) => (
              <th key={h}>{h}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((row, i) => (
            <tr key={rowKeys?.[i] ?? i}>
              {row.map((cell, j) => (
                <td key={j}>{cell}</td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
      {!rows.length && <div className="empty-activity">No matching records.</div>}
    </div>
  );
}
/** Inline progress and outcome of a run, in a fixed place so nothing shifts. */
export function JobStatus({
  job,
  idle,
  testId,
}: {
  job: Job | undefined;
  idle: ReactNode;
  testId: string;
}) {
  return (
    <div className={`job-status ${job?.status ?? "idle"}`} role="status" data-testid={testId}>
      <span>
        {job?.status === "running"
          ? `${job.stage}…`
          : job?.status === "completed"
            ? job.note
            : job?.status === "failed"
              ? job.detail
              : idle}
      </span>
    </div>
  );
}
export function metricOperation(
  id: string,
  name: string,
  risk: Risk = "Low",
  group = "System",
): Operation {
  return {
    id,
    name,
    risk,
    group,
    description: `Simulate ${name.toLowerCase()} on eligible demo targets.`,
  };
}
export function timeLabel(value: string) {
  return value
    ? new Date(value).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })
    : "Not scheduled";
}
export function HealthScanButton({
  label = "Run System Health Check",
  showResult = false,
}: {
  label?: string;
  showResult?: boolean;
}) {
  const { update, desktop } = useDemo();
  return (
    <RunButton
      op={metricOperation("telemetry-scan", "System health check")}
      label={label}
      showResult={showResult}
      done={() => {
        if (desktop.isDesktop) {
          void desktop.refreshSystemInfo();
          return;
        }
        update((s) => ({
          ...s,
          health: createHealthReport(s.health.revision + 1, new Date().toISOString()),
        }));
      }}
    />
  );
}
export function LiveGraphsButton() {
  const { playing, toggle } = useTelemetry();
  return (
    <button type="button" className="text-button" onClick={toggle}>
      {playing ? <Pause size={14} /> : <Play size={14} />}
      {playing ? "Pause live graphs" : "Resume live graphs"}
    </button>
  );
}
const CHART_W = 320;
const CHART_H = 96;
const CHART_TOP = 10;
const CHART_BOTTOM = 8;
/** Room right of the newest sample so its marker is not clipped. */
const CHART_END = 8;
const EMPTY_SERIES = [0, 0];
const FALLBACK_SERIES = [
  43, 48, 39, 55, 51, 47, 62, 58, 50, 67, 60, 57, 72, 64, 59, 73, 71, 65, 80, 73, 76, 82, 78, 86,
];

/** Zooms the axis to the visible samples, snapped to whole steps so it does not shift every tick. */
export function chartDomain(values: number[], min: number, max: number): [number, number] {
  const target = (max - min) / 16;
  const step = [0.5, 1, 2, 5, 10, 20].find((size) => size >= target) ?? 50;
  let lo = Math.floor((Math.min(...values) - step / 2) / step) * step;
  let hi = Math.ceil((Math.max(...values) + step / 2) / step) * step;
  while (hi - lo < step * 3) {
    hi += step;
    if (hi - lo < step * 3) lo -= step;
  }
  if (lo < min) {
    hi += min - lo;
    lo = min;
  }
  if (hi > max) {
    lo = Math.max(min, lo - (hi - max));
    hi = max;
  }
  return [lo, hi];
}

/** A monotone cubic through evenly spaced samples: smooth, and never overshoots a sample. */
export function smoothPath(xs: number[], ys: number[]): string {
  if (xs.length < 2) return "";
  const gap = (xs[1] ?? 0) - (xs[0] ?? 0);
  const slopes = ys.slice(1).map((y, i) => (y - (ys[i] ?? y)) / gap);
  const tangents = ys.map((_, i) => {
    const before = slopes[i - 1];
    const after = slopes[i];
    if (before === undefined) return after ?? 0;
    if (after === undefined) return before;
    return before * after <= 0 ? 0 : (2 * before * after) / (before + after);
  });
  const n = (value: number) => Math.round(value * 100) / 100;
  let path = `M ${n(xs[0] ?? 0)} ${n(ys[0] ?? 0)}`;
  for (let i = 0; i < xs.length - 1; i++) {
    const x0 = xs[i] ?? 0;
    const x1 = xs[i + 1] ?? 0;
    const y0 = ys[i] ?? 0;
    const y1 = ys[i + 1] ?? 0;
    path += ` C ${n(x0 + gap / 3)} ${n(y0 + ((tangents[i] ?? 0) * gap) / 3)} ${n(x1 - gap / 3)} ${n(
      y1 - ((tangents[i + 1] ?? 0) * gap) / 3,
    )} ${n(x1)} ${n(y1)}`;
  }
  return path;
}

export function MiniChart({
  values,
  min = 0,
  max = 100,
  unit = "",
  tipUnit = unit,
  testId,
  label = "Simulated performance trend",
}: {
  values?: number[];
  min?: number;
  max?: number;
  unit?: string;
  /** Unit shown beside a sample's value when it is pointed at. */
  tipUnit?: string;
  testId?: string;
  label?: string;
}) {
  const id = `chart-${useId().replace(/:/g, "")}`;
  const isExplicitEmpty = values !== undefined && values.length === 0;
  const points = isExplicitEmpty ? EMPTY_SERIES : values?.length ? values : FALLBACK_SERIES;
  // The sample that just left the window stays drawn off the left edge, so a new
  // sample can slide in from the right without opening a gap.
  const [track, setTrack] = useState({ points, lead: points[0] ?? 0 });
  if (track.points !== points) setTrack({ points, lead: track.points[0] ?? 0 });
  const lead = track.points === points ? track.lead : (track.points[0] ?? 0);
  const slide = useRef<SVGGElement>(null);
  const drawn = useRef(points);
  const step = (CHART_W - CHART_END) / Math.max(1, points.length - 1);
  useLayoutEffect(() => {
    if (drawn.current === points) return;
    drawn.current = points;
    const still =
      document.documentElement.classList.contains("no-motion") ||
      window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
    if (still) return;
    const animation = slide.current?.animate?.(
      [{ transform: `translateX(${step}px)` }, { transform: "translateX(0)" }],
      { duration: 650, easing: "cubic-bezier(0.22, 1, 0.36, 1)" },
    );
    return () => animation?.cancel();
  }, [points, step]);

  const bounded = [lead, ...points].map((value) => Math.max(min, Math.min(max, value)));
  const [lo, hi] = chartDomain(bounded.slice(1), min, max);
  const plot = CHART_H - CHART_TOP - CHART_BOTTOM;
  const xs = bounded.map((_, index) => (index - 1) * step);
  const ys = bounded.map(
    (value) => CHART_TOP + (1 - Math.max(0, Math.min(1, (value - lo) / (hi - lo)))) * plot,
  );
  const line = smoothPath(xs, ys);
  const endX = xs[xs.length - 1] ?? 0;
  const endY = ys[ys.length - 1] ?? 0;
  const latest = points[points.length - 1] ?? 0;
  // Pointing at the plot reads out the nearest sample.
  const [hover, setHover] = useState<number | null>(null);
  const hoverAt = hover === null ? null : Math.min(hover, points.length - 1);
  const hoverX = hoverAt === null ? 0 : (xs[hoverAt + 1] ?? 0);
  const hoverY = hoverAt === null ? 0 : (ys[hoverAt + 1] ?? 0);
  return (
    <div
      className="mini-chart"
      role="img"
      aria-label={label}
      data-testid={testId}
      data-latest={latest}
    >
      <div className="chart-plot">
        <svg
          viewBox={`0 0 ${CHART_W} ${CHART_H}`}
          preserveAspectRatio="none"
          aria-hidden="true"
          onPointerMove={(event) => {
            const box = event.currentTarget.getBoundingClientRect();
            const x = ((event.clientX - box.left) / Math.max(1, box.width)) * CHART_W;
            setHover(Math.max(0, Math.min(points.length - 1, Math.round(x / step))));
          }}
          onPointerLeave={() => setHover(null)}
        >
          <defs>
            <linearGradient id={`${id}-fill`} x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stopColor="currentColor" stopOpacity=".26" />
              <stop offset="100%" stopColor="currentColor" stopOpacity="0" />
            </linearGradient>
            <linearGradient
              id={`${id}-line`}
              gradientUnits="userSpaceOnUse"
              x1="0"
              y1="0"
              x2={CHART_W}
              y2="0"
            >
              <stop offset="0%" stopColor="currentColor" stopOpacity=".3" />
              <stop offset="60%" stopColor="currentColor" stopOpacity="1" />
            </linearGradient>
          </defs>
          {[0, 0.5, 1].map((at) => (
            <line
              key={at}
              className="chart-grid"
              x1="0"
              x2={CHART_W}
              y1={CHART_TOP + at * plot}
              y2={CHART_TOP + at * plot}
            />
          ))}
          <g ref={slide}>
            <path
              d={`${line} L ${endX} ${CHART_H} L ${xs[0] ?? 0} ${CHART_H} Z`}
              fill={`url(#${id}-fill)`}
            />
            <path className="chart-line" d={line} stroke={`url(#${id}-line)`} />
            {/* Zero-length round strokes stay circular however the chart is stretched. */}
            <path className="chart-halo" d={`M ${endX} ${endY} h 0`} />
            <path className="chart-dot" d={`M ${endX} ${endY} h 0`} />
          </g>
          {hoverAt !== null && (
            <>
              <line className="chart-cursor" x1={hoverX} x2={hoverX} y1={CHART_TOP} y2={CHART_H} />
              <path className="chart-point" d={`M ${hoverX} ${hoverY} h 0`} />
            </>
          )}
        </svg>
        {hoverAt !== null && (
          <span
            className="chart-tip"
            style={{
              left: `${Math.max(14, Math.min(86, (hoverX / CHART_W) * 100))}%`,
              top: `${(hoverY / CHART_H) * 100}%`,
            }}
          >
            {points[hoverAt]}
            {tipUnit}
          </span>
        )}
      </div>
      <div className="chart-scale" aria-hidden="true">
        <span>
          {hi}
          {unit}
        </span>
        <span>
          {lo}
          {unit}
        </span>
      </div>
    </div>
  );
}

/** One live metric tile, shared by Dashboard and System Telemetry. */
export function MetricCard({
  name,
  icon,
  value,
  unit,
  series,
  max,
  chartUnit,
  note,
  status,
  valueTestId,
  chartTestId,
}: {
  name: string;
  icon: ReactNode;
  value: string;
  unit: string;
  series: number[];
  max: number;
  chartUnit: string;
  note: string;
  status: string;
  valueTestId: string;
  chartTestId: string;
}) {
  return (
    <Card className="metric-card">
      <div className="metric-label">
        <span>{name}</span>
        {icon}
      </div>
      <div className="metric-reading">
        <div className="metric-value" data-testid={valueTestId}>
          {value}
          <span>{unit}</span>
        </div>
        <span className="green">
          <span className="status-dot" />
          {status}
        </span>
      </div>
      <MiniChart
        values={series}
        max={max}
        unit={chartUnit}
        tipUnit={unit}
        testId={chartTestId}
        label={`${name} simulated trend`}
      />
      <div className="metric-footer">{note}</div>
    </Card>
  );
}
