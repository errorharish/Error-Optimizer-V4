// Dedicated Installed Applications section for the Unified Debloat Center (/debloat).
// Displays only real backend-reported Windows application inventory; never invents apps.
// Keeps permanent app uninstall strictly separate from Optimize Selected.
import { useMemo, useState } from "react";
import { AlertTriangle, Info, Lock, Minus, Trash2 } from "lucide-react";
import {
  Badge,
  Btn,
  Card,
  Check,
  KV,
  Modal,
  OptEmptyState,
  OptSearch,
  SectionTitle,
  whyDisabled,
} from "./kit";
import { StatusIndicator } from "./StatusIndicator";
import {
  appInitials,
  computeInstalledAppStats,
  filterInstalledApps,
  type InstalledApp,
  type InstalledAppFilter,
} from "@/lib/eo/debloatCenter";
import { toggleInSet } from "@/lib/eo/selection";

const APP_FILTERS: readonly InstalledAppFilter[] = ["All", "Eligible", "Protected", "Unsupported"];

export interface DebloatInstalledAppsProps {
  apps: InstalledApp[] | null;
  loading: boolean;
  connected: boolean;
  desktopHost: boolean;
  unavailableReason: string | null;
  uninstalling: boolean;
  onUninstall: (selected: InstalledApp[]) => Promise<void>;
}

export function DebloatInstalledApps({
  apps,
  loading,
  connected,
  desktopHost,
  unavailableReason,
  uninstalling,
  onUninstall,
}: DebloatInstalledAppsProps) {
  const [query, setQuery] = useState("");
  const [filter, setFilter] = useState<InstalledAppFilter>("All");
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => new Set());
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [inspectApp, setInspectApp] = useState<InstalledApp | null>(null);

  // Drop stale selections whenever backend app inventory updates
  const validSelected = useMemo(() => {
    if (!apps || apps.length === 0) return new Set<string>();
    const eligibleSet = new Set(apps.filter((a) => a.canUninstall).map((a) => a.id));
    const next = new Set<string>();
    for (const id of selectedIds) {
      if (eligibleSet.has(id)) next.add(id);
    }
    return next;
  }, [apps, selectedIds]);

  const stats = useMemo(
    () => (apps ? computeInstalledAppStats(apps, validSelected) : null),
    [apps, validSelected],
  );

  const visibleApps = useMemo(
    () => (apps ? filterInstalledApps(apps, filter, query) : []),
    [apps, filter, query],
  );

  const selectedApps = useMemo(
    () => (apps ? apps.filter((a) => validSelected.has(a.id)) : []),
    [apps, validSelected],
  );

  const uninstallBlocked = whyDisabled(
    [!desktopHost || !connected, "Connect the Windows desktop service to uninstall applications"],
    [!apps, unavailableReason ?? "Installed application inventory has not been supplied by the backend"],
    [loading, "Application inventory scan in progress"],
    [uninstalling, "An application uninstall is already running"],
    [selectedApps.length === 0, "Select at least one eligible application to uninstall"],
  );

  const filterCount = (f: InstalledAppFilter): number | undefined => {
    if (!stats) return undefined;
    if (f === "All") return stats.total;
    if (f === "Eligible") return stats.eligible;
    if (f === "Protected") return stats.protectedCount;
    return stats.unsupportedCount;
  };

  const handleToggle = (app: InstalledApp) => {
    if (!app.canUninstall || uninstalling) return;
    setSelectedIds((prev) => toggleInSet(prev, app.id));
  };

  const handleConfirmUninstall = async () => {
    const targets = [...selectedApps];
    setConfirmOpen(false);
    if (targets.length === 0) return;
    await onUninstall(targets);
    setSelectedIds(new Set());
  };

  return (
    <Card className="eo-dc-apps">
      <SectionTitle
        title="Installed applications"
        badge={stats ? <span className="eo-opt-count tabular-nums">{stats.total}</span> : undefined}
        sub="Separate application inventory (distinct from Debloat catalog above). Uninstall is permanent."
      />

      <dl className="eo-dc-app-stats" aria-label="Installed application inventory summary">
        <div>
          <dt>Total</dt>
          <dd className="tabular-nums">{stats ? stats.total : "—"}</dd>
        </div>
        <div data-tone="cyan">
          <dt>Uninstallable</dt>
          <dd className="tabular-nums">{stats ? stats.eligible : "—"}</dd>
        </div>
        <div>
          <dt>Protected</dt>
          <dd className="tabular-nums">{stats ? stats.protectedCount : "—"}</dd>
        </div>
        <div>
          <dt>Unsupported</dt>
          <dd className="tabular-nums">{stats ? stats.unsupportedCount : "—"}</dd>
        </div>
      </dl>

      <div className="eo-dc-app-toolbar">
        <OptSearch
          label="Search installed applications"
          placeholder="Search by app name or publisher…"
          value={query}
          onChange={setQuery}
        />
        <div className="eo-dc-pills" role="group" aria-label="Application eligibility filter">
          {APP_FILTERS.map((f) => {
            const c = filterCount(f);
            const active = filter === f;
            return (
              <button
                key={f}
                type="button"
                className="eo-dc-pill"
                aria-pressed={active}
                data-active={active ? "true" : undefined}
                onClick={() => setFilter(f)}
              >
                <span>{f === "Eligible" ? "Uninstallable" : f}</span>
                {c !== undefined && <span className="eo-dc-pill-count tabular-nums">{c}</span>}
              </button>
            );
          })}
        </div>
      </div>

      <div className="eo-dc-app-actionbar" role="group" aria-label="Installed application uninstall action">
        <span className="eo-dc-app-seltext" aria-live="polite">
          {stats ? (
            <>
              <b className="tabular-nums text-foreground">{stats.selected}</b> selected of{" "}
              <span className="tabular-nums">{stats.eligible}</span> uninstallable
            </>
          ) : (
            "Awaiting real application inventory from Windows service"
          )}
        </span>
        <div className="eo-dc-app-acts">
          {selectedApps.length > 0 && (
            <Btn
              variant="quiet"
              size="sm"
              disabled={uninstalling}
              onClick={() => setSelectedIds(new Set())}
            >
              Clear
            </Btn>
          )}
          <Btn
            variant="danger"
            size="sm"
            loading={uninstalling}
            disabled={Boolean(uninstallBlocked)}
            disabledReason={uninstallBlocked}
            onClick={() => setConfirmOpen(true)}
          >
            <Trash2 aria-hidden="true" className="h-3.5 w-3.5" />
            Uninstall Selected{selectedApps.length > 0 ? ` (${selectedApps.length})` : ""}
          </Btn>
        </div>
      </div>

      {loading ? (
        <OptEmptyState kind="scanning">
          Scanning installed Windows applications via the desktop service…
        </OptEmptyState>
      ) : !apps ? (
        <OptEmptyState kind="waiting">
          {unavailableReason ??
            (!desktopHost || !connected
              ? "Windows desktop service disconnected. Connect the native service to inspect and uninstall real installed applications."
              : "No installed application inventory has been supplied by the backend service yet.")}
        </OptEmptyState>
      ) : apps.length === 0 ? (
        <OptEmptyState kind="empty">
          The Windows service reported no installed applications for this filter scope.
        </OptEmptyState>
      ) : visibleApps.length === 0 ? (
        <OptEmptyState kind="empty">
          No installed applications match the active search or filter.
        </OptEmptyState>
      ) : (
        <div className="eo-dc-app-list" role="table" aria-label="Installed Windows applications">
          <div className="eo-dc-app-row eo-dc-app-head" role="row">
            <span role="columnheader" aria-label="Selection" />
            <span role="columnheader">Application</span>
            <span role="columnheader">Publisher</span>
            <span role="columnheader">Version</span>
            <span role="columnheader">Type</span>
            <span role="columnheader" className="text-right">Status</span>
          </div>
          {visibleApps.map((app) => {
            const checked = validSelected.has(app.id);
            return (
              <div
                key={app.id}
                role="row"
                className="eo-dc-app-row"
                data-state={app.eligibility}
                data-selected={checked ? "true" : undefined}
                onClick={() => handleToggle(app)}
              >
                <span role="cell" className="eo-dc-app-check" onClick={(e) => e.stopPropagation()}>
                  {app.canUninstall ? (
                    <Check
                      label={`Select ${app.name} for uninstall`}
                      on={checked}
                      disabled={uninstalling}
                      onChange={() => handleToggle(app)}
                    />
                  ) : app.eligibility === "protected" ? (
                    <Lock
                      aria-label="Protected application — cannot be uninstalled"
                      className="h-3.5 w-3.5 text-muted-foreground"
                    />
                  ) : (
                    <Minus
                      aria-label="Unsupported for uninstall"
                      className="h-3.5 w-3.5 text-muted-foreground/60"
                    />
                  )}
                </span>
                <span role="cell" className="eo-dc-app-identity">
                  <span className="eo-dc-app-avatar" aria-hidden="true">
                    {app.iconUrl ? (
                      <img src={app.iconUrl} alt="" className="h-4 w-4 rounded-sm object-contain" />
                    ) : (
                      appInitials(app.name)
                    )}
                  </span>
                  <span className="min-w-0">
                    <span className="eo-dc-app-name" title={app.name}>{app.name}</span>
                    {app.reason && (
                      <span className="eo-dc-app-reason" title={app.reason}>{app.reason}</span>
                    )}
                  </span>
                </span>
                <span role="cell" className="eo-dc-app-cell" title={app.publisher ?? undefined}>
                  {app.publisher ?? "—"}
                </span>
                <span role="cell" className="eo-dc-app-cell font-mono tabular-nums" title={app.version ?? undefined}>
                  {app.version ?? "—"}
                </span>
                <span role="cell" className="eo-dc-app-cell">
                  {app.installType ? (
                    <span className="eo-dc-app-type">{app.installType}</span>
                  ) : (
                    "—"
                  )}
                </span>
                <span role="cell" className="eo-dc-app-status gap-1.5">
                  <StatusIndicator
                    size="sm"
                    tone={
                      app.classification === "UNINSTALL_FAILED"
                        ? "err"
                        : app.classification === "RESTART_REQUIRED" || app.classification === "UNINSTALL_IN_PROGRESS"
                          ? "warn"
                          : app.eligibility === "eligible"
                            ? "info"
                            : "muted"
                    }
                  >
                    {app.classification === "RESTART_REQUIRED"
                      ? "Restart Required"
                      : app.classification === "UNINSTALL_IN_PROGRESS"
                        ? "Uninstalling"
                        : app.classification === "UNINSTALL_FAILED"
                          ? "Uninstall Failed"
                          : app.eligibility === "eligible"
                            ? "Uninstallable"
                            : app.eligibility === "protected"
                              ? "Protected"
                              : "Unsupported"}
                  </StatusIndicator>
                  <button
                    type="button"
                    className="rounded p-1 text-muted-foreground hover:bg-highlight/50 hover:text-foreground"
                    aria-label={`Details for ${app.name}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      setInspectApp(app);
                    }}
                  >
                    <Info aria-hidden="true" className="h-3.5 w-3.5" />
                  </button>
                </span>
              </div>
            );
          })}
        </div>
      )}

      <Modal
        open={confirmOpen}
        onClose={() => setConfirmOpen(false)}
        title="Confirm application uninstall"
        sub={`Permanently remove ${selectedApps.length} selected Windows application${selectedApps.length === 1 ? "" : "s"}.`}
        footer={
          <>
            <Btn variant="quiet" onClick={() => setConfirmOpen(false)}>
              Cancel
            </Btn>
            <Btn
              variant="danger"
              loading={uninstalling}
              disabled={selectedApps.length === 0 || uninstalling}
              onClick={() => void handleConfirmUninstall()}
            >
              <Trash2 aria-hidden="true" className="h-3.5 w-3.5" />
              Confirm Uninstall ({selectedApps.length})
            </Btn>
          </>
        }
      >
        <p className="mb-3 text-xs text-muted-foreground">
          Permanent application removal runs independently from catalog optimizations. Removed
          applications must be reinstalled from the Microsoft Store or vendor installer if needed later.
        </p>
        {selectedApps.some((a) => a.hasSafeguardWarning) && (
          <div className="mb-3 rounded-md border border-warning/40 bg-warning/10 p-2.5 text-xs text-warning">
            <div className="flex items-center gap-1.5 font-semibold">
              <AlertTriangle aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
              <span>Hardware / System Safeguard Notice</span>
            </div>
            <ul className="mt-1 list-disc space-y-0.5 pl-4 text-[11px]">
              {selectedApps
                .filter((a) => a.hasSafeguardWarning && a.safeguardWarningMessage)
                .map((a) => (
                  <li key={`warn-${a.id}`}>{a.safeguardWarningMessage}</li>
                ))}
            </ul>
          </div>
        )}
        {selectedApps.some((a) => a.isRunning) && (
          <div className="mb-3 rounded-md border border-warning/40 bg-warning/10 p-2.5 text-xs text-warning">
            <div className="flex items-center gap-1.5 font-semibold">
              <AlertTriangle aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
              <span>Running applications detected</span>
            </div>
            <p className="mt-1 text-[11px]">
              Close running instances before uninstalling. Running Store apps will not be removed.
            </p>
          </div>
        )}
        <ul className="eo-dc-confirm-list" aria-label="Selected applications to uninstall">
          {selectedApps.map((app) => (
            <li key={app.id} className="eo-dc-confirm-item">
              <span className="eo-dc-app-avatar" aria-hidden="true">{appInitials(app.name)}</span>
              <span className="min-w-0 flex-1">
                <span className="block truncate text-xs font-semibold text-foreground">{app.name}</span>
                <span className="block truncate text-[11px] text-muted-foreground">
                  {[app.publisher, app.version, app.installType].filter(Boolean).join(" · ") || app.id}
                </span>
              </span>
              {app.isRunning && <Badge tone="danger">RUNNING</Badge>}
            </li>
          ))}
        </ul>
      </Modal>

      <Modal
        open={Boolean(inspectApp)}
        onClose={() => setInspectApp(null)}
        title={inspectApp?.name ?? "Application Details"}
        sub={inspectApp?.publisher ?? undefined}
        footer={<Btn variant="quiet" onClick={() => setInspectApp(null)}>Close</Btn>}
      >
        {inspectApp && (
          <div className="space-y-2 text-xs">
            <KV k="Publisher" v={inspectApp.publisher ?? "—"} />
            <KV k="Version" v={inspectApp.version ?? "—"} mono />
            {inspectApp.installDate && <KV k="Install Date" v={inspectApp.installDate} />}
            <KV k="Source / Type" v={[inspectApp.installType, inspectApp.scope].filter(Boolean).join(" · ") || "—"} />
            {inspectApp.installLocation && <KV k="Install Location" v={inspectApp.installLocation} mono />}
            {inspectApp.uninstallMechanism && <KV k="Uninstall Mechanism" v={inspectApp.uninstallMechanism} />}
            {inspectApp.uninstallCommandDisplay && <KV k="Registered Command" v={inspectApp.uninstallCommandDisplay} mono />}
            <KV
              k="Safety Decision"
              v={
                inspectApp.protectionRuleCode
                  ? `${inspectApp.eligibility.toUpperCase()} (${inspectApp.protectionRuleCode})`
                  : inspectApp.eligibility.toUpperCase()
              }
            />
            {inspectApp.reason && <KV k="Reason" v={inspectApp.reason} />}
          </div>
        )}
      </Modal>
    </Card>
  );
}