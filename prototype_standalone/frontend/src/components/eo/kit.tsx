import { useEffect, useRef, useId, useState, type ReactNode } from "react";
import { PremiumSelect } from "./dropdown";
import { Segmented } from "./controls";
import type { ModedSelection } from "./useSelection";
import { createPortal } from "react-dom";
import type React from "react";
import { cn } from "@/lib/utils";
import type { Risk } from "@/lib/eo/data";
import {
  X,
  ArrowLeft,
  ChevronDown,
  FlaskConical,
  Search,
  Check as CheckIcon,
  Loader2,
  Lock,
  Sliders,
  RefreshCw,
  CheckCircle2,
  AlertCircle,
  Info,
  PlugZap,
  SearchX,
} from "lucide-react";
import { StatusIndicator, statusLabelTone } from "./StatusIndicator";
import type { PageScan } from "./usePageScan";
import { toast } from "sonner";
import { GuideButton, GuideSteps, GuideTip, usePageGuide } from "./Guide";
import { btnProps, variantAttr, type BtnSize, type BtnVariant } from "./buttonSystem";
import { stepGuide, type GuideId } from "@/lib/eo/guides";
import { CustomSelectionModal } from "./CustomSelectionModal";
import { headingCase } from "@/lib/eo/headingCase";

/* ── Card (FigmaCardStyle / GlassCard) ──
 * Pointer light follows the mouse on every card; the gentle tilt (max ±0.8°) is limited to
 * large cards without form fields. Updates are batched per animation frame. */
const TILT_MIN_W = 340;
const TILT_MIN_H = 180;
export function Card({
  className,
  children,
  glow,
  style,
}: {
  className?: string | undefined;
  children: ReactNode;
  glow?: boolean | undefined;
  style?: React.CSSProperties | undefined;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const frame = useRef(0);
  const reset = () => {
    cancelAnimationFrame(frame.current);
    const node = ref.current;
    if (!node) return;
    node.style.setProperty("--tilt-x", "0deg");
    node.style.setProperty("--tilt-y", "0deg");
  };
  useEffect(() => () => cancelAnimationFrame(frame.current), []);
  return (
    <div
      ref={ref}
      style={style}
      onPointerMove={(e) => {
        if (e.pointerType !== "mouse") return;
        const { clientX, clientY } = e;
        cancelAnimationFrame(frame.current);
        frame.current = requestAnimationFrame(() => {
          const node = ref.current;
          const root = document.documentElement.dataset;
          if (!node || root["motion"] === "reduced") return;
          const box = node.getBoundingClientRect();
          const x = (clientX - box.left) / box.width,
            y = (clientY - box.top) / box.height;
          node.style.setProperty("--light-x", `${(x * 100).toFixed(1)}%`);
          node.style.setProperty("--light-y", `${(y * 100).toFixed(1)}%`);
          const canTilt =
            root["depth"] !== "flat" &&
            box.width >= TILT_MIN_W &&
            box.height >= TILT_MIN_H &&
            !node.querySelector("input, select, textarea");
          if (!canTilt) return;
          node.style.setProperty("--tilt-x", `${((0.5 - y) * 1.6).toFixed(2)}deg`);
          node.style.setProperty("--tilt-y", `${((x - 0.5) * 1.6).toFixed(2)}deg`);
        });
      }}
      onPointerLeave={reset}
      className={cn("eo-card eo-depth p-4", glow && "eo-glow", className)}
    >
      {children}
    </div>
  );
}

/** Small uppercase caption. Pass `as="h2"`/`"h3"` when it titles a page section. */
export function Label({
  children,
  className,
  as: Tag = "div",
  id,
}: {
  children: ReactNode;
  className?: string | undefined;
  as?: "div" | "h2" | "h3" | undefined;
  id?: string | undefined;
}) {
  return (
    <Tag
      id={id}
      className={cn(
        Tag === "div" ? "eo-label text-muted-foreground" : "eo-card-heading",
        className,
      )}
    >
      {Tag !== "div" && typeof children === "string" ? headingCase(children) : children}
    </Tag>
  );
}

export function SectionTitle({
  title,
  sub,
  right,
  badge,
  id,
  guide,
}: {
  title: string;
  sub?: string | undefined;
  right?: ReactNode | undefined;
  badge?: ReactNode | undefined;
  id?: string | undefined;
  /** Contextual guide shown as a help icon beside the title. */
  guide?: GuideId | undefined;
}) {
  return (
    <div className="eo-section-title mb-3 flex flex-wrap items-start justify-between gap-3">
      <div className="min-w-0">
        <div className="flex items-center gap-2">
          <span className="h-3.5 w-1 rounded-full bg-cyan" />
          <h2 id={id} className="eo-heading text-foreground">
            {headingCase(title)}
          </h2>
          {guide && <GuideTip id={guide} />}
          {badge}
        </div>
        {sub && <p className="mt-0.5 pl-3 text-xs text-muted-foreground">{sub}</p>}
      </div>
      {right && <div className="flex min-w-0 max-w-full flex-wrap items-center gap-2">{right}</div>}
    </div>
  );
}

/* ── Badges (Theme/Badges.xaml) ── */
type Tone = "cyan" | "primary" | "success" | "warning" | "danger" | "muted";
const toneCls: Record<Tone, string> = {
  cyan: "border-cyan/30 bg-cyan/10 text-cyan",
  primary: "border-primary/40 bg-primary/15 text-primary-hover",
  success: "border-success/30 bg-success/10 text-success",
  warning: "border-warning/30 bg-warning/10 text-warning",
  danger: "border-destructive/30 bg-destructive/10 text-destructive",
  muted: "border-border bg-elevated text-muted-foreground",
};
export function Badge({
  tone = "muted",
  children,
  className,
}: {
  tone?: Tone | undefined;
  children: ReactNode;
  className?: string | undefined;
}) {
  const status = typeof children === "string" ? statusLabelTone(children) : undefined;
  if (status) {
    return <StatusIndicator tone={status} size="sm" className={className}
      active={typeof children === "string" && /^(running|scanning)$/i.test(children.trim())}>
      {children}
    </StatusIndicator>;
  }
  return (
    <span
      className={cn(
        "eo-badge inline-flex w-fit max-w-full items-center justify-self-start gap-1 whitespace-nowrap rounded-[4px] border px-1.5 py-0.5 text-[10.5px] font-semibold tracking-[0.05em] uppercase",
        toneCls[tone],
        className,
      )}
    >
      {children}
    </span>
  );
}
export const riskTone = (r?: Risk | string | null): Tone =>
  r === "SAFE" || r === "LOW"
    ? "success"
    : r === "MEDIUM"
      ? "warning"
      : r === "HIGH"
        ? "danger"
        : "cyan";
export function RiskBadge({ risk }: { risk?: Risk | string | null | undefined }) {
  const r = risk || "UNKNOWN";
  return <Badge tone={riskTone(r)}>{r === "LOW" ? "LOW RISK" : r}</Badge>;
}

/* ── Buttons: see ./buttonSystem.ts. Icon-only buttons pass `label`. ── */
export { btnProps, whyDisabled, type BtnVariant, type BtnSize } from "./buttonSystem";
/**
 * `title` is the tooltip. The accessible name is the visible text; icon-only buttons
 * pass `label` (the browser also falls back to `title` when there is no text).
 */
export function Btn({
  variant = "primary",
  children,
  onClick,
  className,
  size = "md",
  title,
  disabled,
  label,
  pressed,
  expanded,
  controls,
  loading,
  disabledReason,
}: {
  variant?: BtnVariant | undefined;
  children: ReactNode;
  onClick?: (() => void) | undefined;
  className?: string | undefined;
  size?: BtnSize | undefined;
  title?: string | undefined;
  disabled?: boolean | undefined;
  label?: string | undefined;
  pressed?: boolean | undefined;
  expanded?: boolean | undefined;
  controls?: string | undefined;
  /** Shows a spinner, sets aria-busy and blocks clicks while an action runs. */
  loading?: boolean | undefined;
  /** Shown as the tooltip while the button is disabled, explaining what is needed to use it. */
  disabledReason?: string | undefined;
}) {
  const off = Boolean(disabled || loading);
  return (
    <button
      type="button"
      title={off && disabledReason ? disabledReason : title}
      aria-label={label}
      aria-pressed={pressed}
      aria-expanded={expanded}
      aria-controls={controls}
      aria-busy={loading || undefined}
      disabled={off}
      onClick={onClick}
      data-variant={variantAttr(variant)}
      data-size={size}
      className={cn("eo-btn", className)}
    >
      {loading && <Loader2 aria-hidden="true" className="eo-spin h-3.5 w-3.5" />}
      {children}
    </button>
  );
}

/* ── Back link (secondary pages return to their parent, e.g. Auto Optimize → Dashboard) ── */
export function BackLink({
  label = "Back to Dashboard",
  onClick,
}: {
  label?: string | undefined;
  onClick: () => void;
}) {
  return (
    <button type="button" onClick={onClick} {...btnProps("primary", "sm")} data-back="true">
      <ArrowLeft aria-hidden="true" className="h-3.5 w-3.5" />
      {label}
    </button>
  );
}

/* ── Page header (every View starts with Grid cols=*,Auto: title block + actions) ──
 * Optimization pages pass `scan` (from usePageScan) instead of `actions`: the header then shows
 * exactly GUIDE + REFRESH and one compact scanning / error line, and no other header action. */
type PageHeaderActions =
  { scan: PageScan; actions?: never } | { scan?: undefined; actions?: ReactNode | undefined };

export function PageHeader({
  title,
  sub,
  badges,
  actions,
  scan,
  accent = "bg-cyan",
  back,
  guide,
  className,
}: {
  title: string;
  sub?: string | undefined;
  badges?: ReactNode | undefined;
  accent?: string | undefined;
  /** Rendered before the title block — used by pages reached from another page. */
  back?: ReactNode | undefined;
  /** Contextual guide; defaults to the current registry page's guide. `null` hides it. */
  guide?: GuideId | null | undefined;
  className?: string | undefined;
} & PageHeaderActions) {
  const pageGuide = usePageGuide();
  const g = guide === undefined ? pageGuide : guide;
  const guideAction = g ? <PageGuide id={g} /> : null;
  const right = scan ? <RefreshButton scan={scan} /> : actions;
  return (
    <div
      className={cn("eo-page-header flex flex-wrap items-center justify-between gap-3", className)}
    >
      <div className="flex min-w-0 items-center gap-3">
        {back}
        <span className={cn("eo-accent-bar h-7 w-1 shrink-0 rounded-full", accent)} />
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <h1>{headingCase(title)}</h1>
            {badges}
          </div>
          {(sub || scan) && (
            <div className="eo-page-meta">
              {sub && <p className="text-muted-foreground" title={sub}>{sub}</p>}
              {scan && <PageScanLine scan={scan} />}
            </div>
          )}
        </div>
      </div>
      {(guideAction || right) && (
        <div className="eo-page-actions flex flex-wrap items-center gap-2">
          {guideAction}
          {right}
        </div>
      )}
    </div>
  );
}

/* ── REFRESH: the single manual scan/update action of an optimization page ── */
function RefreshButton({ scan }: { scan: PageScan }) {
  return (
    <Btn
      size="md"
      onClick={scan.refresh}
      loading={scan.scanning}
      disabled={scan.scanning}
      label={scan.scanning ? "Refreshing scan" : "Refresh scan"}
      title={scan.scanning ? "Scan in progress" : "Repeat this page's scan and update results"}
    >
      {!scan.scanning && <RefreshCw aria-hidden="true" className="h-3.5 w-3.5" />}
      Refresh
    </Btn>
  );
}

/* ── Compact scan state under the page title (automatic scan on entry, REFRESH to retry) ── */
function PageScanLine({ scan }: { scan: PageScan }) {
  if (scan.phase === "scanning") {
    return (
      <div className="eo-page-scan" data-phase="scanning">
        <StatusIndicator tone="warn" label="System Scan" size="sm" live active reserve="Not Scanned">
          {scan.ready ? "REFRESHING" : "SCANNING"}
        </StatusIndicator>
        <span>{scan.ready ? "Refreshing system scan…" : "Scanning system configuration…"}</span>
      </div>
    );
  }
  if (scan.phase === "error") {
    return (
      <div className="eo-page-scan" data-phase="error">
        <StatusIndicator tone="err" label="System Scan" size="sm" live reserve="Not Scanned">
          SCAN FAILED
        </StatusIndicator>
        <span role="alert">{scan.error} Press Refresh to try again.</span>
      </div>
    );
  }
  if (scan.phase === "done") {
    return (
      <div className="eo-page-scan" data-phase="done">
        <StatusIndicator tone="pos" label="System Scan" size="sm" reserve="Not Scanned">
          SCANNED
        </StatusIndicator>
        <span>Last scan · {scan.at}</span>
      </div>
    );
  }
  return (
    <div className="eo-page-scan" data-phase="idle">
      <StatusIndicator tone="muted" label="System Scan" size="sm" reserve="Not Scanned">
        NOT SCANNED
      </StatusIndicator>
      <span>Awaiting backend connection</span>
    </div>
  );
}

/* ── Page GUIDE button + dialog: one implementation for every page (V4 Maximum Performance style).
 * PageHeader renders it from the registry page's guide, so pages never add their own. ── */
export function PageGuide({ id }: { id?: GuideId | null | undefined }) {
  const [open, setOpen] = useState(false);
  if (!id) return null;
  const g = stepGuide(id);
  if (!g) return null;
  return (
    <>
      <GuideButton topic={g.title} open={open} onClick={() => setOpen(true)} />
      <Modal
        open={open}
        onClose={() => setOpen(false)}
        title={g.title}
        sub={g.sub}
        width="max-w-2xl eo-guide-modal"
        footer={
          <Btn variant="primary" onClick={() => setOpen(false)}>
            Got it
          </Btn>
        }
      >
        <GuideSteps steps={g.steps} note={g.note} />
      </Modal>
    </>
  );
}

/* ── Metric strip: one panel divided into cells (replaces rows of separate stat cards) ── */
type StatTileItem = { label: string; value: ReactNode; sub?: string | undefined; tone?: Tone | undefined };
type LegacyStatTile = { label?: string; title?: string; value: ReactNode; sub?: string | undefined; tone?: Tone | undefined; variant?: string | undefined };

export function StatTiles({
  items,
  tiles,
}:
  | { items: StatTileItem[]; tiles?: undefined; cols?: number | undefined }
  | { items?: undefined; tiles: LegacyStatTile[]; cols?: number | undefined }
) {
  const safeItems: { label: string; value: ReactNode; sub?: string | undefined; tone?: Tone | undefined }[] =
    Array.isArray(items)
      ? items
      : Array.isArray(tiles)
        ? tiles.map((t, i) => ({
            label: t.label ?? t.title ?? `Metric ${i + 1}`,
            value: t.value,
            sub: t.sub,
            tone: t.tone ?? (t.variant === "accent" ? "primary" : "muted"),
          }))
        : [];
  const tc: Record<Tone, string> = {
    cyan: "text-cyan",
    primary: "text-primary-hover",
    success: "text-success",
    warning: "text-warning",
    danger: "text-destructive",
    muted: "text-foreground",
  };
  return (
    <div className="eo-metrics">
      <dl className="eo-metrics-inner">
        {safeItems.map((s) => (
          <div key={s.label} className="eo-metric" data-tone={s.tone ?? "muted"}>
            <dt className="eo-label text-[9.5px] text-muted-foreground">{s.label}</dt>
            <dd
              key={typeof s.value === "string" || typeof s.value === "number" ? s.value : undefined}
              className={cn("eo-stat-value tabular-nums", tc[s.tone ?? "muted"])}
            >
              {s.value}
            </dd>
            {s.sub && <dd className="eo-metric-sub">{s.sub}</dd>}
          </div>
        ))}
      </dl>
    </div>
  );
}

/* ── Filter chips (rows of RadioButton/Button filters) ── */
export function Chips({
  options,
  value,
  onChange,
  className,
  label,
}: {
  options: string[];
  value: string;
  onChange: (v: string) => void;
  className?: string | undefined;
  label?: string | undefined;
}) {
  const safeOptions = Array.isArray(options) ? options : [];
  // Long quick-filter rows collapse into the shared premium dropdown.
  if (safeOptions.length > 5)
    return (
      <div className={cn("inline-flex min-w-[170px]", className)}>
        <PremiumSelect
          label={label ?? "Filter"}
          value={value}
          onChange={onChange}
          options={safeOptions}
        />
      </div>
    );
  return (
    <div role="group" aria-label={label} className={cn("flex flex-wrap gap-1.5", className)}>
      {safeOptions.map((o) => (
        <button
          key={o}
          type="button"
          aria-pressed={value === o}
          onClick={() => onChange(o)}
          {...btnProps("toggle", "sm")}
        >
          {o}
        </button>
      ))}
    </div>
  );
}

export function SearchBox({
  label,
  placeholder,
  value,
  onChange,
}: {
  label?: string;
  placeholder: string;
  value: string;
  onChange: (v: string) => void;
}) {
  return (
    <div className="eo-search relative">
      <Search
        aria-hidden="true"
        className="pointer-events-none absolute left-3 top-2.5 h-3.5 w-3.5 text-subtle"
      />
      <input
        aria-label={label ?? placeholder}
        value={value}
        onChange={(e) => onChange(e.target.value)}
        onKeyDown={(e) => {
          if (e.key === "Escape" && value) {
            e.stopPropagation();
            onChange("");
          }
        }}
        placeholder={placeholder}
        className="h-8.5 w-full rounded-lg border border-border bg-window pl-9 pr-8 text-[13px] text-foreground placeholder:text-subtle outline-none"
      />
      {value && (
        <button
          type="button"
          aria-label="Clear search"
          onClick={() => onChange("")}
          className="eo-search-clear"
        >
          ×
        </button>
      )}
    </div>
  );
}

export function Bar({
  value,
  tone = "cyan",
  className,
  active,
}: {
  value: number;
  tone?: Tone | undefined;
  className?: string | undefined;
  /** Moving sheen while a run is in progress (static bars stay still). */
  active?: boolean | undefined;
}) {
  const bg: Record<Tone, string> = {
    cyan: "bg-cyan",
    primary: "bg-primary",
    success: "bg-success",
    warning: "bg-warning",
    danger: "bg-destructive",
    muted: "bg-subtle",
  };
  return (
    <div
      role="progressbar"
      aria-label="Progress"
      aria-valuenow={Math.round(value)}
      aria-valuemin={0}
      aria-valuemax={100}
      className={cn("h-1.5 w-full overflow-hidden rounded-full bg-window", className)}
    >
      <div
        data-active={active && value < 100 ? "true" : undefined}
        className={cn("eo-bar-fill h-full rounded-full", bg[tone])}
        style={{ width: `${Math.min(100, Math.max(0, value))}%` }}
      />
    </div>
  );
}

/* ── Toggle (PremiumToggle) & Check ── */
export function Toggle({
  on,
  onChange,
  label = "Toggle setting",
  disabledReason,
}: {
  on: boolean;
  onChange: (v: boolean) => void;
  label?: string;
  /** When set, the switch is disabled and the reason becomes its tooltip. */
  disabledReason?: string | null | undefined;
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={on}
      aria-label={label}
      disabled={!!disabledReason}
      title={disabledReason ?? undefined}
      onClick={() => onChange(!on)}
      className="eo-switch relative h-5 w-9 shrink-0 rounded-full border"
    >
      <span
        aria-hidden="true"
        className="eo-toggle-thumb absolute top-0.5 left-0.5 h-3.5 w-3.5 rounded-full"
      />
    </button>
  );
}
/* ── Premium circular selection (V3 + V4) ──
 * SelectMark is the one visual indicator for every individual selection; it is decorative
 * (aria-hidden) when its row carries the checkbox role. PremiumCircularCheckbox is the
 * standalone interactive control. Looks live in the `.eo-sel` block of styles.css. */
export type SelectMarkState = "on" | "off" | "mixed" | "locked";

export function SelectMark({
  state,
  disabled,
  className,
}: {
  state: SelectMarkState;
  disabled?: boolean | undefined;
  className?: string | undefined;
}) {
  return (
    <span
      aria-hidden="true"
      className={cn("eo-sel", className)}
      data-state={state}
      data-disabled={disabled || undefined}
    >
      {state === "locked" ? (
        <Lock className="eo-sel-lock" />
      ) : (
        <>
          <CheckIcon className="eo-sel-check" strokeWidth={3.5} />
          <span className="eo-sel-dash" />
        </>
      )}
    </span>
  );
}

export function PremiumCircularCheckbox({
  on,
  onChange,
  label = "Select item",
  mixed,
  disabled,
}: {
  on: boolean;
  onChange: (v: boolean) => void;
  label?: string;
  /** Some (not all) children are selected; clicking selects all. */
  mixed?: boolean | undefined;
  disabled?: boolean | undefined;
}) {
  const isMixed = !on && !!mixed;
  return (
    <button
      type="button"
      role="checkbox"
      aria-checked={isMixed ? "mixed" : on}
      aria-label={label}
      disabled={disabled}
      onClick={() => onChange(!on)}
      className="eo-sel-btn"
    >
      <SelectMark state={on ? "on" : isMixed ? "mixed" : "off"} disabled={disabled} />
    </button>
  );
}
/** Legacy name kept for existing call sites. */
export const Check = PremiumCircularCheckbox;

/* ── Selectable optimization row:
 * Interactive row. Supports both ALL ELIGIBLE and CUSTOM modes.
 * When locked (protected, unsupported, already applied), displays lock indicator and reason. */
export function CheckRow({
  on,
  onChange,
  title,
  desc,
  icon,
  right,
  locked,
  state,
  className,
}: {
  on: boolean;
  onChange?: ((v: boolean) => void) | undefined;
  title: ReactNode;
  desc?: ReactNode | undefined;
  icon?: ReactNode | undefined;
  right?: ReactNode | undefined;
  /** Reason shown instead of a checkbox; the row cannot be selected. */
  locked?: string | undefined;
  state?: "active" | "done" | undefined;
  className?: string | undefined;
}) {
  const isExcluded = Boolean(locked);
  const reason = locked;

  return (
    <div
      className={cn(
        "eo-check-row",
        onChange && !isExcluded
          ? "cursor-pointer select-none"
          : isExcluded
            ? "cursor-not-allowed opacity-75"
            : "",
        className,
      )}
      data-locked={isExcluded ? "true" : undefined}
      data-on={on && !isExcluded ? "true" : undefined}
      data-state={state}
      title={reason}
      onClick={() => {
        if (!isExcluded && onChange) onChange(!on);
      }}
    >
      <SelectMark state={isExcluded ? "locked" : on ? "on" : "off"} />
      {icon && <span className="eo-row-icon">{icon}</span>}
      <span className="min-w-0 flex-1 text-left">
        <span className="block truncate text-[12.5px] font-semibold">{title}</span>
        {desc && (
          <span className="block line-clamp-2 text-[11px] text-muted-foreground">{desc}</span>
        )}
      </span>
      <span className="flex shrink-0 items-center gap-1.5">
        {isExcluded && <span className="eo-row-reason">{reason ?? "Ineligible"}</span>}
        {right}
      </span>
      {reason && <span className="sr-only">{reason}</span>}
    </div>
  );
}

/* ── Compact optimization entry (Tier profiles, Input Optimizer):
 * name, short purpose, state/eligibility, risk, selection and a Details action on one row.
 * Technical fields (ID, current/target values) stay in the Details dialog. ── */
export type OptItemState =
  | "eligible"
  | "optimal"
  | "applied"
  | "protected"
  | "unsupported"
  | "requires_admin"
  | "pending_reboot"
  | "failed"
  | "ineligible";
const OPT_STATE: Record<OptItemState, { label: string; tone: "pos" | "warn" | "muted" | "info" }> = {
  eligible: { label: "Eligible", tone: "info" },
  optimal: { label: "Already Optimal", tone: "pos" },
  applied: { label: "Optimized", tone: "pos" },
  protected: { label: "Protected", tone: "muted" },
  unsupported: { label: "Unsupported", tone: "muted" },
  requires_admin: { label: "Requires Admin", tone: "warn" },
  pending_reboot: { label: "Pending Reboot", tone: "warn" },
  failed: { label: "Failed", tone: "warn" },
  ineligible: { label: "Ineligible", tone: "muted" },
};
export function optItemState(item: {
  done?: boolean | undefined;
  ineligible?: boolean | undefined;
  isApplied?: boolean | undefined;
  eligibilityState?: string | undefined;
}): OptItemState {
  const raw = String(item.eligibilityState ?? "").toUpperCase();
  if (raw === "FAILED" || raw === "FAILED_VALIDATION") return "failed";
  if (raw === "PENDING_REBOOT" || raw === "PENDINGREBOOT" || raw === "RESTART_REQUIRED" || raw === "REQUIRES_REBOOT" || raw === "REQUIRES_RESTART" || raw === "APPLIED_PENDING_REBOOT") return "pending_reboot";
  if (raw === "REQUIRES_ADMIN" || raw === "REQUIRESADMIN" || raw === "REQUIRES_ELEVATION" || raw === "PERMISSION_REQUIRED") return "requires_admin";
  if (item.done && !item.ineligible) return item.isApplied ? "applied" : "optimal";
  if (!item.ineligible && !item.done) return "eligible";
  if (raw === "PROTECTED_BY_POLICY" || raw === "BLOCKED_BY_SAFETY" || raw === "PROTECTED") return "protected";
  if (raw === "UNSUPPORTED" || raw === "UNSUPPORTED_HARDWARE" || raw === "UNSUPPORTED_OS" || raw === "NOT_APPLICABLE" || raw === "NOTAPPLICABLE" || raw === "NOT_AVAILABLE" || raw === "NOT_SUPPORTED") return "unsupported";
  return "ineligible";
}
export function OptItem({
  name,
  purpose,
  category,
  risk,
  state,
  selected,
  onToggle,
  onDetails,
  statusLabel,
  hideSelectMark,
  actionControl,
}: {
  name: string;
  /** Short purpose or backend reason; one line, full text on hover. */
  purpose?: string | undefined;
  category?: string | undefined;
  risk?: Risk | string | null | undefined;
  state: OptItemState;
  selected: boolean;
  onToggle: () => void;
  onDetails: () => void;
  statusLabel?: string | undefined;
  hideSelectMark?: boolean | undefined;
  actionControl?:
    | {
        label: string;
        onClick: () => void;
        disabled?: boolean | undefined;
        loading?: boolean | undefined;
        variant?: "primary" | "danger" | "ghost" | "quiet" | undefined;
        title?: string | undefined;
      }
    | undefined;
}) {
  const actionable = state === "eligible";
  const selectable = actionable && !hideSelectMark;
  const st = OPT_STATE[state];
  const meta = [category, purpose].filter(Boolean).join(" · ");
  return (
    <div
      role={selectable ? "checkbox" : undefined}
      aria-checked={selectable ? selected : undefined}
      tabIndex={selectable ? 0 : undefined}
      className="eo-opt"
      data-state={state}
      data-on={selectable && selected ? "true" : undefined}
      onClick={selectable ? onToggle : onDetails}
      onKeyDown={(e) => {
        if (selectable && (e.key === " " || e.key === "Enter")) {
          e.preventDefault();
          onToggle();
        }
      }}
    >
      {selectable ? (
        <SelectMark state={selected ? "on" : "off"} />
      ) : state === "optimal" || state === "applied" ? (
        <CheckCircle2 aria-hidden="true" className="eo-opt-mark text-success" />
      ) : (
        <AlertCircle aria-hidden="true" className="eo-opt-mark text-muted-foreground" />
      )}
      <span className="eo-opt-body">
        <span className="eo-opt-name">{name}</span>
        {meta && (
          <span className="eo-opt-meta" title={purpose && purpose.length > 48 ? purpose : undefined}>
            {meta}
          </span>
        )}
      </span>
      <span className="eo-opt-side">
        {(statusLabel || !actionable) && (
          <StatusIndicator tone={st.tone} size="sm">
            {statusLabel ?? st.label}
          </StatusIndicator>
        )}
        {actionControl && (
          <span
            onClick={(e) => {
              e.stopPropagation();
            }}
          >
            <Btn
              size="sm"
              variant={actionControl.variant ?? "danger"}
              disabled={actionControl.disabled}
              loading={actionControl.loading}
              title={actionControl.title}
              onClick={actionControl.onClick}
            >
              {actionControl.label}
            </Btn>
          </span>
        )}
        <RiskBadge risk={risk || "LOW"} />
        <button
          type="button"
          className="eo-opt-info"
          aria-label={`Details: ${name}`}
          title="Details"
          onClick={(e) => {
            e.stopPropagation();
            onDetails();
          }}
        >
          <Info aria-hidden="true" className="h-3.5 w-3.5" />
        </button>
      </span>
    </div>
  );
}

/* ── Selection toolbar: Global ALL ELIGIBLE (Default) + CUSTOM Selection System ── */
export function SelectionBar({
  count,
  total,
  onAll: _onAll,
  onClear: _onClear,
  allLabel: _allLabel,
  moded,
  autoLabel: _autoLabel,
  title,
  premium = true,
}: {
  count: number;
  total?: number | undefined;
  onAll?: (() => void) | undefined;
  onClear?: (() => void) | undefined;
  allLabel?: string | undefined;
  moded?: ModedSelection<string> | ModedSelection<number> | undefined;
  autoLabel?: string | undefined;
  title?: string | undefined;
  /** Sliding-thumb switch styled like the header V3/V4 suite switch. */
  premium?: boolean | undefined;
}) {
  const isCustom = moded?.mode === "CUSTOM";
  const highRiskSelected = moded?.highRiskSelectedCount ?? 0;
  const skipped = moded
    ? moded.plan.excluded.filter(
        (e) =>
          e.reason !== "Not selected" &&
          !e.reason.toLowerCase().includes("already") &&
          !e.reason.toLowerCase().includes("optimal"),
      ).length
    : 0;

  return (
    <div className="eo-sel-bar flex flex-wrap items-center justify-between gap-2.5 py-1">
      {/* Mode Switcher Segmented Control */}
      <div className="flex flex-wrap items-center gap-2">
        <div
          role="group"
          aria-label="Selection mode"
          data-custom={isCustom ? "true" : undefined}
          className={cn(
            premium
              ? "eo-mode-switch"
              : "flex items-center rounded-lg border border-border bg-window/80 p-0.5 text-xs shadow-inner",
          )}
        >
          {premium && <span aria-hidden="true" className="eo-mode-thumb" />}
          <button
            type="button"
            aria-pressed={!isCustom}
            onClick={() => moded?.setMode("ALL_ELIGIBLE")}
            className={cn(
              premium
                ? "eo-mode-opt"
                : "flex items-center gap-1.5 rounded-md px-2.5 py-1 text-[11px] font-bold transition-all",
              !premium && !isCustom
                ? "bg-cyan/15 text-cyan border border-cyan/30 shadow-sm"
                : !premium && "text-muted-foreground hover:text-foreground hover:bg-window/50",
            )}
          >
            <CheckIcon className={cn("h-3 w-3", !premium && "text-success")} />
            ALL ELIGIBLE (Default)
          </button>
          {/* The single Customize control: selects CUSTOM mode and opens the selection list. */}
          <button
            type="button"
            aria-label="Customize selection"
            title="Customize selection"
            aria-pressed={isCustom}
            onClick={() => {
              moded?.setMode("CUSTOM");
              moded?.openCustomModal();
            }}
            className={cn(
              premium
                ? "eo-mode-opt"
                : "flex items-center gap-1.5 rounded-md px-2.5 py-1 text-[11px] font-bold transition-all",
              !premium && isCustom
                ? "bg-cyan/15 text-cyan border border-cyan/30 shadow-sm"
                : !premium && "text-muted-foreground hover:text-foreground hover:bg-window/50",
            )}
          >
            <Sliders className="h-3 w-3" />
            CUSTOM
          </button>
        </div>

        {/* Selected count info */}
        <span aria-live="polite" className="text-[11.5px] font-medium text-muted-foreground">
          {total === 0 && (moded?.plan.available ?? 0) > 0 ? (
            <span className="text-success font-medium">
              All {moded?.plan.available} operations are already in their desired optimal state.
            </span>
          ) : (
            <>
              <b className="text-foreground tabular-nums font-bold">{count}</b>{" "}
              {!isCustom ? "eligible auto-selected" : "custom selected"}
              {total !== undefined && ` of ${total}`}
              {skipped > 0 && (
                <span
                  className="text-subtle ml-1.5"
                  title={moded?.plan.excluded
                    .filter(
                      (e) =>
                        e.reason !== "Not selected" &&
                        !e.reason.toLowerCase().includes("already") &&
                        !e.reason.toLowerCase().includes("optimal"),
                    )
                    .map((e) => `${String(e.id)}: ${e.reason}`)
                    .join("\n")}
                >
                  · {skipped} excluded
                </span>
              )}
            </>
          )}
        </span>
      </div>

      {/* High-risk warning stays visible; the switch itself shows the selection mode. */}
      <div className="flex items-center gap-2 empty:hidden">
        {highRiskSelected > 0 && (
          <Badge tone="warning" className="text-[9.5px] font-bold tracking-wide">
            INCLUDES {highRiskSelected} HIGH-RISK
          </Badge>
        )}

      </div>

      {/* Embedded Reusable Custom Selection Modal */}
      {moded && (
        <CustomSelectionModal
          open={moded.customModalOpen}
          onClose={moded.closeCustomModal}
          title={title ?? "Optimization"}
          items={moded.items as any}
          selected={moded.sel as any}
          onConfirm={moded.confirmCustom as any}
        />
      )}
    </div>
  );
}

/* ── Risk split: one segmented bar for backend SAFE / MEDIUM / HIGH counts (no invented values). ── */
export function OptRiskBar({
  safe,
  medium,
  high,
  label = "Risk split",
}: {
  safe: number | null | undefined;
  medium: number | null | undefined;
  high: number | null | undefined;
  label?: string | undefined;
}) {
  const known = safe != null && medium != null && high != null;
  const total = known ? safe + medium + high : 0;
  const pct = (n: number) => `${total ? (n / total) * 100 : 0}%`;
  return (
    <div className="eo-risk" data-empty={!known || total === 0 ? "true" : undefined}>
      <div className="eo-risk-head">
        <span className="eo-label text-muted-foreground">{label}</span>
        <span className="eo-risk-legend">
          {known ? (
            <>
              <span data-r="safe">{safe} safe</span>
              <span data-r="med">{medium} med</span>
              <span data-r="high">{high} high</span>
            </>
          ) : (
            <span>Not provided</span>
          )}
        </span>
      </div>
      <div className="eo-risk-bar" role="img" aria-label={known ? `${safe} safe, ${medium} medium, ${high} high risk` : "Risk split not provided"}>
        {known && total > 0 && (
          <>
            <span data-r="safe" style={{ width: pct(safe) }} />
            <span data-r="med" style={{ width: pct(medium) }} />
            <span data-r="high" style={{ width: pct(high) }} />
          </>
        )}
      </div>
    </div>
  );
}

/* ── Standard optimization layout: one shared grid for every standard optimization page.
 * Workspace column (flexible) + summary sidebar (fixed --opt-aside-w); geometry lives only in
 * the styles.css "Optimization layout" block so every page lines up identically. ── */
export function OptWorkspace({ children, className }: { children: ReactNode; className?: string | undefined }) {
  return <div className={cn("eo-opt-workspace", className)}>{children}</div>;
}
/** Left column: the optimization workspace and any page-specific sections under it. */
export function OptMain({ children }: { children: ReactNode }) {
  return <div className="eo-opt-col">{children}</div>;
}
/** Right sidebar: OptCatalogSummary first, then contextual panels (device context, toolbox…). */
export function OptAside({ children, label = "Catalog summary and page tools" }: { children: ReactNode; label?: string | undefined }) {
  return (
    <aside className="eo-opt-aside" aria-label={label}>
      {children}
    </aside>
  );
}

/** Search (grows on the left) + filters (fixed widths, right) in one aligned row. */
export function OptToolbar({ search, filters }: { search?: ReactNode | undefined; filters?: ReactNode | undefined }) {
  return (
    <div className="eo-opt-toolbar">
      {search}
      {filters && <div className="eo-opt-toolbar-filters">{filters}</div>}
    </div>
  );
}

export function OptSearch({
  value,
  onChange,
  label,
  placeholder = "Search inventory…",
}: {
  value: string;
  onChange: (v: string) => void;
  label: string;
  placeholder?: string | undefined;
}) {
  return (
    <label className="eo-catalog-search">
      <Search aria-hidden="true" className="h-3.5 w-3.5" />
      <input aria-label={label} placeholder={placeholder} value={value} onChange={(e) => onChange(e.target.value)} />
    </label>
  );
}

/** Text match used by every inventory search: name, id and purpose, case-insensitive. */
export function matchesOptQuery(fields: Array<string | null | undefined>, query: string): boolean {
  const q = query.trim().toLowerCase();
  return !q || fields.filter(Boolean).join(" ").toLowerCase().includes(q);
}

/** Compact waiting / scanning / optimal / no-match state for an inventory. Message comes from the page. */
export function OptEmptyState({
  kind,
  children,
}: {
  kind: "waiting" | "scanning" | "optimal" | "empty";
  children: ReactNode;
}) {
  const Icon = kind === "scanning" ? Loader2 : kind === "optimal" ? CheckCircle2 : kind === "empty" ? SearchX : PlugZap;
  return (
    <div className="eo-opt-state" data-kind={kind} role="status">
      <span className="eo-opt-state-icon" aria-hidden="true">
        <Icon className={cn("h-3.5 w-3.5", kind === "scanning" && "eo-spin")} />
      </span>
      <p>{children}</p>
    </div>
  );
}

/* ── Catalog summary: the one compact backend summary in the right column of a standard
 * optimization page. Totals, state counts and the risk split only; selection and the apply
 * action live with the inventory on the left (OptActionBar). Values come from the page; "—"
 * when the backend has not provided them. ── */
export type OptSummaryCount = {
  label: string;
  value: ReactNode;
  tone?: "cyan" | "success" | "warning" | "muted" | undefined;
};
export function OptCatalogSummary({
  title = "Catalog summary",
  status,
  total,
  counts,
  risk,
  children,
}: {
  title?: string | undefined;
  status: { tone: "pos" | "warn" | "neg" | "err" | "info" | "muted"; label: string; active?: boolean | undefined };
  total: { label: string; value: ReactNode; meta?: ReactNode | undefined };
  counts: OptSummaryCount[];
  risk?: { safe: number | null | undefined; medium: number | null | undefined; high: number | null | undefined; label?: string | undefined } | undefined;
  children?: ReactNode | undefined;
}) {
  return (
    <section className="eo-card eo-sum" aria-label={title}>
      <header className="eo-sum-head">
        <h2 className="eo-heading text-foreground">{headingCase(title)}</h2>
        <StatusIndicator tone={status.tone} size="sm" active={status.active} reserve="AWAITING SCAN">
          {status.label}
        </StatusIndicator>
      </header>
      <div className="eo-sum-total">
        <span className="eo-sum-total-label">{total.label}</span>
        <span className="eo-sum-total-value tabular-nums">{total.value}</span>
        {total.meta && <span className="eo-sum-total-meta">{total.meta}</span>}
      </div>
      <dl className="eo-sum-grid">
        {counts.map((c) => (
          <div key={c.label} className="eo-sum-tile" data-tone={c.tone ?? "muted"}>
            <dt>{c.label}</dt>
            <dd className="tabular-nums">{c.value}</dd>
          </div>
        ))}
      </dl>
      {risk && (
        <div className="eo-sum-risk">
          <OptRiskBar safe={risk.safe} medium={risk.medium} high={risk.high} label={risk.label} />
        </div>
      )}
      {children}
    </section>
  );
}

/* ── Selection + apply strip at the top of an optimization inventory (left column).
 * Hosts the existing SelectionBar (All Eligible / Custom), a one-line plan note and the page's
 * apply button; it renders whatever the page passes and owns no execution logic. ── */
export function OptActionBar({
  selection,
  summary,
  action,
  label = "Selection and apply",
}: {
  selection?: ReactNode | undefined;
  summary?: ReactNode | undefined;
  action?: ReactNode | undefined;
  label?: string | undefined;
}) {
  return (
    <div className="eo-opt-actionbar" role="group" aria-label={label}>
      {selection && <div className="eo-opt-actionbar-sel">{selection}</div>}
      {summary && <p className="eo-opt-actionbar-note">{summary}</p>}
      {action && <div className="eo-opt-actionbar-cta">{action}</div>}
    </div>
  );
}

/* ── Inventory grouped by backend category: small header per group, compact rows below.
 * A single category renders as one plain grid (no redundant header). ── */
export function OptGroupedList<T>({
  items,
  groupOf,
  render,
  label,
}: {
  items: T[];
  groupOf: (item: T) => string | undefined;
  render: (item: T) => ReactNode;
  label: string;
}) {
  const groups = new Map<string, T[]>();
  for (const it of items) {
    const g = (groupOf(it) || "General").toUpperCase();
    const list = groups.get(g);
    if (list) list.push(it);
    else groups.set(g, [it]);
  }
  if (groups.size <= 1) {
    return (
      <div role="group" aria-label={label} className="eo-opt-grid">
        {items.map(render)}
      </div>
    );
  }
  return (
    <div role="group" aria-label={label} className="eo-opt-groups">
      {[...groups.entries()].map(([g, list]) => (
        <section key={g} className="eo-opt-group" aria-label={g}>
          <h3 className="eo-opt-group-head">
            <span>{g}</span>
            <span className="tabular-nums">{list.length}</span>
          </h3>
          <div className="eo-opt-grid">{list.map(render)}</div>
        </section>
      ))}
    </div>
  );
}

/* ── Key / value row ── */
export function KV({
  k,
  v,
  mono,
}: {
  k: string | undefined;
  v: ReactNode;
  mono?: boolean | undefined;
}) {
  return (
    <div className="flex items-baseline justify-between gap-3 border-b border-border/60 py-1.5 text-[12.5px] last:border-0">
      <span className="text-muted-foreground">{k}</span>
      <span className={cn("text-right font-semibold", mono && "font-mono text-[11.5px]")}>{v}</span>
    </div>
  );
}

/* ── DETAILS expander: hides raw technical inventories (build report §1 rule) ── */
export function Details({
  title = "ADVANCED DETAILS",
  children,
  inline,
  hint,
  defaultOpen = false,
}: {
  title?: string | undefined;
  children: ReactNode;
  /** Renders inside an existing panel (no own card surface). */
  inline?: boolean | undefined;
  /** Short text shown beside the title while collapsed. */
  hint?: string | undefined;
  defaultOpen?: boolean | undefined;
}) {
  const [open, setOpen] = useState(defaultOpen);
  const panelId = useId();
  return (
    <div className={cn(inline ? "eo-disclosure" : "eo-card overflow-hidden")} data-open={open}>
      <button
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={() => setOpen(!open)}
        className={cn(
          "eo-disclosure-btn flex w-full items-center justify-between gap-3 text-left",
          inline ? "py-2.5" : "px-4 py-3 hover:bg-highlight/40",
        )}
      >
        <span className="eo-label text-muted-foreground">{title}</span>
        <span className="flex min-w-0 items-center gap-2">
          {hint && !open && (
            <span className="truncate text-[11px] font-semibold text-subtle">{hint}</span>
          )}
          <ChevronDown
            aria-hidden="true"
            className={cn(
              "eo-chevron h-4 w-4 shrink-0 text-muted-foreground",
              open && "rotate-180 text-cyan",
            )}
          />
        </span>
      </button>
      <div id={panelId} className="eo-expand" data-open={open} inert={!open}>
        <div>
          <div className={cn(inline ? "pb-1" : "px-4 pb-3.5 pt-1")}>
            {children}
          </div>
        </div>
      </div>
    </div>
  );
}

/* ── Modal overlay (WPF Popup/Grid overlays) ── */
export function Modal({
  open,
  onClose,
  title,
  sub,
  children,
  footer,
  width = "max-w-2xl",
  icon,
  tone = "cyan",
}: {
  open: boolean;
  onClose: () => void;
  title: string;
  sub?: string | undefined;
  children: ReactNode;
  footer?: ReactNode | undefined;
  width?: string | undefined;
  /** Small glyph shown in a tinted tile beside the title. */
  icon?: ReactNode | undefined;
  tone?: "cyan" | "success" | "warning" | "danger" | undefined;
}) {
  const dialog = useRef<HTMLDivElement>(null);
  const closeRef = useRef(onClose);
  closeRef.current = onClose;
  const titleId = useId();
  const subId = useId();
  const [visible, setVisible] = useState(open);
  useEffect(() => {
    if (open) {
      setVisible(true);
      return;
    }
    const timer = setTimeout(() => setVisible(false), 200);
    return () => clearTimeout(timer);
  }, [open]);
  useEffect(() => {
    if (!open || !visible) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const elements = () =>
      Array.from(
        dialog.current?.querySelectorAll<HTMLElement>(
          'button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea, a[href], [tabindex]:not([tabindex="-1"])',
        ) ?? [],
      );
    elements()[0]?.focus();
    const h = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        closeRef.current();
      }
      if (e.key !== "Tab") return;
      const targets = elements(),
        first = targets[0],
        last = targets.at(-1);
      if (e.shiftKey && document.activeElement === first) {
        e.preventDefault();
        last?.focus();
      } else if (!e.shiftKey && document.activeElement === last) {
        e.preventDefault();
        first?.focus();
      }
    };
    window.addEventListener("keydown", h);
    return () => {
      window.removeEventListener("keydown", h);
      previous?.focus();
    };
  }, [open, visible]);
  if (!visible || typeof document === "undefined") return null;
  // Portal to <body>: cards use transform / backdrop-filter, which would otherwise trap a
  // position:fixed overlay inside the card.
  return createPortal(
    <div
      className={cn(
        "eo-overlay fixed inset-0 z-50 flex items-center justify-center bg-background/75 p-6 backdrop-blur-sm",
        !open && "eo-dismiss",
      )}
      onClick={onClose}
    >
      <div
        ref={dialog}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        aria-describedby={sub ? subId : undefined}
        className={cn("eo-card eo-modal flex max-h-[86vh] w-full flex-col p-0", width)}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="eo-modal-head flex items-start justify-between gap-4 border-b border-border px-5 py-3.5">
          <div className="flex min-w-0 items-start gap-3">
            {icon && (
              <span aria-hidden="true" className="eo-modal-icon" data-tone={tone}>
                {icon}
              </span>
            )}
            <div className="min-w-0">
              <h2 id={titleId} className="eo-heading">
                {typeof title === "string" ? headingCase(title) : title}
              </h2>
              {sub && (
                <p id={subId} className="mt-0.5 text-xs text-muted-foreground">
                  {sub}
                </p>
              )}
            </div>
          </div>
          <Btn
            onClick={onClose}
            size="sm"
            variant="ghost"
            title="Close dialog (Esc)"
            label="Close dialog"
          >
            <X aria-hidden="true" className="h-4 w-4" />
          </Btn>
        </div>
        <div className="eo-scroll-fade min-h-0 overflow-y-auto px-5 py-4">{children}</div>
        {footer && (
          <div className="flex flex-wrap items-center justify-end gap-2 border-t border-border bg-window/40 px-5 py-3">
            {footer}
          </div>
        )}
      </div>
    </div>,
    document.body,
  );
}

/* ── Backend availability notices ── */
export function SimNotice(_props?: { children?: ReactNode | undefined }) {
  return null;
}

export function notifyBackendRequired(action?: string) {
  toast.info(action ? `${action} unavailable` : "Backend connection required", {
    description:
      "Connect the ERROR OPTIMIZER background service to perform system operations.",
  });
}

/* ── Stepper (workflow progress: done / current / upcoming) ── */
export function Stepper({
  steps,
  current,
  label = "Workflow progress",
  unavailableFrom,
}: {
  steps: string[];
  current: number;
  label?: string | undefined;
  /** Upcoming steps from this index on cannot be reached yet (e.g. no analysis data). */
  unavailableFrom?: number | undefined;
}) {
  const safeSteps = Array.isArray(steps) ? steps : [];
  return (
    <ol aria-label={label} className="eo-stepper flex flex-wrap items-center gap-1.5">
      {safeSteps.map((s, i) => {
        const state =
          i < current
            ? "done"
            : i === current
              ? "current"
              : unavailableFrom !== undefined && i >= unavailableFrom
                ? "unavailable"
                : "upcoming";
        return (
          <li
            key={s}
            data-state={state}
            aria-current={state === "current" ? "step" : undefined}
            className="eo-step flex items-center gap-2 rounded-full border px-2.5 py-1 text-[10px] font-bold uppercase"
          >
            <span className="eo-step-dot flex h-4 w-4 items-center justify-center rounded-full text-[9px]">
              {state === "done" ? (
                <CheckIcon aria-hidden="true" className="h-2.5 w-2.5" strokeWidth={4} />
              ) : (
                i + 1
              )}
            </span>
            {s}
            {state === "done" && <span className="sr-only">(completed)</span>}
            {state === "unavailable" && <span className="sr-only">(unavailable)</span>}
          </li>
        );
      })}
    </ol>
  );
}



export function EmptyState({
  title,
  sub,
  action,
}: {
  title: string;
  sub: string;
  action?: ReactNode | undefined;
}) {
  return (
    <div className="eo-empty flex flex-col items-center justify-center rounded-xl border border-dashed border-border-strong px-6 py-10 text-center">
      <div className="eo-label text-foreground">{title}</div>
      <p className="mt-1 max-w-md text-xs text-muted-foreground">{sub}</p>
      {action && <div className="mt-4">{action}</div>}
    </div>
  );
}

/* Grid with explicit fractional columns, mirroring WPF ColumnDefinitions */
export function Cols({
  cols,
  gap = 12,
  children,
  className,
}: {
  cols: string;
  gap?: number | undefined;
  children: ReactNode;
  className?: string | undefined;
}) {
  return (
    <div className={cn("grid", className)} style={{ gridTemplateColumns: cols, gap }}>
      {children}
    </div>
  );
}

export {
  CatalogFilterDropdown,
  normalizeFilterScope,
  type CatalogFilterScope,
  type CatalogFilterDropdownProps,
} from "./CatalogFilterDropdown";
