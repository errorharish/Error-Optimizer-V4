import { useCallback, useEffect, useState, type CSSProperties } from "react";
import { AppWindow, Cpu, Info, Network, ShieldCheck, MemoryStick, Monitor, HardDrive, RotateCw } from "lucide-react";
import { parseHostMessageData, sendHostRequest } from "@/lib/eo/hostRpc";
import {
  Card,
  PageHeader,
  MetricCard,
  LiveGraphsButton,
  HealthScanButton,
  Choice,
  SearchField,
  Toggle,
  Inventory,
  metricOperation,
  timeLabel,
  Badge,
  Catalog,
} from "./shared";
import { useDemo, RunButton, useTelemetry } from "./engine";
import { nexus, tools, isProtected, type Operation } from "@/lib/demo";
import { RamWorkspace } from "./precision";
import { InstalledApplications } from "./installed-apps";
import { HealthGauge } from "./score";
/** Presentation only: the label and colour a simulated score is shown with. */
function healthStatus(score: number): { tone: string; label: string } {
  if (score >= 90) return { tone: "high", label: "Excellent" };
  if (score >= 80) return { tone: "good", label: "Good" };
  if (score >= 70) return { tone: "moderate", label: "Needs Attention" };
  return { tone: "low", label: "Critical" };
}
export function Telemetry() {
  const { state, jobs, desktop } = useDemo();
  const { telemetry, ramTotalGb, available } = useTelemetry();
  const health = state.health;
  const hasLiveHealth = desktop.isDesktop && desktop.health.categories.length > 0;
  const liveScore = desktop.isDesktop ? (desktop.health.score ?? 0) : health.overall;
  const healthJob = jobs["telemetry-scan"];
  const healthRunning = healthJob?.status === "running";
  const overall = desktop.isDesktop && !hasLiveHealth
    ? { tone: "moderate", label: "Pending scan" }
    : healthStatus(liveScore);
  const healthRows = desktop.isDesktop
    ? desktop.health.categories.map((c) => ({
        id: c.name,
        name: c.name,
        score: c.score,
        evidence: c.evidence,
      }))
    : health.categories.map((c) => ({ id: c.id, name: c.name, score: c.score, evidence: "" }));
  const PRIMARY_HEALTH_CATEGORIES = [
    "Memory & Physical RAM",
    "Storage Capacity & Caches",
    "GPU & Display Pipeline",
    "Network Stack & Gateway",
  ];
  const primaryMatches = PRIMARY_HEALTH_CATEGORIES
    .map((name) => healthRows.find((r) => r.name === name))
    .filter((r): r is (typeof healthRows)[number] => !!r);
  const visibleHealthRows =
    primaryMatches.length >= 3 ? primaryMatches.slice(0, 4) : healthRows.slice(0, 4);
  const hwStr = (key: string): string => {
    const v = desktop.hardware?.[key];
    return typeof v === "string" && v.trim()
      ? v.trim()
      : typeof v === "number" && Number.isFinite(v)
        ? String(v)
        : "";
  };
  const hwNum = (key: string): number | null => {
    const v = desktop.hardware?.[key];
    return typeof v === "number" && Number.isFinite(v) ? v : null;
  };
  const ramMax =
    ramTotalGb ?? hwNum("ramUsableGb") ?? hwNum("ramInstalledGb") ?? (desktop.isDesktop ? 0 : 32);
  const metrics = [
    {
      key: "cpu" as const,
      name: "CPU",
      icon: Cpu,
      series: telemetry.cpu,
      unit: "%",
      digits: 0,
      max: 100,
      available: !desktop.isDesktop || available.cpu,
    },
    {
      key: "memory" as const,
      name: "RAM",
      icon: MemoryStick,
      series: telemetry.memory,
      unit: " GB",
      digits: 1,
      max: ramMax > 0 ? ramMax : 32,
      available: !desktop.isDesktop || available.memory,
    },
    {
      key: "gpu" as const,
      name: "GPU",
      icon: Monitor,
      series: telemetry.gpu,
      unit: "%",
      digits: 0,
      max: 100,
      available: !desktop.isDesktop || available.gpu,
    },
    {
      key: "storage" as const,
      name: "Storage",
      icon: HardDrive,
      series: telemetry.storage,
      unit: "%",
      digits: 0,
      max: 100,
      available: !desktop.isDesktop || available.storage,
    },
  ];
  return (
    <>
      <PageHeader
        title="System Telemetry"
        subtitle="Understand every part of your system with clear, technical insight."
      >
        <LiveGraphsButton />
      </PageHeader>
      <div className="welcome-strip">
        <span>
          <Info size={16} />
          {desktop.isDesktop
            ? "Live hardware telemetry and system health from Windows backend."
            : "All measurements and hardware information are simulated demo data."}
        </span>
        <RunButton
          op={metricOperation("telemetry-refresh", "Refresh telemetry")}
          label="Refresh telemetry"
        />
      </div>
      <div className="metric-grid">
        {metrics.map((metric) => {
          const hasSamples = metric.available && metric.series.history.length > 0;
          const peakVal = hasSamples ? Math.max(...metric.series.history) : null;
          const pctUsed =
            metric.key === "memory" && ramMax > 0
              ? (metric.series.value / ramMax) * 100
              : metric.series.value;
          const metricStatus = !metric.available
            ? metric.key === "gpu" || metric.key === "storage"
              ? "Sensor unavailable"
              : "Awaiting telemetry"
            : pctUsed >= 85
              ? "High load"
              : pctUsed >= 60
                ? "Moderate load"
                : "Healthy";
          return (
            <MetricCard
              key={metric.key}
              name={metric.name}
              icon={<metric.icon size={17} />}
              value={metric.available ? metric.series.value.toFixed(metric.digits) : "—"}
              unit={metric.available ? metric.unit : ""}
              series={metric.available ? metric.series.history : []}
              max={metric.max}
              chartUnit={metric.unit === "%" ? "%" : ""}
              note={
                peakVal !== null
                  ? `Peak ${peakVal.toFixed(metric.digits)}${metric.unit}${desktop.isDesktop ? "" : " · simulated"}`
                  : metric.key === "gpu" || metric.key === "storage"
                    ? "Sensor unavailable"
                    : "Awaiting telemetry"
              }
              status={metricStatus}
              valueTestId={`telemetry-${metric.key}-value`}
              chartTestId={`telemetry-${metric.key}-chart`}
            />
          );
        })}
      </div>
      <div className="two-columns">
        <Card
          title="System health check"
          icon={<ShieldCheck size={18} />}
          extra={
            <span className="label-pill">
              {desktop.isDesktop ? "Live Windows data" : "Simulated demo data"}
            </span>
          }
        >
          <div
            className="health-summary"
            data-testid="health-report"
            data-revision={health.revision}
          >
            <HealthGauge score={liveScore} tone={overall.tone} busy={healthRunning} />
            <div className="health-copy">
              <span className="eyebrow">SYSTEM HEALTH SCORE</span>
              <b className={`health-class health-tone-${overall.tone}`}>
                <span className="health-dot" />
                {overall.label}
              </b>
              <p className="muted">
                {healthRows.length === 0 && desktop.isDesktop
                  ? "Run System Health Check to inspect live Windows subsystems"
                  : `Average of ${healthRows.length} categories${desktop.isDesktop ? "" : " · simulated"}`}
              </p>
              <HealthScanButton showResult />
            </div>
          </div>
          {healthRunning && (
            <div className="health-scanning" data-testid="health-scan-progress" role="status">
              <span>
                <span className="spinner" />{" "}
                {desktop.isDesktop ? "Scanning Windows system categories…" : "Scanning demo system categories…"}
              </span>
            </div>
          )}
          {visibleHealthRows.length > 0 && (
            <div className="health-categories">
              {visibleHealthRows.map((category, index) => {
                const status = healthStatus(category.score);
                return (
                  <div
                    className={`health-category health-tone-${status.tone}`}
                    key={category.id}
                    style={{ "--score": `${category.score}%`, "--i": index } as CSSProperties}
                    title={category.evidence || undefined}
                  >
                    <span className="health-category-name">{category.name}</span>
                    <div
                      className="health-meter"
                      role="progressbar"
                      aria-label={`${category.name} score`}
                      aria-valuemin={0}
                      aria-valuemax={100}
                      aria-valuenow={category.score}
                    >
                      <i />
                    </div>
                    <b>{category.score}%</b>
                    <em>
                      <span className="health-dot" />
                      {status.label}
                    </em>
                  </div>
                );
              })}
            </div>
          )}
          <p className="muted health-note">
            {desktop.isDesktop
              ? desktop.health.summary || "Live Windows health telemetry active."
              : `${health.lastScan ? `Last scan ${timeLabel(health.lastScan)} · ` : "Not scanned yet · "}Simulated demo data; no device health is measured.`}
          </p>
        </Card>
        <Card title="System hardware" icon={<Cpu size={18} />}>
          <dl className="system-details">
            {(desktop.isDesktop
              ? (() => {
                  const cores = hwNum("physicalCores");
                  const threads = hwNum("logicalProcessors");
                  const cpuBase = hwStr("cpuName");
                  const cpuDisplay = cpuBase
                    ? cores && threads
                      ? `${cpuBase} · ${cores} cores / ${threads} threads`
                      : cpuBase
                    : "Unavailable";
                  const ramInstalled = hwNum("ramInstalledGb");
                  const ramUsable = hwNum("ramUsableGb");
                  const ramSpec = hwStr("ramSpec");
                  const ramDisplay =
                    ramSpec && ramSpec !== "Unavailable"
                      ? ramInstalled
                        ? `${ramInstalled.toFixed(0)} GB · ${ramSpec}`
                        : ramSpec
                      : ramUsable
                        ? `${ramUsable.toFixed(1)} GB usable`
                        : "Unavailable";
                  const gpuBase = hwStr("gpuName");
                  const gpuDriver = hwStr("gpuDriverVersion");
                  const gpuDisplay = gpuBase
                    ? gpuDriver
                      ? `${gpuBase} · Driver ${gpuDriver}`
                      : gpuBase
                    : "Unavailable";
                  const biosBase = hwStr("biosVersion");
                  const fwType = hwStr("firmwareType");
                  const biosDisplay = biosBase
                    ? fwType && !biosBase.toLowerCase().includes(fwType.toLowerCase())
                      ? `${fwType} · ${biosBase}`
                      : biosBase
                    : fwType || "Unavailable";
                  const osBase = hwStr("osName") || hwStr("osVersion");
                  const osBuild = hwStr("osBuild");
                  const osDisplay = osBase
                    ? osBuild && !osBase.includes(osBuild)
                      ? `${osBase} · Build ${osBuild}`
                      : osBase
                    : "Unavailable";
                  return [
                    ["Processor", cpuDisplay],
                    ["Memory", ramDisplay],
                    ["Graphics", gpuDisplay],
                    ["Storage", hwStr("storageModel") || "Unavailable"],
                    ["Motherboard", hwStr("motherboard") || "Unavailable"],
                    ["BIOS", biosDisplay],
                    ["System", osDisplay],
                  ] as [string, string][];
                })()
              : ([
                  ["Processor", "Intel Core i7-13700K · 16 cores / 24 threads"],
                  ["Memory", "32 GB DDR5 · 5600 MHz"],
                  ["Graphics", "NVIDIA GeForce RTX 4070 · 12 GB"],
                  ["Storage", "Samsung 980 PRO · NVMe · 1 TB"],
                  ["Motherboard", "ASUS PRIME Z790-P"],
                  ["BIOS", "UEFI · Version 1801"],
                  ["System", "Windows 11 Pro · Build 22631"],
                ] as [string, string][])
            ).map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd>{v}</dd>
              </div>
            ))}
          </dl>
        </Card>
      </div>
      <Card title="Technical inventory">
        <Inventory
          headers={["Component", "Identifier", "Status", "Details"]}
          rows={(
            [
              [
                "Processor",
                hwStr("cpuName"),
                hwNum("physicalCores") && hwNum("logicalProcessors")
                  ? `${hwNum("physicalCores")} cores / ${hwNum("logicalProcessors")} threads`
                  : "Live Windows inventory",
              ],
              [
                "Graphics adapter",
                hwStr("gpuName"),
                hwStr("gpuDriverVersion") ? `Driver ${hwStr("gpuDriverVersion")}` : "Live Windows inventory",
              ],
              [
                "Motherboard",
                hwStr("motherboard"),
                hwStr("firmwareType") || "Live Windows inventory",
              ],
              [
                "System firmware",
                hwStr("biosVersion"),
                hwStr("firmwareType") || "UEFI / BIOS",
              ],
              [
                "Operating system",
                hwStr("osName") || hwStr("osVersion"),
                [hwStr("osBuild") ? `Build ${hwStr("osBuild")}` : "", hwStr("osArchitecture")]
                  .filter(Boolean)
                  .join(" · ") || "Live Windows inventory",
              ],
            ] as [string, string, string][]
          ).map(([n, liveId, liveDetail], i) => {
            const id = desktop.isDesktop ? liveId || "Unavailable" : `DEMO-HW-${100 + i}`;
            const isAvailable = !desktop.isDesktop || Boolean(liveId);
            return [
              n,
              id,
              <span className={isAvailable ? "green" : "muted"} key={n}>
                {isAvailable ? "Available" : "Unavailable"}
              </span>,
              desktop.isDesktop ? (isAvailable ? liveDetail : "Not reported by Windows backend") : "Simulated inventory",
            ];
          })}
        />
      </Card>
    </>
  );
}
export function Nexus() {
  return (
    <>
      <PageHeader
        title="NEXUS"
        subtitle="Precision optimization. One connected toolkit."
        eyebrow="THE PERFORMANCE ENGINE"
      />
      <Catalog operations={nexus} showRisk />
    </>
  );
}
export function Tools() {
  return (
    <>
      <PageHeader
        title="Tools"
        subtitle="Purpose-built maintenance tools, ready when you need them."
      />
      <Catalog operations={tools} columns={2} />
    </>
  );
}
export function Registry() {
  const { state, desktop } = useDemo();
  return (
    <>
      <PageHeader
        title="Registry Values"
        subtitle="RAM registry intelligence, with safe recommendations and recovery."
      />
      <div className="welcome-strip">
        <span>
          <ShieldCheck size={17} />
          {desktop.isDesktop
            ? "Windows Registry workspace · Transactional SafetyKernel protection active"
            : "Demo registry workspace · no access to your actual Windows registry"}
        </span>
        <span className="green">
          Transactional backup{" "}
          {state.settings["Automatic Transactional Backup"] ? "enabled" : "disabled"}
        </span>
      </div>
      <RamWorkspace />
    </>
  );
}
type LiveStartupItem = {
  id?: string;
  name?: string;
  displayName?: string;
  source?: string;
  friendlySource?: string;
  path?: string;
  exePath?: string;
  valueName?: string;
  publisher?: string;
  enabled?: boolean;
  state?: number | string;
  category?: string;
  impact?: string;
  isProtected?: boolean;
  isSystemItem?: boolean;
  iconBase64?: string | null;
};

type NormalizedStartupItem = {
  id: string;
  name: string;
  source: string;
  friendlySource: string;
  path: string;
  exePath: string;
  valueName: string;
  publisher: string;
  impact: string;
  enabled: boolean;
  isProtected: boolean;
  iconBase64: string | null;
};

export function Startup() {
  const { state, update, desktop } = useDemo();
  const [q, setQ] = useState("");
  const [filter, setFilter] = useState("All applications");
  const [liveItems, setLiveItems] = useState<NormalizedStartupItem[] | null>(null);
  const [loading, setLoading] = useState(false);
  const [togglingIds, setTogglingIds] = useState<Record<string, boolean>>({});
  const [startupError, setStartupError] = useState<string | null>(null);

  const normalizeItems = useCallback((items: LiveStartupItem[]): NormalizedStartupItem[] => {
    const seen = new Set<string>();
    const normalized: NormalizedStartupItem[] = [];
    items.forEach((item, idx) => {
      const name = item.displayName || item.name || item.valueName || `Startup item ${idx + 1}`;
      const id = item.id || `${item.source ?? "run"}|${item.valueName ?? name}|${idx}`;
      if (seen.has(id.toLowerCase())) return;
      seen.add(id.toLowerCase());
      const enabled =
        typeof item.enabled === "boolean"
          ? item.enabled
          : item.state === 0 || String(item.state ?? "").toLowerCase() === "enabled";
      const rawPub = String(item.publisher ?? "").trim();
      const publisher = !rawPub || rawPub.toLowerCase() === "unknown" ? "Unavailable" : rawPub;
      const rawImpact = String(item.impact ?? "").trim().toUpperCase();
      const impact =
        rawImpact === "HIGH"
          ? "High"
          : rawImpact === "MEDIUM"
            ? "Medium"
            : rawImpact === "LOW"
              ? "Low"
              : "Unmeasured";
      const iconBase64 =
        typeof item.iconBase64 === "string" && item.iconBase64.startsWith("data:image/")
          ? item.iconBase64
          : null;
      normalized.push({
        id,
        name,
        source: item.source || "",
        friendlySource: item.friendlySource || item.source || "Windows Startup",
        path: item.path || "",
        exePath: item.exePath || "",
        valueName: item.valueName || name,
        publisher,
        impact,
        enabled,
        isProtected: !!item.isProtected,
        iconBase64,
      });
    });
    return normalized;
  }, []);

  const loadStartup = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setLoading(true);
    try {
      const items = await sendHostRequest<LiveStartupItem[]>("startup:scan");
      if (Array.isArray(items)) {
        setLiveItems(normalizeItems(items));
        setStartupError(null);
      } else {
        setLiveItems([]);
      }
    } catch (err) {
      setStartupError(err instanceof Error ? err.message : "Failed to scan Windows startup entries.");
    } finally {
      setLoading(false);
    }
  }, [desktop.isDesktop, normalizeItems]);

  useEffect(() => {
    void loadStartup();
  }, [loadStartup]);

  const usingLive = desktop.isDesktop;
  const liveList = liveItems ?? [];
  const liveFiltered = liveList.filter(
    (item) =>
      (item.name.toLowerCase().includes(q.toLowerCase()) ||
        item.publisher.toLowerCase().includes(q.toLowerCase())) &&
      (filter === "All applications" ||
        (filter === "Enabled"
          ? item.enabled
          : filter === "Disabled"
            ? !item.enabled
            : item.isProtected)),
  );
  const apps = Object.entries(state.startup).filter(
    ([name, on]) =>
      name.toLowerCase().includes(q.toLowerCase()) &&
      (filter === "All applications" ||
        (filter === "Enabled" ? on : filter === "Disabled" ? !on : isProtected(name))),
  );
  const highImpactCount = liveList.filter((i) => i.enabled && i.impact === "High").length;
  const anyMeasuredImpact = liveList.some((i) => i.impact !== "Unmeasured");
  return (
    <>
      <PageHeader
        title="Startup Manager"
        subtitle="A faster start begins with fewer distractions."
      />
      <div className="summary-metrics">
        <div>
          <b>
            {usingLive
              ? liveList.filter((i) => i.enabled).length
              : Object.values(state.startup).filter(Boolean).length}
          </b>
          <span>Enabled applications</span>
        </div>
        <div>
          <b>{usingLive ? liveList.filter((i) => i.isProtected).length : 2}</b>
          <span>Protected components</span>
        </div>
        <div>
          <b>
            {usingLive
              ? anyMeasuredImpact
                ? `${highImpactCount} high`
                : "Unmeasured"
              : "12.4 s"}
          </b>
          <span>{usingLive ? "Startup impact" : "Demo boot time"}</span>
        </div>
      </div>
      <Card
        title="Startup applications"
        extra={
          <div className="actions">
            <span className="label-pill">{usingLive ? "Live Windows inventory" : "Demo inventory"}</span>
            {usingLive && (
              <button
                type="button"
                className="text-button"
                onClick={() => void loadStartup()}
                disabled={loading}
                aria-label="Refresh startup inventory"
              >
                <RotateCw size={14} className={loading ? "action-spin" : undefined} />
                {loading ? "Scanning…" : "Refresh"}
              </button>
            )}
          </div>
        }
      >
        <div className="toolbar">
          <SearchField value={q} onChange={setQ} placeholder="Search startup applications..." />
          <Choice
            label="Startup filter"
            value={filter}
            options={["All applications", "Enabled", "Disabled", "Protected"]}
            onChange={setFilter}
          />
        </div>
        {startupError && (
          <p className="warning" role="status">
            {startupError}
          </p>
        )}
        <Inventory
          headers={["Application", "Publisher", "Startup location", "Impact", "Status", "Action"]}
          rowKeys={usingLive ? liveFiltered.map((item) => item.id) : apps.map(([name]) => name)}
          rows={
            usingLive
              ? liveFiltered.map((item) => [
                  <div className="app-name" key={item.id} title={item.exePath || item.path || undefined}>
                    <span className="app-avatar">
                      {item.iconBase64 ? (
                        <img src={item.iconBase64} alt="" className="app-icon-img" />
                      ) : (
                        <AppWindow size={15} aria-hidden="true" />
                      )}
                    </span>
                    <b>{item.name}</b>
                  </div>,
                  item.publisher,
                  <span key={`${item.id}-loc`} title={item.path || undefined}>
                    {item.friendlySource}
                  </span>,
                  item.impact === "Unmeasured" ? (
                    <span key={`${item.id}-imp`} className="muted">
                      Unmeasured
                    </span>
                  ) : (
                    <Badge key={item.id} risk={item.impact as "Low" | "Medium" | "High"} />
                  ),
                  <span key={item.id} className={item.enabled ? "green" : "muted"}>
                    {item.enabled ? "Enabled" : "Disabled"}
                  </span>,
                  <div className="actions" key={item.id}>
                    <Toggle
                      label={`${item.enabled ? "Disable" : "Enable"} ${item.name}`}
                      checked={item.enabled}
                      disabled={!!item.isProtected || !!togglingIds[item.id]}
                      onChange={() => {
                        if (togglingIds[item.id]) return;
                        const prevEnabled = item.enabled;
                        const next = !prevEnabled;
                        setStartupError(null);
                        setTogglingIds((cur) => ({ ...cur, [item.id]: true }));
                        setLiveItems((prev) =>
                          prev
                            ? prev.map((entry) =>
                                entry.id === item.id ? { ...entry, enabled: next } : entry,
                              )
                            : prev,
                        );
                        void sendHostRequest<Record<string, unknown>>("startup:toggle", {
                          id: item.id,
                          source: item.source,
                          path: item.path,
                          valueName: item.valueName || item.name,
                          name: item.name,
                          enable: next,
                        })
                          .then((res) => {
                            if (res?.["ok"] === false || res?.["success"] === false) {
                              throw new Error(
                                (typeof res?.["message"] === "string" && res["message"]) ||
                                  `Failed to ${next ? "enable" : "disable"} ${item.name}.`,
                              );
                            }
                            const verifiedEnabled =
                              typeof res?.["isEnabled"] === "boolean" ? res["isEnabled"] : next;
                            setLiveItems((prev) =>
                              prev
                                ? prev.map((entry) =>
                                    entry.id === item.id ? { ...entry, enabled: verifiedEnabled } : entry,
                                  )
                                : prev,
                            );
                          })
                          .catch((err) => {
                            setLiveItems((prev) =>
                              prev
                                ? prev.map((entry) =>
                                    entry.id === item.id ? { ...entry, enabled: prevEnabled } : entry,
                                  )
                                : prev,
                            );
                            setStartupError(
                              err instanceof Error
                                ? err.message
                                : `Failed to ${next ? "enable" : "disable"} ${item.name}.`,
                            );
                          })
                          .finally(() => {
                            setTogglingIds((cur) => {
                              const copy = { ...cur };
                              delete copy[item.id];
                              return copy;
                            });
                          });
                      }}
                    />
                    {item.isProtected && <span className="muted">Protected</span>}
                  </div>,
                ])
              : apps.map(([name, on]) => [
            <div className="app-name" key={name}>
              <span className="app-avatar">{name.slice(0, 1)}</span>
              <b>{name}</b>
            </div>,
            name.includes("Windows") || name.includes("OneDrive")
              ? "Microsoft Corporation"
              : name.includes("Realtek")
                ? "Realtek Semiconductor"
                : `${name} Inc.`,
            "HKCU / Run",
            <Badge key={name} risk={isProtected(name) ? "High" : "Low"} />,
            <span key={name} className={on ? "green" : "muted"}>
              {on ? "Enabled" : "Disabled"}
            </span>,
            <div className="actions" key={name}>
              <Toggle
                label={`${on ? "Disable" : "Enable"} ${name}`}
                checked={on}
                disabled={isProtected(name)}
                onChange={() =>
                  update((s) => ({
                    ...s,
                    startup: { ...s.startup, [name]: !on },
                  }))
                }
              />
              {isProtected(name) && <span className="muted">Protected</span>}
            </div>,
              ])}
        />
        {usingLive && liveFiltered.length === 0 && !startupError && (
          <p className="empty-activity" role="status">
            {loading ? "Scanning Windows startup entries…" : "No matching Windows startup entries found."}
          </p>
        )}
      </Card>
    </>
  );
}
type LiveNetworkAdapter = {
  name?: string;
  description?: string;
  interfaceType?: string;
  status?: string;
  ipAddress?: string;
  ipv4Address?: string;
  linkSpeed?: string;
  linkSpeedMbps?: string;
  dnsServers?: string[] | string;
  isActivePhysicalAdapter?: boolean;
};

function pickPreferredAdapter(adapters: LiveNetworkAdapter[]): LiveNetworkAdapter | null {
  if (!adapters.length) return null;
  return (
    adapters.find((a) => a.isActivePhysicalAdapter) ??
    adapters.find((a) => a.status === "Up" && !!(a.ipv4Address || a.ipAddress)) ??
    adapters.find((a) => a.status === "Up") ??
    adapters[0] ??
    null
  );
}

export function Utilities() {
  const { desktop } = useDemo();
  const [adapter, setAdapter] = useState<LiveNetworkAdapter | null>(null);
  const [netLoading, setNetLoading] = useState(false);
  const [netError, setNetError] = useState<string | null>(null);

  const loadNetwork = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setNetLoading(true);
    setNetError(null);
    try {
      const res = await sendHostRequest<{
        adapters?: LiveNetworkAdapter[];
      }>("network:scan");
      const list = Array.isArray(res?.adapters) ? res.adapters : [];
      setAdapter(pickPreferredAdapter(list));
    } catch (err) {
      setNetError(err instanceof Error ? err.message : "Failed to query Windows network adapters.");
    } finally {
      setNetLoading(false);
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    void loadNetwork();
  }, [loadNetwork]);

  const hwStr = (k: string) => {
    const v = desktop.hardware?.[k];
    return typeof v === "string" && v.trim() ? v.trim() : "";
  };
  const uefiOp: Operation = desktop.isDesktop
    ? {
        id: "restart-uefi",
        name: "Restart to UEFI",
        description: "Restart Windows directly into UEFI firmware settings.",
        risk: "High",
        group: "Firmware",
        confirmLabel: "Confirm Restart",
        warning: "This closes all open work and restarts your PC into UEFI firmware settings.",
        success: "UEFI firmware restart requested.",
        details: [
          ["Target", "UEFI firmware settings"],
          ["Firmware Mode", hwStr("firmwareType") || "Unavailable"],
          ["BIOS Version", hwStr("biosVersion") || "Unavailable"],
        ],
      }
    : {
        id: "restart-uefi",
        name: "Restart to UEFI",
        description: "Simulated restart into UEFI firmware settings.",
        risk: "High",
        group: "Firmware",
        confirmLabel: "Confirm Restart",
        warning: "On a real PC, this closes your work and restarts into firmware settings.",
        success: "Simulated restart to UEFI finished. Your PC did not restart.",
        details: [
          ["Target", "UEFI firmware settings"],
          ["Mode", "Browser Demo Mode"],
        ],
      };

  const formatSpeed = (a: LiveNetworkAdapter) => {
    const raw = a.linkSpeedMbps || a.linkSpeed || "";
    if (!raw.trim()) return "Unavailable";
    return /bps/i.test(raw) ? raw : `${raw} Mbps`;
  };
  const formatDns = (a: LiveNetworkAdapter) => {
    if (Array.isArray(a.dnsServers)) return a.dnsServers.filter(Boolean).join(", ") || "Unavailable";
    if (typeof a.dnsServers === "string" && a.dnsServers.trim()) return a.dnsServers.trim();
    return "Unavailable";
  };

  return (
    <>
      <PageHeader
        title="System Utilities"
        subtitle="Useful system insights and everyday maintenance in one place."
      />
      <div className="utilities-top">
        <Card title="Network overview" icon={<Network size={18} />}>
          <dl className="system-details">
            {(desktop.isDesktop
              ? adapter
                ? [
                    [
                      "Connection",
                      `${adapter.interfaceType || adapter.name || "Network"} · ${adapter.status || "Unavailable"}`,
                    ],
                    ["Adapter", adapter.description || adapter.name || "Unavailable"],
                    ["Local IP", adapter.ipv4Address || adapter.ipAddress || "Unavailable"],
                    ["Link speed", formatSpeed(adapter)],
                    ["DNS resolver", formatDns(adapter)],
                  ]
                : [
                    ["Connection", netLoading ? "Scanning…" : netError ? "Unavailable" : "No active adapter"],
                    ["Adapter", netLoading ? "Scanning…" : "Unavailable"],
                    ["Local IP", "Unavailable"],
                    ["Link speed", "Unavailable"],
                    ["DNS resolver", "Unavailable"],
                  ]
              : [
                  ["Connection", "Ethernet · Demo connected"],
                  ["Adapter", "Intel Ethernet I225-V"],
                  ["Local IP", "192.168.1.24 (simulated)"],
                  ["Link speed", "1 Gbps"],
                  ["DNS resolver", "Automatic"],
                ]
            ).map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd>{v}</dd>
              </div>
            ))}
          </dl>
          {netError && (
            <p className="warning" role="status">
              {netError}
            </p>
          )}
          <div className="button-row">
            <RunButton
              op={metricOperation("network-refresh", "Refresh network overview")}
              label="Refresh"
              done={() => {
                if (desktop.isDesktop) void loadNetwork();
              }}
            />
            <RunButton
              op={metricOperation("dns-flush", "Flush DNS Cache", "Low", "Network")}
              label="Flush DNS Cache"
            />
          </div>
        </Card>
        <Card title="Manual firmware guidance" icon={<Info size={18} />}>
          <p className="muted">
            {desktop.isDesktop
              ? "Save all open work before restarting into your PC's UEFI firmware settings."
              : "Restart is simulated in browser Demo Mode. Your PC and firmware are never touched."}
          </p>
          <ol className="guidance">
            <li>Identify your motherboard model and current firmware version.</li>
            <li>Visit your manufacturer's official support page and review compatibility.</li>
            <li>Back up important data and follow the manufacturer's instructions.</li>
            <li>Never interrupt power during a firmware update.</li>
          </ol>
          <span className="risk risk-high">Firmware changes require careful manual review</span>
          <div className="button-row">
            <RunButton op={uefiOp} label="Restart to Boot / UEFI" showResult />
          </div>
        </Card>
      </div>
      <InstalledApplications />
    </>
  );
}
