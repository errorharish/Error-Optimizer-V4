import { useCallback, useEffect, useMemo, useState } from "react";
import { AppWindow, Cog, Lock, RefreshCw } from "lucide-react";
import { subscribeHostEvent, sendHostRequest } from "@/lib/eo/hostRpc";
import { Choice, Inventory, JobStatus, SearchField } from "./shared";
import { useDemo } from "./engine";
import { useProcessMonitor } from "./process-monitor";
import {
  demoProcesses,
  processStatus,
  cleanupCandidates,
  isProtected,
  isKeptRunning,
} from "@/lib/demo";

/** Last scan and next scan are read to the minute, the interval a scan can happen on. */
const clockTime = (value: string) =>
  new Date(value).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
const filters = ["All states", "Protected", "Cleanup eligible", "Not eligible", "Closed"];
const typeFilters = ["All types", "Applications", "Services"];

type LiveProc = {
  componentKey?: string;
  name?: string;
  displayName?: string;
  processName?: string;
  serviceName?: string;
  processId?: number;
  publisher?: string;
  owningApplication?: string;
  memoryMb?: number;
  workingSetMb?: number;
  kind?: number | string;
  isProtected?: boolean;
  protected?: boolean;
  eligible?: boolean;
  status?: string;
  reason?: string;
  iconBase64?: string | null;
  runningState?: number | string;
};

type LiveSnapshot = {
  enabled?: boolean;
  isMonitoring?: boolean;
  startMonitoringOnLogin?: boolean;
  scanIntervalMinutes?: number;
  processes?: LiveProc[];
  discoveredComponents?: LiveProc[];
  protectedComponents?: LiveProc[];
  cleanupCandidates?: LiveProc[];
  activeAppsCount?: number;
  protectedCount?: number;
  candidateCount?: number;
  lastScanUtc?: string | null;
  nextScanUtc?: string | null;
  lastMessage?: string;
};

type ManagedItem = {
  key: string;
  name: string;
  publisher: string;
  memoryMb: number;
  component: string;
  type: "Service" | "Application" | "Driver" | "Process";
  startup: "Automatic" | "Manual";
  processId?: number | undefined;
  serviceName?: string | undefined;
  iconBase64?: string | null | undefined;
  reason?: string | undefined;
  isSystemProtected: boolean;
  isCandidate: boolean;
  isRunning: boolean;
};

function iconDataUrl(iconBase64?: string | null): string | null {
  if (!iconBase64 || typeof iconBase64 !== "string") return null;
  const trimmed = iconBase64.trim();
  if (!trimmed) return null;
  return trimmed.startsWith("data:") ? trimmed : `data:image/png;base64,${trimmed}`;
}

export function ProcessKiller() {
  const { state, update, jobs, hydrated, desktop } = useDemo();
  const monitor = useProcessMonitor();
  const [policies, setPolicies] = useState(false);
  const [q, setQ] = useState("");
  const [filter, setFilter] = useState("All states");
  const [typeFilter, setTypeFilter] = useState("All types");
  const [refreshing, setRefreshing] = useState(false);
  const [liveItems, setLiveItems] = useState<ManagedItem[] | null>(null);
  const [liveMeta, setLiveMeta] = useState<{
    enabled: boolean;
    isMonitoring: boolean;
    scanIntervalMinutes: number;
    activeApps: number | undefined;
    protectedCount: number | undefined;
    candidateCount: number | undefined;
    lastScan: string | null;
    nextScan: string | null;
    lastMessage?: string | null;
  } | null>(null);
  const [nowMs, setNowMs] = useState(() => Date.now());

  const applySnapshot = useCallback((res: unknown) => {
    if (!res || typeof res !== "object") return;
    const snap = Array.isArray(res) ? null : (res as LiveSnapshot);
    const discovered = Array.isArray(res)
      ? (res as LiveProc[])
      : (snap?.discoveredComponents ?? snap?.processes ?? []);
    const protectedList = snap?.protectedComponents ?? [];
    const candidateList = snap?.cleanupCandidates ?? [];

    const protMap = new Map<string, LiveProc>();
    for (const p of protectedList) {
      const k = (p.componentKey || p.displayName || p.name || p.processName || "").toLowerCase();
      if (k) protMap.set(k, p);
    }
    const candMap = new Map<string, LiveProc>();
    for (const p of candidateList) {
      const k = (p.componentKey || p.displayName || p.name || p.processName || "").toLowerCase();
      if (k) candMap.set(k, p);
    }

    const combined = [...discovered, ...protectedList, ...candidateList];
    const seen = new Set<string>();
    const items: ManagedItem[] = [];
    for (let i = 0; i < combined.length; i++) {
      const p = combined[i]!;
      const rawKey = (p.componentKey || p.displayName || p.name || p.processName || `proc-${i}`).toLowerCase();
      if (!rawKey || seen.has(rawKey)) continue;
      seen.add(rawKey);

      const protMatch = protMap.get(rawKey);
      const candMatch = candMap.get(rawKey);
      const name = String(p.displayName || p.name || p.processName || `process-${i}`);
      const isService =
        p.kind === 1 || p.kind === "Service" || (!!p.serviceName && p.serviceName.trim().length > 0);
      const isSystemProtected =
        !!protMatch || !!p.isProtected || !!p.protected || isService;
      const isCandidate = !isSystemProtected && (!!candMatch || p.eligible === true);
      const mem =
        typeof p.workingSetMb === "number"
          ? p.workingSetMb
          : typeof p.memoryMb === "number"
            ? p.memoryMb
            : 0;
      const pid = typeof p.processId === "number" && p.processId > 0 ? p.processId : undefined;
      const serviceName = p.serviceName && p.serviceName.trim() ? p.serviceName.trim() : undefined;
      const isRunning =
        typeof p.runningState === "string"
          ? p.runningState.toLowerCase() !== "stopped"
          : p.runningState !== 1;

      items.push({
        key: rawKey,
        name,
        publisher: p.publisher || p.owningApplication || (isService ? "Windows Service" : "Background Process"),
        memoryMb: mem,
        component: isService ? "Windows Service" : isSystemProtected ? "Protected App" : "Background App",
        type: isService ? "Service" : "Application",
        startup: serviceName ? "Automatic" : "Manual",
        processId: pid,
        serviceName,
        iconBase64: protMatch?.iconBase64 ?? candMatch?.iconBase64 ?? p.iconBase64 ?? null,
        reason: protMatch?.reason ?? candMatch?.reason ?? p.reason,
        isSystemProtected,
        isCandidate,
        isRunning,
      });
    }

    setLiveItems(items);
    if (snap) {
      setLiveMeta({
        enabled: snap.enabled ?? true,
        isMonitoring: snap.isMonitoring ?? false,
        scanIntervalMinutes: snap.scanIntervalMinutes ?? 1,
        activeApps: snap.activeAppsCount,
        protectedCount: snap.protectedCount,
        candidateCount: snap.candidateCount,
        lastScan: snap.lastScanUtc ?? null,
        nextScan: snap.nextScanUtc ?? null,
        lastMessage: snap.lastMessage ?? null,
      });
    }
  }, []);

  const refreshScan = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setRefreshing(true);
    try {
      const res = await sendHostRequest<LiveSnapshot | LiveProc[]>("ai-process-killer:scan");
      applySnapshot(res);
    } catch {
      setLiveItems((prev) => prev ?? []);
    } finally {
      setRefreshing(false);
    }
  }, [desktop.isDesktop, applySnapshot]);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    void refreshScan();
    return subscribeHostEvent("ai-process-killer:status-changed", (payload: unknown) => {
      applySnapshot(payload);
    });
  }, [desktop.isDesktop, refreshScan, applySnapshot]);

  useEffect(() => {
    if (!desktop.isDesktop || !liveMeta?.isMonitoring || !liveMeta?.nextScan) return;
    const id = setInterval(() => setNowMs(Date.now()), 1000);
    return () => clearInterval(id);
  }, [desktop.isDesktop, liveMeta?.isMonitoring, liveMeta?.nextScan]);

  const demoMapped: ManagedItem[] = useMemo(
    () =>
      demoProcesses.map((p) => ({
        key: p.name.toLowerCase(),
        name: p.name,
        publisher: p.publisher,
        memoryMb: 0,
        component: p.component,
        type: p.type,
        startup: p.startup,
        isSystemProtected: isProtected(p.name) || p.type === "Service" || p.type === "Driver",
        isCandidate: cleanupCandidates(state).includes(p.name),
        isRunning: !state.closedProcesses.includes(p.name),
      })),
    [state],
  );

  const procSource = desktop.isDesktop ? (liveItems ?? []) : demoMapped;
  const candidates = desktop.isDesktop
    ? procSource.filter((p) => p.isCandidate && !isKeptRunning(state, p.name)).map((p) => p.name)
    : cleanupCandidates(state);
  const closed = (name: string) => !desktop.isDesktop && state.closedProcesses.includes(name);
  const running =
    desktop.isDesktop && liveMeta?.activeApps !== undefined
      ? liveMeta.activeApps
      : procSource.filter((p) => p.isRunning).length;
  const protectedCount =
    desktop.isDesktop && liveMeta?.protectedCount !== undefined
      ? liveMeta.protectedCount
      : procSource.filter((p) => p.isSystemProtected || isKeptRunning(state, p.name)).length;
  const kept = procSource.filter((p) => isKeptRunning(state, p.name)).length;

  const itemDecision = (p: ManagedItem) => {
    if (!desktop.isDesktop) {
      const demoMatch = demoProcesses.find((d) => d.name === p.name);
      if (demoMatch) return processStatus(state, demoMatch);
    }
    if (p.isSystemProtected) return "Protected";
    if (isKeptRunning(state, p.name)) return "Kept running";
    if (p.isCandidate) return "Cleanup eligible";
    return "Not eligible";
  };

  const visible = procSource.filter((p) => {
    const status = itemDecision(p);
    const matchesState =
      filter === "All states" ||
      (filter === "Protected" && (status === "Protected" || status === "Kept running")) ||
      (filter === "Cleanup eligible" && status === "Cleanup eligible") ||
      (filter === "Not eligible" && (status === "Not eligible" || status === "Not monitored")) ||
      (filter === "Closed" && !p.isRunning);
    const matchesType =
      typeFilter === "All types" ||
      (typeFilter === "Applications" && p.type === "Application") ||
      (typeFilter === "Services" && p.type === "Service");
    const term = q.trim().toLowerCase();
    const matchesQuery =
      !term ||
      `${p.name} ${p.publisher} ${p.serviceName ?? ""} ${p.processId ?? ""}`
        .toLowerCase()
        .includes(term);
    return matchesState && matchesType && matchesQuery;
  });

  const result = jobs["process-clean"] ?? jobs["process-scan"];
  const effectiveMonitoring = desktop.isDesktop ? (liveMeta?.isMonitoring ?? false) : monitor.enabled;
  const effectiveProtection = desktop.isDesktop ? (liveMeta?.enabled ?? true) : true;
  const effectiveInterval = "Fixed (1 minute)";
  const effectiveLast = desktop.isDesktop ? liveMeta?.lastScan : monitor.last;
  const effectiveNext = desktop.isDesktop ? liveMeta?.nextScan : monitor.next;

  const toggleKeepRunning = (name: string) => {
    const nextProtected = !state.settings[`protected:${name}`];
    update((s) => ({
      ...s,
      settings: { ...s.settings, [`protected:${name}`]: nextProtected },
    }));
    if (desktop.isDesktop) {
      sendHostRequest("settings:save", {
        [`protected:${name}`]: nextProtected,
      }).catch(() => {});
    }
  };

  return (
    <>
      <section className="panel">
        <div className="module-head">
          <div>
            <h2 className="accent-title">AI Process Killer</h2>
            <p>
              {desktop.isDesktop
                ? "Intelligently manages unnecessary background applications while protecting active apps, drivers, and Windows services."
                : "Intelligently manages unnecessary background applications while protecting active apps, drivers and Windows services. Demo inventory only."}
            </p>
          </div>
          <div className="badge-row">
            <span className={`label-pill ${hydrated ? "active-pill" : ""}`}>
              <span className="status-dot" aria-hidden="true" />
              Backend: {hydrated ? "Connected" : "Starting"}
            </span>
            <span className={`label-pill ${effectiveProtection ? "active-pill" : ""}`}>
              <span className="status-dot" aria-hidden="true" />
              Protection: {effectiveProtection ? "Active" : "Paused"}
            </span>
            <span className={`label-pill ${effectiveMonitoring ? "active-pill" : ""}`}>
              <span className="status-dot" aria-hidden="true" />
              Monitoring: {effectiveMonitoring ? "Running" : "Off"}
            </span>
          </div>
        </div>
        <div className="process-summary">
          <div>
            <span>ACTIVE APPS</span>
            <b data-testid="active-apps">
              {running} / {candidates.length}
            </b>
          </div>
          <div>
            <span>PROTECTED</span>
            <b data-testid="protected-count">{protectedCount}</b>
          </div>
          <div>
            <span>LAST SCAN</span>
            <b data-testid="last-scan">{effectiveLast ? clockTime(effectiveLast) : "Not scanned"}</b>
          </div>
          <div>
            <span>NEXT SCAN</span>
            <b data-testid="next-scan">
              {effectiveNext
                ? effectiveMonitoring
                  ? `${Math.max(0, Math.ceil((new Date(effectiveNext).getTime() - nowMs) / 1000))}s (${clockTime(effectiveNext)})`
                  : clockTime(effectiveNext)
                : effectiveMonitoring
                  ? "Scheduled (60s)"
                  : "Paused"}
            </b>
          </div>
        </div>
        <div className="monitor-row">
          <p data-testid="monitor-status">
            <span>
              Scan Interval: <b>{effectiveInterval}</b>
              {effectiveMonitoring ? "" : " (automatic monitoring off)"}
            </span>
            <span>
              User Protected Apps: <b>{kept}</b>
            </span>
          </p>
        </div>
      </section>

      <section className="panel">
        <div className="module-head">
          <div>
            <h2 className="accent-title">
              Background Application Intelligence
              <span className="label-pill">{procSource.length}</span>
            </h2>
            <p>Live application and service protection decisions for managed applications.</p>
          </div>
          <div className="module-actions">
            {desktop.isDesktop && (
              <button
                type="button"
                onClick={() => void refreshScan()}
                disabled={refreshing}
              >
                <RefreshCw size={13} className={refreshing ? "action-spin" : ""} aria-hidden="true" />
                {refreshing ? "Scanning…" : "Refresh"}
              </button>
            )}
            <button aria-expanded={policies} onClick={() => setPolicies(!policies)}>
              Policies
            </button>
          </div>
        </div>
        {policies && (
          <div className="inline-config">
            <b>Protected component policies</b>
            <p>
              Essential Windows processes, services, drivers, security software, and applications
              you keep running are never eligible for cleanup.
            </p>
            <p>Scheduled scans follow your configured interval while monitoring is enabled.</p>
          </div>
        )}
        <JobStatus
          testId="process-result"
          job={result}
          idle={
            liveMeta?.lastMessage
              ? `${liveMeta.lastMessage} (${candidates.length} eligible)`
              : candidates.length
                ? `${candidates.length} eligible for cleanup.`
                : "Nothing is eligible for cleanup."
          }
        />
        <div className="toolbar process-toolbar">
          <SearchField value={q} onChange={setQ} placeholder="Search application, service, or PID..." />
          <Choice label="Type filter" value={typeFilter} options={typeFilters} onChange={setTypeFilter} />
          <Choice label="State filter" value={filter} options={filters} onChange={setFilter} />
        </div>
        <Inventory
          headers={["Application / Component", "Type", "State", "Decision"]}
          rowKeys={visible.map((p) => p.key)}
          rows={visible.map((p) => {
            const status = itemDecision(p);
            const safe = status === "Protected" || status === "Kept running";
            const src = iconDataUrl(p.iconBase64);
            const metaParts = [
              p.processId ? `PID ${p.processId}` : null,
              p.serviceName ? `Service: ${p.serviceName}` : null,
              p.publisher,
              p.memoryMb > 0 ? `${p.memoryMb.toFixed(1)} MB` : null,
              p.reason || null,
            ].filter(Boolean);

            return [
              <span className="process-identity" key="name">
                <span className="process-icon" aria-hidden="true">
                  {src ? (
                    <img src={src} alt="" />
                  ) : p.type === "Service" ? (
                    <Cog size={14} />
                  ) : (
                    <AppWindow size={14} />
                  )}
                </span>
                <span className="process-name">
                  <b>{p.name}</b>
                  <small>{metaParts.join(" · ")}</small>
                </span>
              </span>,
              p.type,
              <span className="label-pill" key="state">
                {closed(p.name) ? "Closed (demo)" : p.isRunning ? "Running" : "Stopped"}
              </span>,
              <span className="decision" key="decision">
                <span className={`label-pill ${safe ? "active-pill" : ""}`}>
                  {p.isSystemProtected && <Lock size={11} aria-hidden="true" />}
                  {status}
                </span>
                {!p.isSystemProtected && (
                  <button type="button" onClick={() => toggleKeepRunning(p.name)}>
                    {isKeptRunning(state, p.name) ? "Remove protection" : "Keep Running"}
                  </button>
                )}
              </span>,
            ];
          })}
        />
      </section>
    </>
  );
}
