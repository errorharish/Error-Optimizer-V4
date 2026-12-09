// Windows Debloater (/debloat) — Lovable compact glass layout connected to genuine C# Debloat IPC.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link } from "@tanstack/react-router";
import { AlertCircle, History, RotateCcw, SlidersHorizontal } from "lucide-react";
import { toast } from "sonner";
import { runLabel } from "@/lib/eo/actionLabel";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { hasNativeBackend, isDesktopApp, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { TIERS } from "@/lib/eo/data";
import { toggleInSet } from "@/lib/eo/selection";
import {
  DEFAULT_DEBLOAT_BLOCKLIST,
  filterDebloatCatalog,
  formatWindowsVersion,
  normalizeDebloatCatalog,
  normalizeInstalledAppsResponse,
  type DebloatCatalogItem,
  type DebloatCatalogScope,
  type DebloatCatalogSummary,
  type InstalledApp,
} from "@/lib/eo/debloatCenter";
import {
  Badge,
  Btn,
  Card,
  Check,
  Details,
  KV,
  Modal,
  OptActionBar,
  OptAside,
  OptCatalogSummary,
  OptEmptyState,
  OptGroupedList,
  OptItem,
  OptMain,
  OptSearch,
  OptToolbar,
  OptWorkspace,
  PageHeader,
  RiskBadge,
  SectionTitle,
  SelectionBar,
  whyDisabled,
} from "../kit";
import { PremiumSelect, type DropdownOption } from "../dropdown";
import { RunModal, type EmulatorRunRequest, type RunItem } from "../RunModal";
import { DebloatInstalledApps } from "../DebloatInstalledApps";
import { usePageScan } from "../usePageScan";
import { useModedSelection } from "../useSelection";

const DEBLOAT_TIER = TIERS["debloat"]!;

interface DebloatHistoryEntryDto {
  entryId: string;
  timestampUtc: string;
  kind: string;
  targetId: string;
  title: string;
  mechanism: string;
  outcome: string;
  verified: boolean;
  message: string;
}

interface WindowsUpdateControlStatusDto {
  isSupported: boolean;
  isDisabled: boolean;
  partialDriftDetected: boolean;
  state: string;
  liveStatus?: string;
  statusReason: string;
  initialStateSummary: string;
  noAutoUpdateEnabled: boolean;
  auOptionsDisabled: boolean;
  deliveryOptDisabled: boolean;
  controlledServicesCount: number;
  disabledServicesCount: number;
  enabledUpdateTasksCount: number;
  waasMedicPplPresent: boolean;
  softwareDistributionState: string;
  softwareDistributionBackupVerified?: boolean;
  softwareDistributionBackupDir?: string;
  softwareDistributionBackedUpFiles?: number;
  lastBatchId: string;
  serviceDetails?: Array<Record<string, unknown>>;
  taskSummary?: Record<string, unknown>;
  warnings: string[];
  restoreProcedureSummary: string;
}

export function DebloatCenterPage() {
  const connected = useIsBackendConnected();
  const desktopHost = isDesktopApp();
  const mountedRef = useRef(true);
  const scanGenRef = useRef(0);

  // Unified Debloat catalog & installed application inventory state
  const [backendItems, setBackendItems] = useState<DebloatCatalogItem[] | null>(null);
  const [summary, setSummary] = useState<DebloatCatalogSummary | null>(null);
  const [, setWindowsVersion] = useState<string | null>(null);

  const [query, setQuery] = useState("");
  const [category, setCategory] = useState("ALL");
  const [scope, setScope] = useState<DebloatCatalogScope>("ELIGIBLE");
  const [detail, setDetail] = useState<DebloatCatalogItem | null>(null);

  // Shared RunModal workflow (used for both Unified Debloat execution and Uninstall Apps)
  const [runOpen, setRunOpen] = useState(false);
  const [runTitle, setRunTitle] = useState(DEBLOAT_TIER.id);
  const [runItems, setRunItems] = useState<RunItem[]>([]);
  const [runReq, setRunReq] = useState<EmulatorRunRequest | undefined>(undefined);

  // Protected AppX blocklist (tier:debloat-get-blocklist / tier:debloat-save-blocklist)
  const [blockOpen, setBlockOpen] = useState(false);
  const [blockSel, setBlockSel] = useState<Set<string>>(() => new Set(DEFAULT_DEBLOAT_BLOCKLIST.slice(0, 7)));

  // Installed Applications state
  const [installedApps, setInstalledApps] = useState<InstalledApp[] | null>(null);
  const [appsLoading, setAppsLoading] = useState(false);
  const [appsUnavailableReason, setAppsUnavailableReason] = useState<string | null>(null);

  // History & recovery snapshot
  const [history, setHistory] = useState<DebloatHistoryEntryDto[]>([]);

  // Windows Update status snapshot (for optional Run Debloat confirmation checkbox & History restore)
  const [wuStatus, setWuStatus] = useState<WindowsUpdateControlStatusDto | null>(null);
  const [wuBusy, setWuBusy] = useState(false);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const items: DebloatCatalogItem[] = backendItems ?? [];
  const eligibleItems = useMemo(() => items.filter((i) => i.state === "eligible"), [items]);
  const tierSel = useModedSelection<string>("tier:debloat", eligibleItems);
  const { sel, setSel } = tierSel;

  const loadHistory = useCallback(async () => {
    if (!hasNativeBackend()) return;
    try {
      const h = await sendHostRequest<{ success?: boolean; entries?: DebloatHistoryEntryDto[] }>(
        "debloat:history",
        undefined,
        15000,
      );
      if (mountedRef.current && Array.isArray(h?.entries)) {
        setHistory(h.entries);
      }
    } catch {
      // non-fatal history load failure
    }
  }, []);

  const loadWuStatus = useCallback(async () => {
    if (!hasNativeBackend()) return;
    try {
      const status = await sendHostRequest<WindowsUpdateControlStatusDto>("debloat:wu-status", undefined, 15000);
      if (mountedRef.current && status && typeof status === "object") {
        setWuStatus(status);
      }
    } catch {
      // non-fatal status probe
    }
  }, []);

  const fetchInstalledApps = useCallback(async (currentGen: number) => {
    if (!isDesktopApp()) {
      if (!mountedRef.current || currentGen !== scanGenRef.current) return;
      setInstalledApps(null);
      setAppsUnavailableReason(
        "Windows desktop service disconnected. Connect the native service to inspect and uninstall real installed applications.",
      );
      return;
    }

    setAppsLoading(true);
    try {
      const rawApps = await sendHostRequest<unknown>("debloat:apps-scan", undefined, 45000);
      if (!mountedRef.current || currentGen !== scanGenRef.current) return;
      const normalized = normalizeInstalledAppsResponse(rawApps);
      if (normalized) {
        setInstalledApps(normalized);
        setAppsUnavailableReason(null);
      } else {
        setInstalledApps(null);
        setAppsUnavailableReason("Backend returned no structured application inventory.");
      }
    } catch (err) {
      if (!mountedRef.current || currentGen !== scanGenRef.current) return;
      setInstalledApps(null);
      setAppsUnavailableReason(
        err instanceof Error ? err.message : "Installed application scan unavailable.",
      );
    } finally {
      if (mountedRef.current && currentGen === scanGenRef.current) {
        setAppsLoading(false);
      }
    }
  }, []);

  const scan = usePageScan("tier:debloat", async () => {
    const currentGen = ++scanGenRef.current;
    if (!hasNativeBackend()) {
      throw new Error(
        "ERROR OPTIMIZER background service is disconnected. Connect the service to scan Debloat eligibility.",
      );
    }

    const [unifiedRes, sysInfo] = await Promise.all([
      sendHostRequest<Record<string, unknown>>("debloat:unified-scan", undefined, 45000),
      sendHostRequest<Record<string, unknown>>("system:info", undefined, 15000).catch(() => null),
    ]);
    if (!mountedRef.current || currentGen !== scanGenRef.current) return unifiedRes;

    const normalized = normalizeDebloatCatalog(unifiedRes);
    const osLabel = normalized.windowsVersion ?? formatWindowsVersion(sysInfo);

    setBackendItems(normalized.items);
    setSummary(normalized.summary);
    setWindowsVersion(osLabel);
    const embeddedWu = (unifiedRes["windowsUpdateStatus"] ?? unifiedRes["WindowsUpdateStatus"]) as WindowsUpdateControlStatusDto | undefined;
    if (embeddedWu && typeof embeddedWu === "object") {
      setWuStatus(embeddedWu);
    }

    const actionableIds = normalized.items.filter((i) => i.state === "eligible").map((i) => i.id);
    if (tierSel.mode !== "CUSTOM") {
      setSel(new Set(actionableIds));
    } else {
      const actionableSet = new Set(actionableIds);
      setSel((cur) => new Set([...cur].filter((id) => actionableSet.has(id))));
    }

    void sendHostRequest<{ blockedIds?: string[] }>("tier:debloat-get-blocklist", undefined, 15000)
      .then((bl) => {
        if (mountedRef.current && currentGen === scanGenRef.current && Array.isArray(bl?.blockedIds)) {
          setBlockSel(new Set(bl.blockedIds));
        }
      })
      .catch(() => undefined);

    await Promise.all([fetchInstalledApps(currentGen), loadHistory(), loadWuStatus()]);
    return unifiedRes;
  });

  const handleRefresh = useCallback(() => {
    scanGenRef.current += 1;
    setBackendItems(null);
    setSummary(null);
    setSel(new Set());
    scan.refresh();
  }, [scan, setSel]);

  const handleRunUnifiedDebloat = () => {
    if (!hasNativeBackend()) return;
    const chosen = eligibleItems.filter((i) => sel.has(i.id));
    if (chosen.length === 0) return;

    setRunTitle("Debloat");
    setRunItems(
      chosen.map((c) => ({
        id: c.id,
        title: c.name,
        risk: c.risk || "LOW",
        category: c.cat,
        description: c.description,
      })),
    );
    setRunReq({
      route: "debloat:unified-execute",
      payload: { selectedItemIds: chosen.map((c) => c.id) },
      progressEvent: "debloat:progress",
    });
    setRunOpen(true);
  };

  const handleUninstallApps = useCallback(async (selected: InstalledApp[]) => {
    if (!hasNativeBackend() || selected.length === 0) return;
    setRunTitle("Permanent Application Removal");
    setRunItems(
      selected.map((a) => ({
        id: a.id,
        title: a.publisher ? `${a.name} (${a.publisher})` : a.name,
        risk: "HIGH",
      })),
    );
    setRunReq({
      route: "debloat:apps-uninstall",
      payload: {
        appKeys: selected.map((a) => a.id),
        confirmed: true,
      },
      progressEvent: "debloat:progress",
      // Interactive uninstallers wait for the user, as in Programs and Features.
      timeoutMs: 24 * 60 * 60 * 1000,
      dangerWarning:
        "Runs each selected application's registered Windows uninstaller (msiexec /x, EXE uninstaller, or PackageManager RemovePackage) and verifies removal via rescan.",
    });
    setRunOpen(true);
  }, []);

  const categories = useMemo(
    () => ["ALL", ...Array.from(new Set(items.map((i) => i.cat)))],
    [items],
  );

  const visibleItems = useMemo(
    () => filterDebloatCatalog(items, scope, category, query),
    [items, scope, category, query],
  );

  const scopeOptions: DropdownOption<DebloatCatalogScope>[] = useMemo(() => {
    const mk = (label: string, n: number | undefined) => (
      <span className="flex w-full items-center justify-between gap-2 pr-1">
        <span className="font-medium text-foreground">{label}</span>
        {n !== undefined && <span className="eo-dd-count ml-auto">{n}</span>}
      </span>
    );
    return [
      { value: "ELIGIBLE", label: mk("Eligible", summary?.eligible) },
      { value: "OPTIMIZED", label: mk("Optimized", summary?.optimized) },
      { value: "PROTECTED", label: mk("Protected / Ineligible", summary?.protectedCount) },
      { value: "UNSUPPORTED", label: mk("Unsupported", summary?.unsupportedCount) },
      { value: "ALL", label: mk("All entries", summary?.total) },
    ];
  }, [summary]);

  const scopeDisplay = useMemo(() => {
    const map: Record<DebloatCatalogScope, [string, number | undefined]> = {
      ELIGIBLE: ["Eligible", summary?.eligible],
      OPTIMIZED: ["Optimized", summary?.optimized],
      PROTECTED: ["Protected / Ineligible", summary?.protectedCount],
      UNSUPPORTED: ["Unsupported", summary?.unsupportedCount],
      ALL: ["All entries", summary?.total],
    };
    const [label, n] = map[scope];
    return (
      <span className="flex w-full items-center justify-between gap-2">
        <span className="truncate font-medium text-foreground">{label}</span>
        {n !== undefined && <span className="eo-dd-count shrink-0">{n}</span>}
      </span>
    );
  }, [scope, summary]);

  const optimizeBlocked = whyDisabled(
    [!backendItems, "Waiting for the desktop service to report the Debloat catalog"],
    [scan.scanning, "Scan in progress — wait for it to finish"],
    [eligibleItems.length === 0, "No eligible optimizations remain — every catalog entry is already optimal or protected"],
    [!sel.size, "Select at least one eligible optimization to apply"],
  );

  const runStatus: { tone: "pos" | "warn" | "info" | "muted"; label: string; active?: boolean } =
    !connected
      ? { tone: "muted", label: "DISCONNECTED" }
      : scan.scanning
        ? { tone: "warn", label: "SCANNING", active: true }
        : !backendItems
          ? { tone: "muted", label: "AWAITING SCAN" }
          : eligibleItems.length === 0
            ? { tone: "pos", label: "OPTIMAL" }
            : { tone: "info", label: `${eligibleItems.length} READY` };

  const handleToggleItem = (id: string) => {
    if (!eligibleItems.some((it) => it.id === id)) return;
    setSel((s) => toggleInSet(s, id));
  };

  if (scan.error && !backendItems && scan.ready) {
    return (
      <div className="eo-dc space-y-3">
        <PageHeader title="Debloat" scan={{ ...scan, refresh: handleRefresh }} />
        <Card className="border-danger/30 bg-window/80 p-5">
          <div className="flex items-start gap-3">
            <div className="rounded-md bg-danger/10 p-2 text-danger">
              <AlertCircle className="h-5 w-5" />
            </div>
            <div className="min-w-0 flex-1">
              <div className="flex items-center gap-2">
                <h2 className="text-sm font-semibold text-foreground">Debloat Scan Error</h2>
                <Badge tone="danger">BACKEND DIAGNOSTICS</Badge>
              </div>
              <p className="mt-1 text-xs text-muted-foreground">{scan.error}</p>
              <div className="mt-3">
                <Btn variant="primary" size="sm" onClick={handleRefresh}>
                  Retry scan
                </Btn>
              </div>
            </div>
          </div>
        </Card>
      </div>
    );
  }

  return (
    <div className="eo-dc space-y-3">
      <PageHeader
        title="Debloat"
        sub="Debloat optimizations and installed application management."
        scan={{ ...scan, refresh: handleRefresh }}
      />

      <OptWorkspace>
        <OptMain>
          {/* 1. Unified Debloat optimizations + Toolbox tasks */}
          <Card className="eo-opt-panel eo-opt-main eo-dc-catalog">
            <SectionTitle
              title="Debloat optimizations"
              sub="Eligible Windows debloat and customization optimizations."
              guide="tier.debloat"
              badge={backendItems ? <span className="eo-opt-count tabular-nums">{visibleItems.length}</span> : undefined}
              right={
                <Btn
                  variant="quiet"
                  size="sm"
                  onClick={() => setBlockOpen(true)}
                  title="Configure Appx blocklist packages"
                >
                  Blocklist ({blockSel.size})
                </Btn>
              }
            />

            <OptToolbar
              search={
                <OptSearch
                  label="Search Debloat catalog"
                  placeholder="Search optimizations, privacy policies, packages…"
                  value={query}
                  onChange={setQuery}
                />
              }
              filters={
                <>
                  <div className="eo-opt-filter eo-opt-filter-sm">
                    <PremiumSelect
                      label="Debloat category"
                      value={category}
                      onChange={setCategory}
                      options={categories.map((c) => ({
                        value: c,
                        label: c === "ALL" ? "All categories" : c,
                      }))}
                    />
                  </div>
                  <div className="eo-opt-filter">
                    <PremiumSelect<DebloatCatalogScope>
                      label="Eligibility filter"
                      value={scope}
                      onChange={setScope}
                      options={scopeOptions}
                      icon={<SlidersHorizontal aria-hidden="true" className="eo-dd-icon" />}
                      display={scopeDisplay}
                    />
                  </div>
                </>
              }
            />

            <OptActionBar
              selection={
                <SelectionBar
                  count={backendItems ? sel.size : 0}
                  total={backendItems ? eligibleItems.length : 0}
                  moded={tierSel}
                  title="Debloat"
                />
              }
              summary={
                tierSel.highRiskSelectedCount > 0 ? (
                  <span className="font-semibold text-warning">{tierSel.highRiskSelectedCount} high-risk selected</span>
                ) : undefined
              }
              action={
                <Btn
                  variant="primary"
                  disabled={Boolean(optimizeBlocked)}
                  disabledReason={optimizeBlocked}
                  onClick={handleRunUnifiedDebloat}
                >
                  {runLabel("Debloat")}
                </Btn>
              }
            />

            {!backendItems ? (
              <OptEmptyState kind={connected ? "scanning" : "waiting"}>
                {connected
                  ? "Scanning Windows Debloat catalog and toolbox eligibility…"
                  : "Background service connection required to evaluate Debloat targets."}
              </OptEmptyState>
            ) : visibleItems.length === 0 ? (
              <OptEmptyState kind={scope === "ELIGIBLE" && eligibleItems.length === 0 ? "optimal" : "empty"}>
                {scope === "ELIGIBLE" && eligibleItems.length === 0
                  ? "Everything is already optimized."
                  : scope === "OPTIMIZED"
                    ? "No verified already-optimized Debloat entries recorded yet."
                    : scope === "PROTECTED"
                      ? "No protected or policy-locked catalog entries reported."
                      : scope === "UNSUPPORTED"
                        ? "No unsupported catalog entries for this Windows configuration."
                        : "No catalog entries match the active search or filter."}
              </OptEmptyState>
            ) : (
              <OptGroupedList
                label="Debloat optimizations"
                items={visibleItems}
                groupOf={(i) => (category === "ALL" ? i.cat : undefined)}
                render={(i) => (
                  <OptItem
                    key={i.id}
                    name={i.name}
                    purpose={i.description}
                    risk={i.risk}
                    state={i.state}
                    selected={sel.has(i.id)}
                    onToggle={() => handleToggleItem(i.id)}
                    onDetails={() => setDetail(i)}
                  />
                )}
              />
            )}
          </Card>

          {/* 2. Installed Applications (real backend inventory, separate Uninstall Selected flow) */}
          <DebloatInstalledApps
            apps={installedApps}
            loading={appsLoading}
            connected={connected}
            desktopHost={desktopHost}
            unavailableReason={appsUnavailableReason}
            uninstalling={runOpen && runReq?.route === "debloat:apps-uninstall"}
            onUninstall={handleUninstallApps}
          />

          {/* 3. History & Recovery */}
          <Card className="eo-opt-panel">
            <SectionTitle
              title="History & recovery"
              badge={<span className="eo-opt-count tabular-nums">{history.length}</span>}
              sub="Verified debloat executions and backup recovery options."
              right={
                <div className="flex flex-wrap items-center gap-1.5">
                  {(wuStatus?.isDisabled || wuStatus?.partialDriftDetected) && (
                    <Btn
                      size="sm"
                      variant="ghost"
                      disabled={!connected || wuBusy}
                      onClick={async () => {
                        if (!connected || wuBusy) return;
                        setWuBusy(true);
                        try {
                          const res = await sendHostRequest<{
                            success?: boolean;
                            requiresRestart?: boolean;
                            message?: string;
                            updatedStatus?: WindowsUpdateControlStatusDto;
                          }>("debloat:wu-restore", { batchId: wuStatus?.lastBatchId ?? "" }, 60000);
                          if (res?.updatedStatus) setWuStatus(res.updatedStatus);
                          else await loadWuStatus();
                          void loadHistory();
                          if (res?.success) {
                            toast.success("Windows Update defaults restored", {
                              description: res.requiresRestart
                                ? `${res.message ?? "Restored."} System restart recommended.`
                                : (res.message ?? "Restored."),
                            });
                          } else {
                            toast.error("Windows Update restore failed", { description: res?.message ?? "Operation failed." });
                          }
                        } catch (err) {
                          toast.error("Windows Update restore failed", {
                            description: err instanceof Error ? err.message : String(err),
                          });
                        } finally {
                          if (mountedRef.current) setWuBusy(false);
                        }
                      }}
                    >
                      <RotateCcw aria-hidden="true" className="h-3.5 w-3.5" />
                      Restore Windows Update Defaults
                    </Btn>
                  )}
                  <Btn size="sm" variant="quiet" onClick={() => void loadHistory()}>
                    <History aria-hidden="true" className="h-3.5 w-3.5" />
                    Refresh
                  </Btn>
                  <Link to="/$page" params={{ page: "backup-restore" }}>
                    <Btn size="sm" variant="ghost">
                      <RotateCcw aria-hidden="true" className="h-3.5 w-3.5" />
                      Backup &amp; Restore
                    </Btn>
                  </Link>
                </div>
              }
            />
            {history.length === 0 ? (
              <OptEmptyState kind="empty">
                No verified Debloat executions recorded in this session yet.
              </OptEmptyState>
            ) : (
              <div className="divide-y divide-border/60 rounded-lg border border-border max-h-60 overflow-y-auto">
                {history.map((h) => (
                  <div key={h.entryId} className="flex flex-wrap items-center justify-between gap-2 px-3 py-1.5 text-xs">
                    <div className="min-w-0 flex-1">
                      <div className="flex items-center gap-1.5">
                        <span className="font-semibold text-foreground truncate">{h.title}</span>
                        <Badge tone={h.verified ? "success" : h.outcome === "ALREADY_OPTIMIZED" ? "cyan" : "warning"}>
                          {h.outcome}
                        </Badge>
                        <Badge tone="muted">{h.kind}</Badge>
                      </div>
                      <div className="font-mono text-[10.5px] text-muted-foreground truncate">
                        {h.mechanism} · {h.message}
                      </div>
                    </div>
                    <span className="font-mono text-[10.5px] text-muted-foreground shrink-0">
                      {new Date(h.timestampUtc).toLocaleTimeString()}
                    </span>
                  </div>
                ))}
              </div>
            )}
          </Card>
        </OptMain>

        <OptAside label="Debloat catalog summary">
          <OptCatalogSummary
            status={runStatus}
            total={{ label: "Total catalog items", value: summary ? summary.total : "—" }}
            counts={[
              { label: "Eligible", value: summary ? summary.eligible : "—", tone: "cyan" },
              { label: "Selected", value: backendItems ? sel.size : "—" },
              { label: "Optimized", value: summary ? summary.optimized : "—", tone: "success" },
              { label: "Protected", value: summary ? summary.protectedCount : "—" },
              { label: "Unsupported", value: summary ? summary.unsupportedCount : "—" },
            ]}
          />
        </OptAside>
      </OptWorkspace>

      {/* Protected AppX Blocklist Modal */}
      <Modal
        open={blockOpen}
        onClose={() => setBlockOpen(false)}
        title="Appx removal blocklist"
        sub="Select pre-installed package families included when Appx debloat tasks execute."
        footer={
          <>
            <Btn variant="quiet" onClick={() => setBlockOpen(false)}>
              Cancel
            </Btn>
            <Btn
              variant="primary"
              onClick={async () => {
                try {
                  const ids = Array.from(blockSel);
                  await sendHostRequest("tier:debloat-save-blocklist", { blockedIds: ids }, 15000);
                  setBlockOpen(false);
                  toast.success("Debloat blocklist saved", {
                    description: `${ids.length} package${ids.length === 1 ? "" : "s"} queued.`,
                  });
                  scan.refresh();
                } catch (err) {
                  toast.error("Save blocklist failed", {
                    description: err instanceof Error ? err.message : String(err),
                  });
                }
              }}
            >
              Save blocklist
            </Btn>
          </>
        }
      >
        <div className="mb-2 flex justify-end">
          <Btn
            size="sm"
            variant="quiet"
            onClick={() => setBlockSel(new Set(DEFAULT_DEBLOAT_BLOCKLIST.slice(0, 7)))}
          >
            Reset defaults
          </Btn>
        </div>
        <div className="space-y-1.5">
          {DEFAULT_DEBLOAT_BLOCKLIST.map((pkg) => (
            <div
              key={pkg}
              className="flex items-center gap-3 rounded-md border border-border bg-window px-3 py-1.5 font-mono text-xs"
            >
              <Check
                label={`Include ${pkg}`}
                on={blockSel.has(pkg)}
                onChange={() => setBlockSel((s) => toggleInSet(s, pkg))}
              />
              {pkg}
            </div>
          ))}
        </div>
      </Modal>

      {/* Catalog Optimization Details Modal */}
      <Modal
        open={Boolean(detail)}
        onClose={() => setDetail(null)}
        title={detail?.name ?? ""}
        sub={
          detail?.state === "applied"
            ? "Read-only catalog entry · Applied and Verified"
            : detail?.state === "optimal"
              ? "Read-only catalog entry · Already Optimal"
              : detail?.state === "protected"
                ? "Read-only catalog entry · Protected by policy"
                : detail?.state === "unsupported"
                  ? "Read-only catalog entry · Unsupported on this system"
                  : "Debloat optimization entry"
        }
        footer={<Btn variant="quiet" onClick={() => setDetail(null)}>Close</Btn>}
      >
        {detail && (
          <div className="space-y-2">
            <p className="text-xs text-muted-foreground">{detail.description}</p>
            <KV k="Category" v={detail.cat} />
            <KV k="Risk classification" v={<RiskBadge risk={detail.risk} />} />
            <KV
              k="Verification state"
              v={
                detail.currentValue
                  ? `${detail.currentValue} (${detail.eligibilityState ?? detail.state.toUpperCase()})`
                  : detail.eligibilityState ?? detail.state.toUpperCase()
              }
            />
            {detail.targetValue && <KV k="Target value" v={detail.targetValue} mono />}
            {detail.reason && <KV k="Backend reason" v={detail.reason} />}
            <Details>
              <KV k="Canonical operation ID" v={detail.id} mono />
            </Details>
          </div>
        )}
      </Modal>

      {/* Unified Optimization / Uninstall Execution Modal */}
      <RunModal
        open={runOpen}
        onClose={() => {
          setRunOpen(false);
          scan.refresh();
        }}
        profile={runTitle}
        progressKey="debloat"
        confirmTitle={runReq?.route === "debloat:unified-execute" ? "DEBLOAT OPTIMIZATION CONFIRMATION" : undefined}
        count={runItems.length}
        items={runItems}
        emulatorRequest={runReq}
        onCompleteRaw={(raw) => {
          const rec = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
          const updCat = rec["updatedCatalog"] ?? rec["UpdatedCatalog"];
          if (updCat) {
            const norm = normalizeDebloatCatalog(updCat);
            setBackendItems(norm.items);
            setSummary(norm.summary);
            const stillEligible = new Set(norm.items.filter((i) => i.state === "eligible").map((i) => i.id));
            setSel((cur) => new Set([...cur].filter((id) => stillEligible.has(id))));
          }
          const updWu = rec["updatedWindowsUpdateStatus"] ?? rec["UpdatedWindowsUpdateStatus"];
          if (updWu && typeof updWu === "object") {
            setWuStatus(updWu as WindowsUpdateControlStatusDto);
          }
          const updApps = rec["updatedAppsScan"] ?? rec["UpdatedAppsScan"];
          if (updApps) {
            const normApps = normalizeInstalledAppsResponse(updApps);
            if (normApps) setInstalledApps(normApps);
          }
          void loadHistory();
        }}
      />
    </div>
  );
}
