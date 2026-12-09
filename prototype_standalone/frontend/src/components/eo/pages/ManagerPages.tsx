// StartupManagerView, ServiceManagerView, NetworkView, StorageView, ToolsView, ProcessReductionView
import { runLabel } from "@/lib/eo/actionLabel";
import { useEffect, useMemo, useState, useCallback, useRef } from "react";
import { toast } from "sonner";
import type { Risk } from "@/lib/eo/data";
import { hasNativeBackend, useIsBackendConnected, isDesktopApp } from "@/lib/eo/nativeBridge";
import { reconnectBackend } from "@/lib/eo/connectionStore";
import { assertHostActionSucceeded, normalizeBackendExecutionResult, sendHostRequest } from "@/lib/eo/hostRpc";
import { countResults, type ExecutionResult } from "@/lib/eo/executionResult";
import { UniversalOptimizationConfirmModal } from "../UniversalOptimizationConfirmModal";
import { OptimizationProgressModal } from "../OptimizationProgressModal";
import { InlineOptimizationExecution } from "../InlineOptimizationExecution";
import type { InlineExecutionState } from "@/lib/eo/inlineExecutionStore";
import { buildStages, detailRowsFromResult, isTerminal, pendingRows, progressPercent, statusFromResult, type DetailStatus, type ProgressStatus } from "@/lib/eo/progressModel";
import {
  Archive,
  ArrowLeft,
  CheckCircle2,
  Cpu,
  Disc,
  File,
  FileCode2,
  FileText,
  Film,
  FolderKanban,
  HardDrive,
  Image,
  Layers,
  Music,
  Wifi,
  Eraser,
  MemoryStick,
  Monitor,
  MonitorCog,
  Network,
  Package,
  Settings2,
  ShieldAlert,
  ShieldCheck,
  type LucideIcon,
} from "lucide-react";
import {
  Badge,
  Bar,
  Btn,
  Card,
  Check,
  Chips,
  Cols,
  Details,
  EmptyState,
  KV,
  Label,
  Modal,
  PageHeader,
  RiskBadge,
  SearchBox,
  SectionTitle,
  SelectionBar,
  StatTiles,
  Toggle,
  SelectMark,
  whyDisabled,
} from "../kit";
import { PremiumMultiSelect, PremiumSelect, FilterChip } from "../dropdown";
import { usePageScan } from "../usePageScan";
import {
  FILE_TYPES,
  MIN_SIZES,
  SORTS,
  filterFiles,
  type FileType,
  type SampleFile,
} from "@/lib/eo/fileFilters";
import { toggleInSet } from "@/lib/eo/selection";
import { cn } from "@/lib/utils";
import { useModedSelection, usePersistedSelection } from "../useSelection";
import { StatusIndicator } from "../StatusIndicator";

/* ───────── STARTUP MANAGER ───────── */
interface StartupRow {
  name: string;
  pub: string;
  impact: string;
  on: boolean;
  sys: boolean;
  source: string;
  path: string;
  commandLine: string;
  requiresAdmin: boolean;
  fileExists: boolean;
  valueName?: string;
}
const STARTUP: StartupRow[] = [];
const startupRowKey = (r: StartupRow) => `${r.source}|${r.path}|${r.valueName || r.name}`;

export function StartupManagerPage() {
  const connected = useIsBackendConnected();
  const [items, setItems] = useState<StartupRow[]>([]);
  const [f, setF] = useState("ALL");
  const [q, setQ] = useState("");
  const [detail, setDetail] = useState<StartupRow | null>(null);
  const [confirm, setConfirm] = useState<string | null>(null);

  const loadStartup = async () => {
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    const res = (await sendHostRequest("startup:scan", undefined, 25000)) as Array<Record<string, unknown>>;
    if (!Array.isArray(res)) throw new Error("Startup scan did not return an inventory.");
    setItems(
      res.map((r) => {
        const stateRaw = r["state"] ?? r["State"];
        const on =
          stateRaw === 0 ||
          stateRaw === "Enabled" ||
          String(stateRaw).toLowerCase() === "enabled";
        return {
          name: String(r["displayName"] ?? r["DisplayName"] ?? r["valueName"] ?? "Startup Item"),
          pub: String(r["publisher"] ?? r["Publisher"] ?? "Unknown"),
          impact: String(r["impact"] ?? r["Impact"] ?? "UNMEASURED").toUpperCase(),
          on,
          sys: Boolean(r["isSystemItem"] ?? r["IsSystemItem"]),
          source: String(r["source"] ?? r["Source"] ?? ""),
          path: String(r["path"] ?? r["Path"] ?? r["valueName"] ?? ""),
          commandLine: String(r["commandLine"] ?? r["CommandLine"] ?? r["exePath"] ?? ""),
          requiresAdmin: Boolean(r["requiresAdmin"] ?? r["RequiresAdmin"]),
          fileExists: Boolean(r["fileExists"] ?? r["FileExists"]),
          valueName: String(r["valueName"] ?? r["ValueName"] ?? ""),
        };
      }),
    );
  };

  const scan = usePageScan("startup-manager", loadStartup);

  const vis = items.filter(
    (i) =>
      (i.name.toLowerCase().includes(q.toLowerCase()) ||
        i.commandLine.toLowerCase().includes(q.toLowerCase()) ||
        (i.valueName && i.valueName.toLowerCase().includes(q.toLowerCase()))) &&
      (f === "ALL" ||
        (f === "ENABLED" && i.on) ||
        (f === "DISABLED" && !i.on) ||
        (f === "HIGH IMPACT" && i.impact === "HIGH") ||
        (f === "MEDIUM" && i.impact === "MEDIUM") ||
        (f === "LOW" && i.impact === "LOW") ||
        (f === "USER APPS" && !i.sys) ||
        (f === "SYSTEM" && i.sys) ||
        (f === "UNMEASURED" && (i.impact === "UNMEASURED" || i.impact === "UNKNOWN"))),
  );
  const pendingToggles = useRef(new Set<string>());
  const flip = async (key: string) => {
    const entry = items.find((i) => startupRowKey(i) === key);
    if (!entry || pendingToggles.current.has(key)) return; // ignore conflicting concurrent requests
    pendingToggles.current.add(key);
    const enable = !entry.on;
    try {
      const res = (await sendHostRequest(
        "startup:toggle",
        {
          source: entry.source,
          path: entry.path,
          name: entry.valueName || entry.name,
          valueName: entry.valueName || entry.name,
          enable,
        },
        15000,
      )) as { ok?: boolean; success?: boolean; message?: string; isEnabled?: boolean };
      if (res?.ok === false || res?.success === false) {
        throw new Error(res.message ?? `Windows declined to ${enable ? "enable" : "disable"} ${entry.name}.`);
      }
      // The backend reads the Windows state back before replying; update only this row (no full rescan).
      const applied = typeof res?.isEnabled === "boolean" ? res.isEnabled : enable;
      if (applied !== enable) throw new Error(`Windows did not ${enable ? "enable" : "disable"} ${entry.name}.`);
      setItems((s) => s.map((i) => (startupRowKey(i) === key ? { ...i, on: applied } : i)));
      toast.success(`${entry.name} ${enable ? "enabled" : "disabled"}`);
    } catch (err) {
      toast.error("Failed to toggle startup entry", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      pendingToggles.current.delete(key);
    }
  };

  return (
    <div className="space-y-4">
      <PageHeader
        title="Startup Manager"
        sub="Review Windows startup applications and their boot impact."
        scan={scan}
      />
      <StatTiles
        items={[
          { label: "TOTAL APPS", value: connected ? items.length : "—" },
          { label: "ENABLED", value: connected ? items.filter((i) => i.on).length : "—" },
          { label: "DISABLED", value: connected ? items.filter((i) => !i.on).length : "—" },
          {
            label: "HIGH IMPACT",
            value: connected ? items.filter((i) => i.impact === "HIGH").length : "—",
            tone: "danger",
          },
          {
            label: "MEDIUM IMPACT",
            value: connected ? items.filter((i) => i.impact === "MEDIUM").length : "—",
            tone: "warning",
          },
          {
            label: "LOW IMPACT",
            value: connected ? items.filter((i) => i.impact === "LOW").length : "—",
            tone: "cyan",
          },
        ]}
      />
      <Card className="eo-opt-panel">
        <div className="eo-opt-toolbar eo-opt-toolbar-search">
          <SearchBox placeholder="Search startup items…" value={q} onChange={setQ} />
          <Chips
          options={[
            "ALL",
            "ENABLED",
            "DISABLED",
            "HIGH IMPACT",
            "MEDIUM",
            "LOW",
            "USER APPS",
            "SYSTEM",
            "UNMEASURED",
          ]}
          value={f}
          onChange={setF}
        />
        </div>
        <div className="eo-data-table eo-startup-table overflow-hidden rounded-lg border border-border">
          <div
            className="grid items-center gap-3 bg-window px-3 py-2 text-[10px] font-bold tracking-wide text-subtle"
            style={{ gridTemplateColumns: "minmax(0, 1fr) 110px 100px 70px 40px" }}
          >
            <span>APPLICATION</span>
            <span>PUBLISHER</span>
            <span>IMPACT</span>
            <span>TYPE</span>
            <span>ON</span>
          </div>
          {vis.map((i) => (
            <div
              key={startupRowKey(i)}
              className="grid items-center gap-3 border-t border-border px-3 py-2 text-[12.5px]"
              style={{ gridTemplateColumns: "minmax(0, 1fr) 110px 100px 70px 40px" }}
            >
              <button
                className="min-w-0 text-left font-semibold hover:text-cyan"
                onClick={() => setDetail(i)}
              >
                {i.name}
              </button>
              <span className="text-muted-foreground">{i.pub}</span>
              <Badge
                tone={i.impact === "HIGH" ? "danger" : i.impact === "MEDIUM" ? "warning" : "muted"}
              >
                {i.impact}
              </Badge>
              {i.sys ? <Badge tone="cyan">SYSTEM</Badge> : <span />}
              <Toggle
                label={`Startup for ${i.name}`}
                on={i.on}
                onChange={() => (i.sys && i.on ? setConfirm(startupRowKey(i)) : flip(startupRowKey(i)))}
              />
            </div>
          ))}
          {!vis.length && (
            <EmptyState
              title={items.length ? "NO STARTUP ITEMS MATCH CRITERIA" : "NO STARTUP ITEMS SCANNED"}
              sub={
                items.length
                  ? "No startup applications or background entries match your current search."
                  : "Connect the ERROR OPTIMIZER background service to enumerate Windows startup items."
              }
              action={
                items.length ? (
                  <Btn
                    size="sm"
                    onClick={() => {
                      setF("ALL");
                      setQ("");
                    }}
                  >
                    Reset all filters
                  </Btn>
                ) : undefined
              }
            />
          )}
        </div>
      </Card>
      <Modal
        open={!!detail}
        onClose={() => setDetail(null)}
        title={detail?.name ?? ""}
        footer={<Btn onClick={() => setDetail(null)}>Close details</Btn>}
      >
        {detail && (
          <div className="space-y-4">
            <div>
              <Label className="mb-1 text-cyan">
                SECTION 1: APPLICATION IDENTITY & CLASSIFICATION
              </Label>
              <KV k="Category / Type" v={detail.sys ? "System component" : "User app"} />
              <KV k="Publisher" v={detail.pub} />
              <KV
                k="Disk file verification"
                v={detail.fileExists ? "Present on disk" : detail.commandLine ? "Executable missing / virtual" : "Unverified"}
              />
            </div>
            <Details title="SECTION 2–3: STARTUP COMMAND, EXECUTION PATH & REGISTRY SOURCE">
              <p className="font-mono text-[11px] text-muted-foreground">
                {detail.commandLine || detail.path || "Startup command unavailable"}
              </p>
            </Details>
            <div>
              <Label className="mb-1 text-cyan">SECTION 4: SYSTEM IMPACT & REQUIREMENTS</Label>
              <KV k="Boot impact" v={detail.impact} />
              <KV k="Elevated admin" v={detail.requiresAdmin ? "Yes" : "No"} />
              <KV k="Restart required" v="No" />
            </div>
          </div>
        )}
      </Modal>
      <Modal
        open={!!confirm}
        onClose={() => setConfirm(null)}
        title="⚠️ Disable system startup entry?"
        sub="Safety confirmation required"
        footer={
          <>
            <Btn variant="ghost" onClick={() => setConfirm(null)}>
              Cancel
            </Btn>
            <Btn
              variant="danger"
              onClick={() => {
                if (confirm) flip(confirm);
                setConfirm(null);
              }}
            >
              Disable anyway
            </Btn>
          </>
        }
      >
        <p className="text-sm text-muted-foreground">
          This entry is identified as an IMPORTANT SYSTEM OR DRIVER COMPONENT. Disabling it may
          affect hardware features.
        </p>
      </Modal>
    </div>
  );
}

/* ───────── SERVICE MANAGER ───────── */
interface ServiceRow {
  serviceName: string;
  name: string;
  run: boolean;
  safety: string;
  start: string;
  ms: boolean;
  account: string;
  exePath: string;
  dependsOn: string[];
  dependentServices: string[];
}

export function ServiceManagerPage() {
  const connected = useIsBackendConnected();
  const [services, setServices] = useState<ServiceRow[]>([]);
  const [f, setF] = useState("ALL");
  const [q, setQ] = useState("");
  const [d, setD] = useState<ServiceRow | null>(null);
  const [confirm, setConfirm] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const loadServices = async () => {
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    const res = (await sendHostRequest("services:scan", undefined, 30000)) as Array<Record<string, unknown>>;
    if (!Array.isArray(res)) throw new Error("Service scan did not return a service list.");
    setServices(
      res.map((s) => {
        const runRaw = s["runningState"] ?? s["RunningState"];
        const runState = String(runRaw ?? "");
        const run = runState.toLowerCase().includes("running") || runRaw === 0 || runRaw === 4;
        const safetyRaw = String(s["actionSafety"] ?? s["ActionSafety"] ?? "SAFE TO STOP").toUpperCase();
        const startRaw = String(s["startupType"] ?? s["StartupType"] ?? "Manual");
        const depsRaw = s["dependsOn"] ?? s["DependsOn"];
        const depByRaw = s["dependentServices"] ?? s["DependentServices"];
        return {
          serviceName: String(s["serviceName"] ?? s["ServiceName"] ?? s["displayName"] ?? ""),
          name: String(s["displayName"] ?? s["DisplayName"] ?? s["serviceName"] ?? "Service"),
          run,
          safety:
            safetyRaw.includes("DO NOT") || s["isCritical"] === true || s["IsCritical"] === true
              ? "DO NOT STOP"
              : safetyRaw.includes("CAUTION")
                ? "WITH CAUTION"
                : "SAFE TO STOP",
          start: startRaw,
          ms: Boolean(s["isMicrosoft"] ?? s["IsMicrosoft"]),
          account: String(s["account"] ?? s["Account"] ?? "LocalSystem"),
          exePath: String(s["exePath"] ?? s["ExePath"] ?? ""),
          dependsOn: Array.isArray(depsRaw) ? (depsRaw as string[]) : [],
          dependentServices: Array.isArray(depByRaw) ? (depByRaw as string[]) : [],
        };
      }),
    );
  };

  const scan = usePageScan("service-manager", loadServices);

  const mutateServiceState = async (serviceName: string, state: "Start" | "Stop" | "Restart") => {
    setBusy(true);
    try {
      const res = await sendHostRequest("services:change-state", { ServiceName: serviceName, State: state }, 30000);
      assertHostActionSucceeded(res, `Failed to ${state.toLowerCase()} service.`);
      setD(current => current?.serviceName === serviceName ? { ...current, run: state !== "Stop" } : current);
      toast.success(`Service ${state.toLowerCase()} completed`, { description: serviceName });
      await loadServices();
    } catch (err) {
      toast.error(`Failed to ${state.toLowerCase()} service`, { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(false);
    }
  };

  const mutateServiceStartup = async (serviceName: string, startupLabel: string) => {
    const mapped =
      startupLabel === "AUTOMATIC"
        ? "Automatic"
        : startupLabel === "AUTOMATIC (DELAYED)"
          ? "Automatic (Delayed)"
          : startupLabel === "MANUAL"
            ? "Manual"
            : "Disabled";
    setBusy(true);
    try {
      const res = await sendHostRequest("services:set-startup", { ServiceName: serviceName, State: mapped }, 30000);
      assertHostActionSucceeded(res, "Failed to update service startup mode.");
      setD(current => current?.serviceName === serviceName ? { ...current, start: mapped } : current);
      toast.success(`Startup updated to ${mapped}`, { description: serviceName });
      await loadServices();
    } catch (err) {
      toast.error("Failed to set startup type", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setBusy(false);
    }
  };

  const vis = services.filter(
    (s) =>
      (s.name.toLowerCase().includes(q.toLowerCase()) || s.serviceName.toLowerCase().includes(q.toLowerCase())) &&
      (f === "ALL" ||
        (f === "RUNNING" && s.run) ||
        (f === "STOPPED" && !s.run) ||
        s.safety === f ||
        (f === "THIRD PARTY" && !s.ms) ||
        (f === "MICROSOFT" && s.ms) ||
        (f === "DISABLED" && s.start.toLowerCase() === "disabled")),
  );
  const tone = (s: string) =>
    (s === "SAFE TO STOP" ? "success" : s === "WITH CAUTION" ? "warning" : "danger") as
      "success" | "warning" | "danger";
  const ready = services.length > 0;

  return (
    <div className="space-y-4">
      <PageHeader
        title="Service Manager"
        sub="Review Windows services, startup modes, and action safety."
        scan={scan}
      />
      <StatTiles
        items={[
          { label: "TOTAL SERVICES", value: ready ? services.length : "—" },
          { label: "RUNNING", value: ready ? services.filter((s) => s.run).length : "—" },
          { label: "STOPPED", value: ready ? services.filter((s) => !s.run).length : "—" },
          { label: "SAFE TO STOP", value: ready ? services.filter((s) => s.safety === "SAFE TO STOP").length : "—", tone: "cyan" },
          { label: "WITH CAUTION", value: ready ? services.filter((s) => s.safety === "WITH CAUTION").length : "—", tone: "warning" },
          { label: "DO NOT STOP", value: ready ? services.filter((s) => s.safety === "DO NOT STOP").length : "—", tone: "danger" },
        ]}
      />
      <Card>
        <Cols cols="1fr auto" className="mb-3 items-center">
          <SearchBox placeholder="Search services…" value={q} onChange={setQ} />
          <span className="text-[10px] font-bold tracking-widest text-subtle">
            SORT: ACTION SAFETY · NAME · STATE · STARTUP · PUBLISHER
          </span>
        </Cols>
        <Chips
          options={[
            "ALL",
            "RUNNING",
            "STOPPED",
            "SAFE TO STOP",
            "WITH CAUTION",
            "THIRD PARTY",
            "MICROSOFT",
            "DISABLED",
          ]}
          value={f}
          onChange={setF}
        />
        <div className="mt-3 overflow-hidden rounded-lg border border-border">
          <div
            className="grid items-center gap-3 bg-window px-3 py-2 text-[10px] font-bold tracking-wide text-subtle"
            style={{ gridTemplateColumns: "minmax(0, 1fr) 80px 130px 115px" }}
          >
            <span>SERVICE</span>
            <span>STATUS</span>
            <span>STARTUP</span>
            <span>SAFETY</span>
          </div>
          {vis.map((s) => (
            <button
              key={s.name}
              aria-label={s.name}
              onClick={() => setD(s)}
              className="grid w-full items-center gap-3 border-t border-border px-3 py-2 text-left text-[12.5px] hover:bg-window"
              style={{ gridTemplateColumns: "minmax(0, 1fr) 80px 130px 115px" }}
            >
              <span className="font-semibold">{s.name}</span>
              <StatusIndicator tone={s.run ? "pos" : "neg"} active={s.run} size="sm" reserve="RUNNING">
                {s.run ? "RUNNING" : "STOPPED"}
              </StatusIndicator>
              <span className="text-muted-foreground">{s.start}</span>
              <Badge tone={tone(s.safety)}>{s.safety}</Badge>
            </button>
          ))}
          {!vis.length && (
            <EmptyState
              title={connected ? "NO SERVICES MATCH CRITERIA" : "NO SERVICES SCANNED"}
              sub={
                connected
                  ? "No Windows services match your current search query or filter selection."
                  : "Connect the ERROR OPTIMIZER background service to inspect Windows services."
              }
              action={
                connected ? (
                  <Btn
                    size="sm"
                    onClick={() => {
                      setF("ALL");
                      setQ("");
                    }}
                  >
                    Reset all filters
                  </Btn>
                ) : undefined
              }
            />
          )}
        </div>
      </Card>
      <Modal
        open={!!d}
        onClose={() => setD(null)}
        title={d?.name ?? ""}
        width="max-w-3xl"
        footer={
          <>
            <Btn disabled={busy || !d || d?.safety === "DO NOT STOP"} onClick={() => d && void mutateServiceState(d.serviceName, "Start")}>Start</Btn>
            <Btn
              variant={d?.safety === "DO NOT STOP" ? "ghost" : "danger"}
              disabled={busy || d?.safety === "DO NOT STOP"}
              onClick={() => d && setConfirm(d.serviceName)}
            >
              Stop
            </Btn>
            <Btn disabled={busy || !d || d?.safety === "DO NOT STOP"} onClick={() => d && void mutateServiceState(d.serviceName, "Restart")}>Restart</Btn>
            <Btn variant="ghost" onClick={() => setD(null)}>
              Close details
            </Btn>
          </>
        }
      >
        {d && (
          <div className="space-y-4">
            <div>
              <Label className="mb-1 text-cyan">SECTION 1: SERVICE IDENTITY & DESCRIPTION</Label>
              <Cols cols="1fr 1fr">
                <KV k="Publisher" v={d.ms ? "Microsoft" : "Third party"} />
                <KV k="Account context" v={d.account || "LocalSystem"} />
              </Cols>
            </div>
            <Details title="SECTION 2: BINARY & EXECUTION PATH">
              <p className="font-mono text-[11px] text-muted-foreground">
                {d.exePath || "Service binary path unavailable"}
              </p>
            </Details>
            <div>
              <Label className="mb-1 text-cyan">SECTION 3: ACTION SAFETY & RISK ANALYSIS</Label>
              <Cols cols="1fr 1fr">
                <KV k="Windows critical service" v={d.safety === "DO NOT STOP" ? "Yes" : "No"} />
                <KV k="Microsoft signature" v={d.ms ? "Verified" : "—"} />
              </Cols>
            </div>
            <div>
              <Label className="mb-1 text-cyan">SECTION 4: DEPENDENCIES & ACTIVE DEPENDENTS</Label>
              <Cols cols="1fr 1fr">
                <KV k="Depends on" v={d.dependsOn.length ? d.dependsOn.join(", ") : "None"} />
                <KV k="Active dependents" v={String(d.dependentServices.length)} />
              </Cols>
            </div>
            <div>
              <Label className="mb-2 text-cyan">
                SECTION 5: STARTUP CONFIGURATION QUICK ACTIONS
              </Label>
              <div className="flex gap-1.5">
                {["AUTOMATIC", "AUTOMATIC (DELAYED)", "MANUAL", "DISABLED"].map((x) => (
                  <Btn key={x} size="sm" disabled={busy || d.safety === "DO NOT STOP"} onClick={() => void mutateServiceStartup(d.serviceName, x)}>
                    {x}
                  </Btn>
                ))}
              </div>
            </div>
          </div>
        )}
      </Modal>
      <Modal
        open={!!confirm}
        onClose={() => setConfirm(null)}
        title="⚠️ Action requires explicit user confirmation"
        footer={
          <>
            <Btn variant="ghost" onClick={() => setConfirm(null)}>
              Cancel (safe)
            </Btn>
            <Btn
              variant="danger"
              onClick={() => {
                const target = confirm;
                setConfirm(null);
                if (target) void mutateServiceState(target, "Stop");
              }}
            >
              Confirm & proceed
            </Btn>
          </>
        }
      >
        <p className="text-sm text-muted-foreground">
          Stopping “{confirm}” may affect dependent features.
        </p>
      </Modal>
    </div>
  );
}

/* ───────── NETWORK BOOST ───────── */
interface NetTargetRow {
  id: string;
  name: string;
  cat: string;
  state: "OPTIMIZED" | "READY" | "PENDING" | "FAILED" | "REQUIRES_ADMIN" | "UNSUPPORTED" | "ALREADY_OPTIMAL";
  currentValue?: string | undefined;
  readBack?: string | undefined;
  errorMessage?: string | undefined;
  requiresAdmin?: boolean | undefined;
  rollbackAvailable?: boolean | undefined;
}
const NET_FALLBACK: NetTargetRow[] = [];

export function normalizeNetworkTargetState(
  rawStatus: string,
  opts?: { supported?: boolean | undefined; applicable?: boolean | undefined; finalState?: string | undefined; requiresAdmin?: boolean | undefined },
): NetTargetRow["state"] {
  const s = (opts?.finalState || rawStatus || "").trim().toUpperCase();
  if (s === "REQUIRES_ADMIN" || opts?.requiresAdmin) return "REQUIRES_ADMIN";
  if (s === "FAILED" || s === "ERROR" || s === "VERIFICATION_FAILED") return "FAILED";
  if (s === "ALREADY_OPTIMAL" || s === "ALREADY_OPTIMIZED") return "ALREADY_OPTIMAL";
  if (s === "OPTIMIZED" || s === "VERIFIED") return "OPTIMIZED";
  if (s === "READY") return "READY";
  if (
    opts?.supported === false ||
    opts?.applicable === false ||
    s === "UNSUPPORTED" ||
    s === "NOT APPLICABLE" ||
    s === "NOT_APPLICABLE" ||
    s === "INELIGIBLE"
  ) {
    return "UNSUPPORTED";
  }
  return "PENDING";
}

export function networkStateBadgeTone(state: NetTargetRow["state"]): "success" | "warning" | "danger" | "cyan" | "muted" {
  switch (state) {
    case "OPTIMIZED":
    case "ALREADY_OPTIMAL":
      return "success";
    case "READY":
      return "cyan";
    case "REQUIRES_ADMIN":
    case "FAILED":
      return "danger";
    case "UNSUPPORTED":
      return "warning";
    case "PENDING":
    default:
      return "muted";
  }
}

function formatNetworkStatValue(raw: unknown, fallback = "—"): string {
  if (raw === null || raw === undefined) return fallback;
  const s = String(raw).trim();
  if (!s) return fallback;
  if (/measurement\s+unavailable|unavailable/i.test(s)) return "Unavailable";
  if (/not\s+tested/i.test(s)) return "Not Tested";
  // Strip verbose parenthetical MB/s in narrow KPI tiles so numbers never overflow
  return s.replace(/\s*\([^)]*MB\/s\)/i, "").trim();
}

function formatNetworkBadgeLabel(state: NetTargetRow["state"]): string {
  switch (state) {
    case "OPTIMIZED":
      return "Applied & Verified";
    case "ALREADY_OPTIMAL":
      return "Already Optimal";
    case "REQUIRES_ADMIN":
      return "Requires Admin";
    case "UNSUPPORTED":
      return "Unsupported";
    case "FAILED":
      return "Failed";
    case "READY":
      return "Ready";
    case "PENDING":
    default:
      return "Pending";
  }
}

export function NetworkPage() {
  const connected = useIsBackendConnected();
  const [f, setF] = useState("ALL");
  const [q, setQ] = useState("");
  const [running, setRunning] = useState(false);
  const [diag, setDiag] = useState<Record<string, unknown> | null>(null);
  const [adapter, setAdapter] = useState<Record<string, unknown> | null>(null);
  const [targets, setTargets] = useState<NetTargetRow[]>(NET_FALLBACK);
  const [lastOpOutcomes, setLastOpOutcomes] = useState<Record<string, { state: NetTargetRow["state"]; message?: string | undefined; readBack?: string | undefined }>>({});
  const [dnsState, setDnsState] = useState<{
    state: "READY" | "VERIFIED" | "FAILED" | "REQUIRES_ADMIN";
    message?: string | undefined;
    readBack?: string | undefined;
    timestamp?: string | undefined;
  }>({ state: "READY" });

  const loadNetwork = async (preservedOutcomes?: Record<string, { state: NetTargetRow["state"]; message?: string | undefined; readBack?: string | undefined }>) => {
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    setRunning(true);
    try {
      const [planRes, diagRes] = await Promise.allSettled([
        sendHostRequest<Record<string, unknown>>("network:scan", undefined, 25000),
        sendHostRequest<Record<string, unknown>>("network:diagnostics", undefined, 25000),
      ]);
      const plan = planRes.status === "fulfilled" ? planRes.value : null;
      const liveDiag = diagRes.status === "fulfilled" ? diagRes.value : null;
      if (!plan && !liveDiag) {
        const reason = planRes.status === "rejected" ? planRes.reason : diagRes.status === "rejected" ? diagRes.reason : new Error("Network scan failed.");
        throw reason instanceof Error ? reason : new Error(String(reason));
      }
      if (plan) {
        const rawAdapters = plan["adapters"] ?? plan["Adapters"];
        const adapters = Array.isArray(rawAdapters) ? (rawAdapters as Array<Record<string, unknown>>) : [];
        const active = adapters.find((a) => Boolean(a["isActivePhysicalAdapter"] ?? a["IsActivePhysicalAdapter"])) ?? adapters[0] ?? null;
        if (active) setAdapter(active);
        const planDiag = plan["diagnostics"] ?? plan["Diagnostics"];
        if (planDiag && typeof planDiag === "object") setDiag(planDiag as Record<string, unknown>);
        const outcomes = preservedOutcomes ?? lastOpOutcomes;
        const rawActs = plan["actions"] ?? plan["Actions"];
        const acts = Array.isArray(rawActs) ? (rawActs as Array<Record<string, unknown>>) : [];
        const dnsFlushAct = acts.find((a) => String(a["id"] ?? a["Id"] ?? "").toLowerCase() === "net.dns.cacheflush");
        const lastFlushTime = plan["lastDnsFlushTime"] ?? plan["LastDnsFlushTime"];
        if (dnsFlushAct) {
          const dnsRaw = String(dnsFlushAct["finalState"] ?? dnsFlushAct["status"] ?? "READY").toUpperCase();
          if (dnsRaw === "FAILED") {
            setDnsState({ state: "FAILED", message: String(dnsFlushAct["recommendationReason"] ?? "") });
          } else if (lastFlushTime) {
            setDnsState((prev) => prev.state === "FAILED" || prev.state === "REQUIRES_ADMIN" ? prev : { ...prev, state: "VERIFIED", timestamp: String(lastFlushTime) });
          }
        }
        setTargets(
          acts
            .filter((a) => !Boolean(a["isStatelessAction"] ?? a["IsStatelessAction"]))
            .map((a) => {
              const id = String(a["id"] ?? a["Id"] ?? a["name"] ?? a["Name"] ?? "");
              const rawSt = String(a["finalState"] ?? a["FinalState"] ?? a["status"] ?? a["Status"] ?? a["eligibilityState"] ?? a["EligibilityState"] ?? "").toUpperCase();
              const baseState = normalizeNetworkTargetState(rawSt, {
                supported: a["supported"] !== false && a["Supported"] !== false,
                applicable: a["isApplicable"] !== false && a["IsApplicable"] !== false && a["applicable"] !== false && a["Applicable"] !== false,
                finalState: String(a["finalState"] ?? a["FinalState"] ?? ""),
                requiresAdmin: rawSt === "REQUIRES_ADMIN",
              });
              const prior = outcomes[id];
              const finalState: NetTargetRow["state"] =
                baseState !== "PENDING"
                  ? baseState
                  : prior && (prior.state === "FAILED" || prior.state === "REQUIRES_ADMIN")
                    ? prior.state
                    : baseState;
              return {
                id,
                name: String(a["name"] ?? a["Name"] ?? a["description"] ?? a["Description"] ?? ""),
                cat: String(a["category"] ?? a["Category"] ?? "TCP/IP").toUpperCase(),
                state: finalState,
                currentValue: String(a["currentValue"] ?? a["CurrentValue"] ?? ""),
                readBack: prior?.readBack || String(a["currentValue"] ?? a["CurrentValue"] ?? ""),
                errorMessage: prior?.message || (finalState === "UNSUPPORTED" ? String(a["recommendationReason"] ?? a["RecommendationReason"] ?? "") : undefined),
                requiresAdmin: Boolean(a["requiresAdmin"] ?? a["RequiresAdmin"] ?? (finalState === "REQUIRES_ADMIN")),
                rollbackAvailable: Boolean(a["rollbackAvailable"] ?? a["RollbackAvailable"] ?? true),
              };
            })
            .filter((x) => Boolean(x.id)),
        );
      }
      if (liveDiag) setDiag(liveDiag);
    } finally {
      setRunning(false);
    }
  };

  const scan = usePageScan("network", () => loadNetwork());
  const tested = scan.ready || Boolean(diag);
  const vis = targets.filter((n) => {
    const matchesSearch = n.name.toLowerCase().includes(q.toLowerCase());
    if (!matchesSearch) return false;
    if (f === "ALL") return true;
    if (n.cat === f || n.state === f) return true;
    if (f === "TCP/IP") return n.cat.includes("TCP") || n.cat.includes("INTERFACE");
    if (f === "MMCSS") return n.cat.includes("MMCSS") || n.cat.includes("MULTIMEDIA");
    if (f === "HARDWARE") return n.cat.includes("HARDWARE");
    if (f === "DNS") return n.cat.includes("DNS");
    if (f === "OPTIMIZED") return n.state === "OPTIMIZED" || n.state === "ALREADY_OPTIMAL";
    return false;
  });

  const pendingNet = targets.filter((t) => t.state === "PENDING" || t.state === "FAILED" || t.state === "REQUIRES_ADMIN");
  const [netConfirm, setNetConfirm] = useState(false);
  const [netRun, setNetRun] = useState<NetRunState | null>(null);
  const [showNetRun, setShowNetRun] = useState(false);
  const netRunning = netRun !== null && !isTerminal(netRun.status);

  const requestNetworkRun = () => {
    if (netRunning) return;
    if (!pendingNet.length) {
      toast.info("No pending or failed network targets require optimization");
      return;
    }
    void optimizePendingNetwork(pendingNet);
  };

  const optimizePendingNetwork = async (pending: NetTargetRow[]) => {
    if (!pending.length || netRunning) return;
    setRunning(true);
    const done = new Map<string, { status: DetailStatus; message?: string | undefined }>();
    const nextOutcomes: Record<string, { state: NetTargetRow["state"]; message?: string | undefined; readBack?: string | undefined }> = {};
    setNetRun({ status: "Running", ops: pending, done: new Map(done), current: pending[0]?.name });
    setShowNetRun(true);
    let ok = 0;
    let failed = 0;
    let requiresAdminCount = 0;
    for (const item of pending) {
      setNetRun((r) => (r ? { ...r, current: item.name } : r));
      try {
        const res = (await sendHostRequest("network:apply", { id: item.id }, 25000)) as {
          success?: boolean;
          Success?: boolean;
          message?: string;
          Message?: string;
          errorMessage?: string;
          ErrorMessage?: string;
          finalState?: string;
          FinalState?: string;
          errorCode?: string;
          ErrorCode?: string;
          readBackResult?: string;
          ReadBackResult?: string;
          verifiedState?: string;
          VerifiedState?: string;
          requiresAdmin?: boolean;
          RequiresAdmin?: boolean;
        };
        const isOk = res?.success === true || res?.Success === true;
        const msg = res?.errorMessage ?? res?.ErrorMessage ?? res?.message ?? res?.Message;
        const readBack = res?.readBackResult ?? res?.ReadBackResult ?? res?.verifiedState ?? res?.VerifiedState;
        const st = normalizeNetworkTargetState(String(res?.finalState ?? res?.FinalState ?? (isOk ? "OPTIMIZED" : "FAILED")), {
          finalState: res?.finalState ?? res?.FinalState,
          requiresAdmin: Boolean(res?.requiresAdmin ?? res?.RequiresAdmin ?? res?.errorCode === "REQUIRES_ADMIN"),
        });
        if (isOk) {
          ok++;
          nextOutcomes[item.id] = { state: st === "ALREADY_OPTIMAL" ? "ALREADY_OPTIMAL" : "OPTIMIZED", message: msg, readBack };
          done.set(item.id, { status: "completed", message: readBack ? `${msg ?? "Verified"} (Readback: ${readBack})` : msg });
        } else if (st === "UNSUPPORTED") {
          nextOutcomes[item.id] = { state: "UNSUPPORTED", message: msg, readBack };
          done.set(item.id, { status: "skipped", message: msg ?? "Unsupported on this system/hardware." });
        } else {
          failed++;
          if (st === "REQUIRES_ADMIN") requiresAdminCount++;
          nextOutcomes[item.id] = { state: st === "REQUIRES_ADMIN" ? "REQUIRES_ADMIN" : "FAILED", message: msg, readBack };
          done.set(item.id, {
            status: "failed",
            message: msg ?? (st === "REQUIRES_ADMIN" ? "Requires administrator privileges." : "The service declined this change."),
          });
        }
      } catch (err) {
        failed++;
        const msg = err instanceof Error ? err.message : String(err);
        const needAdmin = /admin|elevat|access is denied|unauthorized/i.test(msg);
        nextOutcomes[item.id] = { state: needAdmin ? "REQUIRES_ADMIN" : "FAILED", message: msg };
        done.set(item.id, { status: "failed", message: msg });
      }
      setNetRun((r) => (r ? { ...r, done: new Map(done) } : r));
    }
    setLastOpOutcomes(nextOutcomes);
    setNetRun((r) => (r ? { ...r, status: "Verifying", current: "Reading network targets back" } : r));
    await loadNetwork(nextOutcomes);
    setRunning(false);
    setNetRun((r) => (r ? { ...r, status: ok === 0 && failed > 0 ? "Failed" : failed > 0 ? "Completed with warnings" : "Completed", current: undefined } : r));
    if (ok > 0 && failed === 0) {
      toast.success(`Applied ${ok} network optimization${ok === 1 ? "" : "s"}`);
    } else if (ok > 0 && failed > 0) {
      toast.warning(`Applied ${ok} network optimization${ok === 1 ? "" : "s"} with ${failed} failure${failed === 1 ? "" : "s"}`, {
        description: requiresAdminCount > 0 ? `${requiresAdminCount} target(s) require administrator privileges.` : "Review per-item readback details below.",
      });
    } else if (failed > 0) {
      toast.error("Network optimizations failed", {
        description: requiresAdminCount > 0
          ? `${requiresAdminCount} operation(s) require administrator privileges.`
          : `${failed} operation${failed === 1 ? "" : "s"} failed verification.`,
      });
    } else {
      toast.info("No network optimizations applied");
    }
  };

  const flushDnsCache = async () => {
    setRunning(true);
    try {
      const res = (await sendHostRequest("network:flush-dns", undefined, 15000)) as {
        success?: boolean;
        Success?: boolean;
        message?: string;
        Message?: string;
        errorMessage?: string;
        finalState?: string;
        errorCode?: string;
        readBackResult?: string;
        requiresAdmin?: boolean;
        timestamp?: string;
      };
      const isOk = res?.success === true || res?.Success === true;
      const errMsg = res?.errorMessage ?? res?.message ?? res?.Message;
      if (!isOk) {
        const needAdmin = Boolean(res?.requiresAdmin || res?.errorCode === "REQUIRES_ADMIN" || res?.finalState === "REQUIRES_ADMIN");
        setDnsState({
          state: needAdmin ? "REQUIRES_ADMIN" : "FAILED",
          message: errMsg ?? "DNS flush failed.",
          readBack: res?.readBackResult,
        });
        toast.error(needAdmin ? "DNS flush requires administrator privileges" : "DNS flush failed", {
          description: errMsg ?? "Windows declined the DNS resolver cache flush.",
        });
        return;
      }
      setDnsState({
        state: "VERIFIED",
        message: res?.message ?? "Windows DNS resolver cache flushed and verified.",
        readBack: res?.readBackResult,
        timestamp: res?.timestamp,
      });
      toast.success("Windows DNS resolver cache flushed", {
        description: res?.readBackResult || res?.message,
      });
      void loadNetwork();
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      const needAdmin = /admin|elevat|access is denied|unauthorized/i.test(msg);
      setDnsState({ state: needAdmin ? "REQUIRES_ADMIN" : "FAILED", message: msg });
      toast.error("DNS flush failed", { description: msg });
    } finally {
      setRunning(false);
    }
  };

  return (
    <div className="space-y-4">
      <PageHeader
        title="Network Boost"
        sub="Inspect network diagnostics and optimize TCP/IP, MMCSS, and adapter settings."
        scan={scan}
      />
      {!connected && (
        <Card className="border border-warning/40 bg-warning/10 p-3">
          <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
            <span className="text-warning">
              <strong>Provider Unavailable</strong> — Desktop network optimization service is disconnected. Reconnect to scan adapters and verify readback.
            </span>
            <Btn size="sm" variant="primary" onClick={() => void reconnectBackend().then(() => loadNetwork())}>
              Reconnect / Retry
            </Btn>
          </div>
        </Card>
      )}
      <Card>
        <SectionTitle
          title="NETWORK OVERVIEW"
          sub={
            adapter
              ? `${String(adapter["name"] ?? adapter["description"] ?? "Network adapter scanned")}${diag?.["statusSummary"] ? ` · ${String(diag["statusSummary"])}` : ""}`
              : tested
                ? String(diag?.["statusSummary"] ?? "Network adapter scanned")
                : connected
                  ? "Connected · Ready to scan network adapters"
                  : "Provider Unavailable"
          }
          right={
            <StatusIndicator
              tone={
                !connected
                  ? "warn"
                  : !tested
                    ? "info"
                    : /POOR|UNREACHABLE|DISCONNECTED/i.test(String(diag?.["networkHealth"] ?? ""))
                      ? "err"
                      : /DEGRADED|NOT TESTED/i.test(String(diag?.["networkHealth"] ?? ""))
                        ? "warn"
                        : "pos"
              }
            >
              {!connected
                ? "PROVIDER UNAVAILABLE"
                : tested
                  ? String(diag?.["networkHealth"] ?? "ONLINE")
                  : "AWAITING SCAN"}
            </StatusIndicator>
          }
        />
        <StatTiles
          items={[
            { label: "LATENCY", value: formatNetworkStatValue(diag?.["latencyMs"] ?? diag?.["internetPingMs"]) },
            { label: "JITTER", value: formatNetworkStatValue(diag?.["jitterMs"]) },
            { label: "LOSS", value: formatNetworkStatValue(diag?.["packetLossPercent"]) },
            { label: "DNS TIME", value: formatNetworkStatValue(diag?.["dnsResolutionMs"]) },
            {
              label: "DOWN · Mbps",
              value: formatNetworkStatValue(diag?.["downloadThroughputMbps"]),
              sub: adapter?.["linkSpeedMbps"] ? `Link ${String(adapter["linkSpeedMbps"])}` : undefined,
              tone: "cyan",
            },
            { label: "UP · Mbps", value: formatNetworkStatValue(diag?.["uploadThroughputMbps"]), tone: "cyan" },
          ]}
        />
        <Details inline title="Interface & target inventory" hint={adapter ? String(adapter["status"] ?? "Up") : "Awaiting network detection"}>
          <div className="grid grid-cols-2 gap-x-3.5">
            <KV k="Gateway" v={String(adapter?.["gateway"] || "Not detected")} />
            <KV k="IPv4" v={String(adapter?.["ipv4Address"] || "Unavailable")} />
            <KV k="DNS servers" v={String(adapter?.["dnsServers"] || "Unavailable")} />
            <KV k="Target catalog" v={`${targets.length} targets configured`} />
            <KV
              k="Target status"
              v={[
                `${targets.filter((x) => x.state === "OPTIMIZED" || x.state === "ALREADY_OPTIMAL").length} optimized`,
                `${targets.filter((x) => x.state === "PENDING" || x.state === "READY").length} pending`,
                ...(targets.some((x) => x.state === "FAILED") ? [`${targets.filter((x) => x.state === "FAILED").length} failed`] : []),
                ...(targets.some((x) => x.state === "REQUIRES_ADMIN") ? [`${targets.filter((x) => x.state === "REQUIRES_ADMIN").length} requires admin`] : []),
                ...(targets.some((x) => x.state === "UNSUPPORTED") ? [`${targets.filter((x) => x.state === "UNSUPPORTED").length} unsupported`] : []),
              ].join(" · ")}
            />
          </div>
        </Details>
      </Card>
      <Card>
        <div className="mb-3 flex flex-wrap items-center gap-3.5">
          <SearchBox placeholder="Search network targets…" value={q} onChange={setQ} />
          <Chips
            options={["ALL", "TCP/IP", "MMCSS", "HARDWARE", "PENDING", "OPTIMIZED", "FAILED", "REQUIRES_ADMIN", "UNSUPPORTED"]}
            value={f}
            onChange={setF}
          />
        </div>
        <SectionTitle
          title="PERSISTENT NETWORK TARGETS"
          guide="network.targets"
          sub="Transactional backup, apply, and verified readback."
          right={
            <Btn
              variant="primary"
              disabled={running && !netRunning}
              disabledReason="Network scan in progress"
              onClick={requestNetworkRun}
            >
              {netRunning ? "Show progress" : runLabel("Network")}
            </Btn>
          }
        />
        <div className="space-y-1.5">
          {vis.map((n) => (
            <div
              key={n.id || n.name}
              className="flex items-center justify-between gap-3 eo-list-row rounded-lg border border-border bg-window px-3 py-2 text-[12.5px]"
            >
              <div className="min-w-0 flex-1">
                <span className="font-semibold">{n.name}</span>
                {(n.errorMessage || n.readBack) && (
                  <p className="truncate text-[11px] text-muted-foreground" title={n.errorMessage || n.readBack}>
                    {n.errorMessage ? n.errorMessage : `Readback: ${n.readBack}`}
                  </p>
                )}
              </div>
              <span className="flex shrink-0 gap-1.5">
                <Badge>{n.cat}</Badge>
                <Badge tone={networkStateBadgeTone(n.state)}>
                  {formatNetworkBadgeLabel(n.state)}
                </Badge>
              </span>
            </div>
          ))}
        </div>
      </Card>
      <Card>
        <SectionTitle title="ONE-TIME NETWORK ACTIONS & MAINTENANCE" guide="network.actions" />
        <div
          className="grid items-center gap-4 rounded-lg border border-border bg-window p-3"
          style={{ gridTemplateColumns: "auto 1fr auto auto" }}
        >
          <span className="text-xl">🌐</span>
          <div>
            <div className="text-[13px] font-semibold">
              DNS Resolver Cache Flush{" "}
              <span className="text-[11px] text-cyan">• Maintenance Action</span>
            </div>
            <p className="text-[11.5px] text-muted-foreground">
              {dnsState.message ||
                "Flushes and purges the Windows DNS client resolver cache to resolve domain lookup issues."}
            </p>
            {dnsState.readBack && (
              <p className="text-[10.5px] font-mono text-muted-foreground">{dnsState.readBack}</p>
            )}
          </div>
          <Badge
            tone={
              dnsState.state === "VERIFIED"
                ? "success"
                : dnsState.state === "FAILED" || dnsState.state === "REQUIRES_ADMIN"
                  ? "danger"
                  : "cyan"
            }
          >
            {dnsState.state.replace(/_/g, " ")}
          </Badge>
          <Btn
            size="sm"
            disabled={running}
            onClick={() => void flushDnsCache()}
          >
            🚀 Flush DNS cache
          </Btn>
        </div>
        {netRun && (
          <InlineOptimizationExecution
            state={toNetworkInlineState(netRun)}
            onDone={() => setNetRun(null)}
            onRetry={() => void optimizePendingNetwork(pendingNet)}
          />
        )}
      </Card>
    </div>
  );
}

function toNetworkInlineState(netRun: NetRunState): InlineExecutionState {
  const vals = [...netRun.done.values()];
  const succeeded = vals.filter((d) => d.status === "completed").length;
  const failed = vals.filter((d) => d.status === "failed").length;
  const skipped = vals.filter((d) => d.status === "skipped").length;
  const terminal = isTerminal(netRun.status);
  const phase = !terminal
    ? (netRun.status === "Verifying" ? "verifying" : "optimizing")
    : netRun.status === "Failed"
      ? "failed"
      : (failed > 0 || skipped > 0 || netRun.status === "Completed with warnings")
        ? "partial"
        : "completed";
  return {
    operationId: "network:pass",
    categoryId: "network",
    phase,
    runToken: 1,
    statusText: netRun.status,
    currentOperation: netRun.current,
    percent: progressPercent(netRun.done.size, netRun.ops.length, netRun.status),
    completed: netRun.done.size,
    total: netRun.ops.length,
    counts: terminal ? { succeeded, skipped, failed, unverified: 0 } : undefined,
    summary: terminal && phase === "completed" ? `Applied ${succeeded} network target${succeeded === 1 ? "" : "s"}.` : undefined,
  };
}

interface NetRunState {
  status: ProgressStatus;
  ops: NetTargetRow[];
  done: Map<string, { status: DetailStatus; message?: string | undefined }>;
  current?: string | undefined;
}

interface StoreRunState {
  status: ProgressStatus;
  ops: { id: string; name: string }[];
  result?: ExecutionResult | undefined;
  message?: string | undefined;
  error?: string | undefined;
}

/* ───────── STORAGE OPTIMIZER (Unified Smart + Deep Clean) ───────── */
export interface StorageCleanItem {
  id: string;
  name: string;
  size: string;
  sizeBytes: number;
  risk: Risk;
  category: "SMART" | "DEEP";
  eligible: boolean;
  status: "ELIGIBLE" | "ALREADY_CLEAN" | "PROTECTED";
  desc: string;
}

const STORAGE_CATALOG: StorageCleanItem[] = [
  // ── Smart Clean: Safe System & App Caches
  {
    id: "win-temp",
    name: "Windows temporary files",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "SMART",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Application %TEMP% files, crash triage files and staging logs.",
  },
  {
    id: "shader-cache",
    name: "DirectX shader cache",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "SMART",
    eligible: true,
    status: "ELIGIBLE",
    desc: "DirectX 11/12 and Vulkan shader compile caches.",
  },
  {
    id: "win-update",
    name: "Windows Update cleanup",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "SMART",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Superseded update components and staging packages.",
  },
  {
    id: "thumb-cache",
    name: "Thumbnail & icon cache",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "SMART",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Windows Explorer icon and thumbnail database.",
  },
  {
    id: "delivery-opt",
    name: "Delivery Optimization cache",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "SMART",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Peer-to-peer distribution cache for updates and Store apps.",
  },

  // ── Deep Clean: Maintenance & Diagnostic Dumps
  {
    id: "crash-dumps",
    name: "Crash dumps & error reports",
    size: "—",
    sizeBytes: 0,
    risk: "LOW",
    category: "DEEP",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Kernel MEMORY.DMP archives and Windows Error Reporting logs.",
  },
  {
    id: "sys-logs",
    name: "System diagnostic log archives",
    size: "—",
    sizeBytes: 0,
    risk: "LOW",
    category: "DEEP",
    eligible: true,
    status: "ELIGIBLE",
    desc: "CBS and DISM log archives from past maintenance cycles.",
  },
  {
    id: "recycle-bin",
    name: "Recycle Bin (system drive)",
    size: "—",
    sizeBytes: 0,
    risk: "MEDIUM",
    category: "DEEP",
    eligible: true,
    status: "ELIGIBLE",
    desc: "User-deleted files staged in $Recycle.Bin on drive C:.",
  },

  {
    id: "branch-cache",
    name: "BranchCache peer staging",
    size: "—",
    sizeBytes: 0,
    risk: "SAFE",
    category: "DEEP",
    eligible: true,
    status: "ELIGIBLE",
    desc: "Local BranchCache peer staging folder.",
  },
];


interface LiveDrive {
  name: string;
  letter: string;
  volumeLabel: string;
  driveType: string;
  isFixedLocalDrive: boolean;
  isSystemDrive: boolean;
  mediaType: string;
  totalGb: number;
  usedGb: number;
  freeGb: number;
  physicalDiskTotalGb: number;
  usagePercentage: number;
  healthStatus: string;
}

const TOOL_NAME_TO_ID: Record<string, string> = {
  "System File Checker (SFC)": "sfc",
  "DISM Component Store Repair": "dism-repair",
  "Check Disk (read-only scan)": "chkdsk-scan",
  "Memory Diagnostic Scheduler": "memory-diagnostic",
  "Clear Standby Memory": "standby-memory",
  "Temp & Cache Cleanup": "temp-cleanup",
  "Component Store Cleanup": "dism-cleanup",
  "Reset Windows Update Cache": "reset-windows-update",
  "Rebuild Icon & Thumbnail Cache": "rebuild-icon-cache",
  "Reset Network Stack (Winsock)": "reset-winsock",
  "Flush DNS Resolver Cache": "flush-dns",
  "Restart Graphics Driver": "restart-gpu",
  "Clear DirectX Shader Cache": "shader-cache",
  "Battery & Energy Report": "battery-energy-report",
  "Re-register Store Apps": "reregister-store-apps",
  "Reboot to UEFI Firmware": "uefi-reboot",
};

interface ToolMetadataDetail {
  overview: string;
  spec: string;
  subsystems: string;
}
const TOOL_DETAILS: Record<string, ToolMetadataDetail> = {
  sfc: {
    overview: "Runs sfc /scannow to verify protected Windows system binaries and repair corrupted files from the local WinSxS component store.",
    spec: "Native execution: sfc.exe /scannow via SystemToolsOrchestrator asynchronous job runner.",
    subsystems: "Windows System32/SysWOW64 protected files and WinSxS cache.",
  },
  "dism-repair": {
    overview: "Runs DISM /Online /Cleanup-Image /RestoreHealth to repair Windows component store corruption.",
    spec: "Native execution: dism.exe /Online /Cleanup-Image /RestoreHealth with live stdout streaming.",
    subsystems: "Windows Component Store (WinSxS) and Servicing Stack.",
  },
  "chkdsk-scan": {
    overview: "Performs a non-destructive read-only NTFS online health scan on the system volume.",
    spec: "Native execution: chkdsk.exe C: /scan via SystemToolsOrchestrator.",
    subsystems: "System drive NTFS metadata and cluster allocation tables.",
  },
  "memory-diagnostic": {
    overview: "Schedules the native Windows Memory Diagnostic (mdsched.exe) to test physical RAM modules on next reboot.",
    spec: "Native execution: mdsched.exe / scheduled offline RAM verification.",
    subsystems: "Physical DRAM DIMMs and Windows Boot Manager.",
  },
  "standby-memory": {
    overview: "Purges cached standby memory lists through NtSetSystemInformation to reclaim physical memory headroom.",
    spec: "Native NT API: MemoryEmptyStandbyList via WindowsMemoryListProvider.",
    subsystems: "Windows Kernel Standby Page Lists.",
  },
  "temp-cleanup": {
    overview: "Removes stale unlocked temporary files across user TEMP and Windows\\Temp directories.",
    spec: "Direct filesystem enumeration & cleanup via StorageCleanerEngine.",
    subsystems: "%TEMP%, %LOCALAPPDATA%\\Temp, and %WINDIR%\\Temp.",
  },
  "dism-cleanup": {
    overview: "Cleans superseded WinSxS component versions using DISM StartComponentCleanup.",
    spec: "Native execution: dism.exe /Online /Cleanup-Image /StartComponentCleanup.",
    subsystems: "Windows Component Store (WinSxS).",
  },
  "reset-windows-update": {
    overview: "Stops wuauserv/bits, clears SoftwareDistribution download cache, and restarts Windows Update services.",
    spec: "ServiceController + SoftwareDistribution cache reset.",
    subsystems: "wuauserv, bits, cryptsvc, and C:\\Windows\\SoftwareDistribution.",
  },
  "rebuild-icon-cache": {
    overview: "Clears corrupted Explorer icon and thumbnail cache databases (iconcache_*.db / thumbcache_*.db).",
    spec: "Deletes stale explorer icon/thumbnail cache files cleanly.",
    subsystems: "%LOCALAPPDATA%\\Microsoft\\Windows\\Explorer.",
  },
  "reset-winsock": {
    overview: "Resets the Windows Winsock catalog to clean defaults to resolve socket LSP or DNS stalls (reboot required).",
    spec: "Native execution: netsh winsock reset.",
    subsystems: "Windows Winsock2 catalog & TCP/IP stack.",
  },
  "flush-dns": {
    overview: "Flushes stale DNS resolver cache entries immediately via ipconfig /flushdns.",
    spec: "Native execution: ipconfig.exe /flushdns.",
    subsystems: "Windows DNS Client service (Dnscache).",
  },
  "restart-gpu": {
    overview: "Restarts the active Display Adapter PnP device node cleanly without rebooting.",
    spec: "PnP / DXGKRNL display adapter reset.",
    subsystems: "WDDM Display Driver stack.",
  },
  "shader-cache": {
    overview: "Clears compiled DirectX, NVIDIA, and AMD shader caches so stale pipeline caches rebuild cleanly.",
    spec: "DirectX / vendor ShaderCache directory cleanup.",
    subsystems: "DXCache, D3DSCache, NVIDIA/AMD shader caches.",
  },
  "battery-energy-report": {
    overview: "Generates a detailed Windows battery health and energy efficiency HTML report via powercfg.",
    spec: "Native execution: powercfg.exe /batteryreport & /energy.",
    subsystems: "ACPI Battery & Power Management subsystem.",
  },
  "reregister-store-apps": {
    overview: "Re-registers built-in Microsoft Store AppX manifests to repair broken UWP shell registrations.",
    spec: "AppX deployment re-registration via Windows Package Manager.",
    subsystems: "AppxDeploymentServer & WindowsApps manifests.",
  },
  "uefi-reboot": {
    overview: "Schedules an immediate reboot directly into the motherboard UEFI firmware setup menu.",
    spec: "Native execution: shutdown.exe /r /fw /t 0.",
    subsystems: "UEFI NVRAM BootNext & Windows Boot Manager.",
  },
};

const FORMAT_BYTES = (bytes: number): string => {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
};

const STORAGE_ID_MAP: Record<string, string> = {
  "win-temp": "temp-files",
  "shader-cache": "shader-cache",
  "win-update": "windows-update-cache",
  "thumb-cache": "thumbnail-cache",
  "delivery-opt": "delivery-opt-cache",
  "crash-dumps": "crash-dumps",
  "sys-logs": "log-files",
  "recycle-bin": "recycle-bin",
};

export function StoragePage() {
  const connected = useIsBackendConnected();
  const [liveCatalog, setLiveCatalog] = useState<StorageCleanItem[]>(STORAGE_CATALOG);
  const [drives, setDrives] = useState<LiveDrive[]>([]);
  const [scannedOverview, setScannedOverview] = useState(false);
  const scanGenRef = useRef(0);
  const [scannedFiles, setScannedFiles] = useState<(SampleFile & { fullPath?: string })[]>([]);
  const [fileSel, setFileSel] = useState<Set<string>>(new Set());
  const [drive, setDrive] = useState("All drives");
  const [minimum, setMinimum] = useState("100 MB");
  const [sortFiles, setSortFiles] = useState("Size");
  const [fileQuery, setFileQuery] = useState("");
  const [types, setTypes] = useState<Set<FileType>>(new Set());
  const [explorer, setExplorer] = useState(false);
  const [scanned, setScanned] = useState(false);
  const [scanningFiles, setScanningFiles] = useState(false);

  // Unified Storage Optimization Execution State
  const [unifiedModal, setUnifiedModal] = useState(false);
  const [unifiedRunning, setUnifiedRunning] = useState(false);
  const [storeRun, setStoreRun] = useState<StoreRunState | null>(null);
  const [showStoreRun, setShowStoreRun] = useState(false);

  const loadStorageOverview = async () => {
    const currentGen = ++scanGenRef.current;
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    try {
      const [driveSettled, catSettled] = await Promise.allSettled([
        sendHostRequest<Array<Record<string, unknown>>>("storage:drives", undefined, 25000),
        sendHostRequest<{ categories?: Array<Record<string, unknown>>; Categories?: Array<Record<string, unknown>> } | Array<Record<string, unknown>>>("storage:scan-cleanup", undefined, 30000),
      ]);
      if (currentGen !== scanGenRef.current) return;
      const driveRes = driveSettled.status === "fulfilled" ? driveSettled.value : null;
      const catRes = catSettled.status === "fulfilled" ? catSettled.value : null;
      if (!driveRes && !catRes) {
        const reason = driveSettled.status === "rejected" ? driveSettled.reason : catSettled.status === "rejected" ? catSettled.reason : new Error("Storage scan failed.");
        throw reason instanceof Error ? reason : new Error(String(reason));
      }
      if (Array.isArray(driveRes)) {
        setDrives(
          driveRes.map((d) => {
            const name = String(d["name"] ?? d["Name"] ?? d["letter"] ?? d["Letter"] ?? "C:\\");
            const letter = String(d["letter"] ?? d["Letter"] ?? name).replace(/\\+$/, "");
            const driveType = String(d["driveType"] ?? d["DriveType"] ?? "Fixed");
            const isFixedLocalDrive =
              typeof (d["isFixedLocalDrive"] ?? d["IsFixedLocalDrive"]) === "boolean"
                ? Boolean(d["isFixedLocalDrive"] ?? d["IsFixedLocalDrive"])
                : driveType.toLowerCase() === "fixed";
            return {
              name,
              letter,
              volumeLabel: String(d["volumeLabel"] ?? d["VolumeLabel"] ?? ""),
              driveType,
              isFixedLocalDrive,
              isSystemDrive: Boolean(d["isSystemDrive"] ?? d["IsSystemDrive"]),
              mediaType: String(d["mediaType"] ?? d["MediaType"] ?? "Drive"),
              totalGb: Number(d["totalGb"] ?? d["TotalGb"] ?? 0),
              usedGb: Number(d["usedGb"] ?? d["UsedGb"] ?? 0),
              freeGb: Number(d["freeGb"] ?? d["FreeGb"] ?? 0),
              physicalDiskTotalGb: Number(d["physicalDiskTotalGb"] ?? d["PhysicalDiskTotalGb"] ?? 0),
              usagePercentage: Number(d["usagePercentage"] ?? d["UsagePercentage"] ?? 0),
              healthStatus: String(d["healthStatus"] ?? d["HealthStatus"] ?? "GOOD"),
            };
          }),
        );
      }
      const catObj = catRes && !Array.isArray(catRes) ? catRes : null;
      const cats = Array.isArray(catRes)
        ? catRes
        : Array.isArray(catObj?.categories)
          ? catObj.categories
          : Array.isArray(catObj?.Categories)
            ? catObj.Categories
            : null;
      if (cats && cats.length > 0) {
        setLiveCatalog((prev) =>
          prev.map((item) => {
            const match = cats.find((c) => {
              const cid = String(c["id"] ?? c["Id"] ?? "").toLowerCase();
              const cname = String(c["name"] ?? c["Name"] ?? "").toLowerCase();
              return cid === item.id || cid === STORAGE_ID_MAP[item.id] || cname.includes(item.name.slice(0, 10).toLowerCase());
            });
            if (!match) return { ...item, eligible: false, status: "ALREADY_CLEAN" as const, size: "—", sizeBytes: 0 };
            const bytes = Number(match["detectedBytes"] ?? match["DetectedBytes"] ?? item.sizeBytes);
            const appStr = String(match["applicabilityDisplay"] ?? match["ApplicabilityDisplay"] ?? match["applicability"] ?? match["Applicability"] ?? "").toUpperCase();
            const fmtSize = match["formattedSize"] ?? match["FormattedSize"];
            const blockedByAdminOrUnsup =
              appStr.includes("ELEVATION") ||
              appStr.includes("ADMIN") ||
              appStr.includes("UNSUPPORTED") ||
              appStr.includes("NOT APPLICABLE") ||
              appStr.includes("NOT_APPLICABLE") ||
              appStr.includes("PROTECTED");
            return {
              ...item,
              eligible: blockedByAdminOrUnsup ? false : item.eligible,
              sizeBytes: bytes,
              size: typeof fmtSize === "string" ? fmtSize : FORMAT_BYTES(bytes),
              status: blockedByAdminOrUnsup
                ? "ALREADY_CLEAN"
                : item.eligible
                  ? (appStr === "ALREADY CLEAN" || bytes === 0 ? "ALREADY_CLEAN" : "ELIGIBLE")
                  : item.status,
            };
          }),
        );
        setScannedOverview(true);
      } else {
        setScannedOverview(false);
        if (catSettled.status === "rejected") {
          throw catSettled.reason instanceof Error ? catSettled.reason : new Error(String(catSettled.reason));
        }
      }
    } catch (err) {
      setScannedOverview(false);
      throw err instanceof Error ? err : new Error(String(err));
    }
  };

  const handleRefresh = useCallback(() => {
    scanGenRef.current += 1;
    setScannedOverview(false);
    setDrives([]);
    scan.refresh();
  }, []);

  const scan = usePageScan("storage", loadStorageOverview);

  const eligibleCatalog = useMemo(
    () => (scannedOverview ? liveCatalog.filter((i) => i.eligible && i.status === "ELIGIBLE") : []),
    [scannedOverview, liveCatalog],
  );
  const storageSel = useModedSelection("storage:unified", eligibleCatalog);
  const selectedItems = useMemo(
    () => (scannedOverview ? liveCatalog.filter((i) => i.eligible && i.status === "ELIGIBLE" && storageSel.sel.has(i.id)) : []),
    [scannedOverview, liveCatalog, storageSel.sel],
  );
  const smartCleanItems = useMemo(
    () => liveCatalog.filter((i) => i.category === "SMART" && (!scannedOverview ? i.status !== "PROTECTED" : i.eligible && i.status === "ELIGIBLE")),
    [liveCatalog, scannedOverview],
  );
  const deepCleanItems = useMemo(
    () => liveCatalog.filter((i) => i.category === "DEEP" && (!scannedOverview ? i.status !== "PROTECTED" : i.eligible && i.status === "ELIGIBLE")),
    [liveCatalog, scannedOverview],
  );

  const totalReclaimableBytes = useMemo(
    () => selectedItems.reduce((acc, cur) => acc + cur.sizeBytes, 0),
    [selectedItems],
  );
  const totalReclaimableGB = (totalReclaimableBytes / (1024 * 1024 * 1024)).toFixed(2);
  const fixedDrives = useMemo(() => {
    const fixed = drives.filter((d) => d.isFixedLocalDrive);
    return fixed.length > 0 ? fixed : drives;
  }, [drives]);
  const scopedDrives = useMemo(() => {
    if (drive === "All drives") return fixedDrives;
    const match = fixedDrives.filter((d) => d.letter.toUpperCase() === drive.toUpperCase());
    return match.length > 0 ? match : fixedDrives;
  }, [fixedDrives, drive]);
  const scopedHealthStatus = useMemo(() => {
    if (scopedDrives.length === 0) return "—";
    const rank: Record<string, number> = { CRITICAL: 4, WARNING: 3, UNKNOWN: 2, GOOD: 1, EXCELLENT: 0 };
    return scopedDrives
      .slice()
      .sort((a, b) => (rank[b.healthStatus.toUpperCase()] ?? 1) - (rank[a.healthStatus.toUpperCase()] ?? 1))[0]
      ?.healthStatus ?? "—";
  }, [scopedDrives]);
  const driveOptions = useMemo(() => {
    const letters = fixedDrives.map((d) => d.letter).filter(Boolean);
    return letters.length > 0 ? ["All drives", ...Array.from(new Set(letters))] : ["All drives", "C:"];
  }, [fixedDrives]);
  const totalDiskFreeGb = scopedDrives.reduce((a, d) => a + d.freeGb, 0);
  const totalDiskUsedGb = scopedDrives.reduce((a, d) => a + d.usedGb, 0);

  const fileRows = scannedFiles.map((f) => [f.name, f.path, `${f.sizeGb} GB`, f.type, f.modified]);
  const visibleFiles = filterFiles(scannedFiles, {
    drive,
    minimum,
    sort: sortFiles,
    types,
    query: fileQuery,
  }).map((f) => [f.name, f.path, `${f.sizeGb} GB`, f.type, f.modified]);

  const scanLargeFilesNow = async () => {
    if (!hasNativeBackend()) return;
    const targetRoots =
      drive === "All drives"
        ? fixedDrives.map((d) => d.name)
        : [drive.endsWith("\\") ? drive : `${drive}\\`];
    if (targetRoots.length === 0) {
      toast.info("No ready fixed volumes detected yet", {
        description: "Run Refresh or wait for the storage scan to detect local drives.",
      });
      return;
    }
    setScanningFiles(true);
    try {
      const minMb = parseInt(minimum, 10) || 100;
      const merged: (SampleFile & { fullPath?: string; drive?: string })[] = [];
      for (const targetDrive of targetRoots) {
        const list = (await sendHostRequest("storage:scan-large", { drive: targetDrive, minSizeMb: minMb }, 60000)) as Array<Record<string, unknown>>;
        if (Array.isArray(list)) {
          for (const f of list) {
            const fullPath = String(f["fullPath"] ?? f["FullPath"] ?? "");
            const sizeBytes = Number(f["sizeBytes"] ?? f["SizeBytes"] ?? 0);
            const extRaw = String(f["extension"] ?? f["Extension"] ?? "").toLowerCase();
            const ext = extRaw && !extRaw.startsWith(".") ? `.${extRaw}` : extRaw;
            const fType: FileType =
              [".mp4", ".mkv", ".avi", ".mov"].includes(ext)
                ? "Videos"
                : [".png", ".jpg", ".jpeg", ".webp"].includes(ext)
                  ? "Images"
                  : [".mp3", ".wav", ".flac"].includes(ext)
                    ? "Audio"
                    : [".zip", ".7z", ".rar", ".tar"].includes(ext)
                      ? "Archives"
                      : [".iso", ".img"].includes(ext)
                        ? "ISO"
                        : [".exe", ".msi"].includes(ext)
                          ? "Applications"
                          : [".pdf", ".docx", ".txt"].includes(ext)
                            ? "Documents"
                            : "Other";
            const dStr = String(f["lastModified"] ?? f["LastModified"] ?? "");
            merged.push({
              name: String(f["fileName"] ?? f["FileName"] ?? fullPath.split("\\").pop() ?? "File"),
              path: fullPath,
              fullPath,
              sizeGb: Math.round((sizeBytes / (1024 * 1024 * 1024)) * 100) / 100,
              type: fType,
              drive: String(f["driveLetter"] ?? f["DriveLetter"] ?? targetDrive.slice(0, 2)),
              modified: dStr ? dStr.slice(0, 10) : "—",
            });
          }
        }
      }
      setScannedFiles(merged.sort((a, b) => b.sizeGb - a.sizeGb));
      setScanned(true);
    } catch (err) {
      toast.error("Large file scan failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setScanningFiles(false);
    }
  };

  const handleStartUnifiedClean = async () => {
    if (!hasNativeBackend() || unifiedRunning) return;
    const ops = selectedItems.map((i) => ({ id: i.id, name: i.name }));
    setUnifiedRunning(true);
    setStoreRun({ status: "Running", ops });
    setShowStoreRun(true);
    try {
      const categoryIds = selectedItems.map((i) => STORAGE_ID_MAP[i.id] ?? i.id);
      const res = (await sendHostRequest("storage:run-cleanup", { categoryIds }, 90000)) as {
        success?: boolean;
        Success?: boolean;
        message?: string;
        summaryMessage?: string;
        formattedReclaimed?: string;
        operations?: unknown[];
        results?: unknown[];
        completedActions?: unknown[];
      };
      // Normalize only actual operation rows, never expand an aggregate success into N verified rows.
      const reportedRows = res?.operations ?? res?.results ?? res?.completedActions;
      const result = Array.isArray(reportedRows) && reportedRows.length > 0
        ? normalizeBackendExecutionResult({ operations: reportedRows }, "storage", "Storage Optimization", ops.map(o => ({ id: STORAGE_ID_MAP[o.id] ?? o.id, title: o.name }))) : undefined;
      if (!result && res?.success !== true && res?.Success !== true) {
        throw new Error(res?.message ?? res?.summaryMessage ?? "Storage cleanup did not succeed.");
      }
      const msg = res?.summaryMessage ?? res?.message ?? (res?.formattedReclaimed ? `Reclaimed ${res.formattedReclaimed}` : "Cleanup completed");
      setStoreRun({ status: "Verifying", ops, message: msg, result });
      await loadStorageOverview();
      const status = result ? statusFromResult(result) : "Completed with warnings";
      setStoreRun({ status, ops, message: msg, result });
      if (status === "Completed") toast.success("Storage optimization completed", { description: msg });
      else if (status === "Failed") toast.error("Storage cleanup failed", { description: msg });
      else toast.warning("Storage cleanup needs review", { description: result ? msg : `${msg} · Per-category verification not reported.` });
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      setStoreRun({ status: "Failed", ops, error: msg });
      toast.error("Storage cleanup failed", { description: msg });
    } finally {
      setUnifiedRunning(false);
    }
  };

  const handleOpenModal = () => {
    if (unifiedRunning) { setShowStoreRun(true); return; }
    setUnifiedModal(true);
  };

  if (explorer)
    return (
      <div className="eo-fe">
        <div className="eo-fe-head">
          <Btn size="sm" variant="ghost" onClick={() => setExplorer(false)}>
            <ArrowLeft aria-hidden="true" className="h-3.5 w-3.5" />
            Back to overview
          </Btn>
          <div className="eo-fe-title">
            <h1 className="eo-heading eo-fe-h1">Full File Explorer</h1>
            <p className="eo-fe-desc">
              Inspect large files and manage drive storage.
            </p>
          </div>
          <Btn
            size="sm"
            variant="primary"
            loading={scanningFiles}
            onClick={() => void scanLargeFilesNow()}
          >
            Scan files
          </Btn>
        </div>

        <div className="eo-fe-strip" role="group" aria-label="Filesystem scan summary">
          {(() => {
            const counts = scanned
              ? scannedFiles.reduce<Record<string, number>>((acc, f) => {
                  acc[f.type] = (acc[f.type] ?? 0) + 1;
                  return acc;
                }, {})
              : null;
            const items: { label: string; filterKey: FileType | null; icon: LucideIcon; value: number | string }[] = [
              { label: "All", filterKey: null, icon: Layers, value: scanned ? scannedFiles.length : "—" },
              { label: "Videos", filterKey: "Videos", icon: Film, value: counts ? (counts["Videos"] ?? 0) : "—" },
              { label: "Images", filterKey: "Images", icon: Image, value: counts ? (counts["Images"] ?? 0) : "—" },
              { label: "Audio", filterKey: "Audio", icon: Music, value: counts ? (counts["Audio"] ?? 0) : "—" },
              { label: "Documents", filterKey: "Documents", icon: FileText, value: counts ? (counts["Documents"] ?? 0) : "—" },
              { label: "Apps", filterKey: "Applications", icon: Package, value: counts ? (counts["Applications"] ?? 0) : "—" },
              { label: "Archives", filterKey: "Archives", icon: Archive, value: counts ? (counts["Archives"] ?? 0) : "—" },
              { label: "ISO", filterKey: "ISO", icon: Disc, value: counts ? (counts["ISO"] ?? 0) : "—" },
              { label: "Projects", filterKey: "Projects", icon: FolderKanban, value: counts ? (counts["Projects"] ?? 0) : "—" },
              { label: "Other", filterKey: "Other", icon: File, value: counts ? (counts["Other"] ?? 0) : "—" },
            ];
            return items.map((item) => {
              const Icon = item.icon;
              const active = item.filterKey === null ? types.size === 0 : types.has(item.filterKey);
              return (
                <button
                  key={item.label}
                  type="button"
                  aria-pressed={active}
                  data-active={active ? "true" : undefined}
                  className="eo-storage-ft-pill"
                  onClick={() => {
                    if (item.filterKey === null) {
                      setTypes(new Set());
                      return;
                    }
                    const key = item.filterKey;
                    setTypes((cur) => {
                      const next = new Set(cur);
                      if (next.has(key)) next.delete(key);
                      else next.add(key);
                      return next;
                    });
                  }}
                >
                  <Icon aria-hidden="true" className="h-3 w-3 shrink-0" />
                  <span>{item.label}</span>
                  <strong>{item.value}</strong>
                </button>
              );
            });
          })()}
        </div>

        <Card className="eo-fe-controls">
          <div className="eo-fe-filters">
            <div className="eo-fe-field">
              <Label className="eo-fe-label">DRIVE</Label>
              <PremiumSelect
                label="Drive"
                size="sm"
                value={drive}
                onChange={setDrive}
                options={driveOptions}
              />
            </div>
            <div className="eo-fe-field">
              <Label className="eo-fe-label">MINIMUM SIZE</Label>
              <PremiumSelect
                label="Minimum size"
                size="sm"
                value={minimum}
                onChange={setMinimum}
                options={MIN_SIZES}
              />
            </div>
            <div className="eo-fe-field">
              <Label className="eo-fe-label">SORT BY</Label>
              <PremiumSelect
                label="Sort by"
                size="sm"
                value={sortFiles}
                onChange={setSortFiles}
                options={SORTS}
              />
            </div>
            <div className="eo-fe-field">
              <Label className="eo-fe-label">FILE TYPES</Label>
              <PremiumMultiSelect
                label="File types"
                allLabel="All types"
                className="eo-fe-multi"
                value={types}
                onChange={setTypes}
                options={FILE_TYPES}
              />
            </div>
          </div>
          <div className="eo-fe-search-row">
            <div className="eo-fe-search-input">
              <SearchBox
                placeholder="Search scanned files..."
                value={fileQuery}
                onChange={setFileQuery}
              />
            </div>
            <span className="eo-fe-count">
              {visibleFiles.length} of {scannedFiles.length} files
            </span>
          </div>
          {types.size > 0 && (
            <div className="eo-fe-chips">
              {[...types].map((t) => (
                <FilterChip
                  key={t}
                  onRemove={() =>
                    setTypes((cur) => {
                      const n = new Set(cur);
                      n.delete(t);
                      return n;
                    })
                  }
                >
                  {t}
                </FilterChip>
              ))}
            </div>
          )}
        </Card>

        <Card className="eo-fe-results">
          <div className="eo-fe-toolbar">
            <span className="eo-fe-review">
              <ShieldAlert aria-hidden="true" className="h-3.5 w-3.5 shrink-0" />
              User review required before deletion
            </span>
            <div className="eo-fe-actions">
              <Btn size="sm" onClick={() => setFileSel(new Set(fileRows.map((r) => r[1] ?? "")))}>
                Select all
              </Btn>
              <Btn
                size="sm"
                onClick={() => setFileSel(new Set(visibleFiles.map((r) => r[1] ?? "")))}
              >
                Select filtered
              </Btn>
              <Btn size="sm" variant="ghost" onClick={() => setFileSel(new Set())}>
                Deselect all
              </Btn>
              <Btn
                size="sm"
                variant="danger"
                disabled={!fileSel.size}
                disabledReason={!fileSel.size ? "Select at least one scanned file to delete" : undefined}
                onClick={async () => {
                  const paths = Array.from(fileSel).filter(Boolean);
                  if (!paths.length) return;
                  try {
                    await sendHostRequest("storage:delete-files", { paths, permanent: false }, 30000);
                    setFileSel(new Set());
                    toast.success(`Moved ${paths.length} file${paths.length === 1 ? "" : "s"} to Recycle Bin`);
                    await scanLargeFilesNow();
                  } catch (err) {
                    toast.error("File deletion failed", { description: err instanceof Error ? err.message : String(err) });
                  }
                }}
              >
                Delete selected
              </Btn>
            </div>
          </div>
          {!scanned ? (
            <div className="eo-fe-empty">
              <div className="eo-fe-empty-copy">
                <strong>No files scanned yet</strong>
                <span>Scan drives to inspect large files and review items for cleanup.</span>
              </div>
              <Btn
                size="sm"
                variant="primary"
                loading={scanningFiles}
                onClick={() => void scanLargeFilesNow()}
              >
                Scan files
              </Btn>
            </div>
          ) : (
            <div className="eo-fe-table">
              <div className="eo-fe-row eo-fe-row-head">
                <span />
                <span>FILE & LOCATION</span>
                <span>SIZE</span>
                <span>TYPE</span>
                <span>SAFETY</span>
                <span>MODIFIED</span>
                <span>ACTIONS</span>
              </div>
              {visibleFiles.length === 0 && (
                <div className="eo-fe-no-match">
                  No files match these filters.
                </div>
              )}
              {visibleFiles.map((r) => {
                const TypeIcon =
                  r[3] === "Videos" ? Film
                    : r[3] === "Images" ? Image
                    : r[3] === "Audio" ? Music
                    : r[3] === "Documents" ? FileText
                    : r[3] === "Applications" ? Package
                    : r[3] === "Archives" ? Archive
                    : r[3] === "ISO" ? Disc
                    : r[3] === "Projects" ? FileCode2
                    : File;
                return (
                  <div key={r[1] || r[0]} className="eo-fe-row">
                    <Check
                      label={`Select ${r[0]}`}
                      on={fileSel.has(r[1] ?? "")}
                      onChange={(v) =>
                        setFileSel((current) => {
                          const next = new Set(current);
                          if (v) next.add(r[1] ?? "");
                          else next.delete(r[1] ?? "");
                          return next;
                        })
                      }
                    />
                    <div className="eo-fe-file">
                      <TypeIcon aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-subtle" />
                      <div className="min-w-0">
                        <div className="eo-fe-name" title={r[0]}>{r[0]}</div>
                        <div className="eo-fe-path" title={r[1]}>{r[1]}</div>
                      </div>
                    </div>
                    <span className="tabular-nums">{r[2]}</span>
                    <span className="text-muted-foreground">{r[3]}</span>
                    <Badge tone="warning">USER FILE</Badge>
                    <span className="text-subtle tabular-nums">{r[4]}</span>
                    <Btn
                      size="sm"
                      variant="ghost"
                      onClick={async () => {
                        try {
                          await sendHostRequest("storage:reveal-file", { path: r[1] }, 10000);
                        } catch (err) {
                          toast.error("Could not reveal file", { description: err instanceof Error ? err.message : String(err) });
                        }
                      }}
                    >
                      Reveal
                    </Btn>
                  </div>
                );
              })}
            </div>
          )}
        </Card>
      </div>
    );

  const renderCleanRow = (i: StorageCleanItem) => {
    const isChecked = storageSel.sel.has(i.id);
    const isLocked = !i.eligible;
    return (
      <div
        key={i.id}
        onClick={() => !isLocked && storageSel.toggle(i.id)}
        className={cn(
          "flex items-center justify-between gap-3 eo-list-row rounded-lg border border-border bg-window px-3 py-2.5 text-[12.5px] transition-colors",
          !isLocked ? "cursor-pointer hover:border-cyan/40 hover:bg-window/90 select-none" : "cursor-not-allowed opacity-75",
          isChecked ? "border-cyan/40 bg-cyan/5" : "border-border bg-window",
        )}
      >
        <div className="flex items-center gap-2.5 min-w-0 flex-1">
          <SelectMark state={isLocked ? "locked" : isChecked ? "on" : "off"} />
          <div className="min-w-0 flex-1">
            <div className="flex items-center gap-2 font-medium">
              <span>{i.name}</span>
              {connected && <span className="text-xs text-subtle">({i.size})</span>}
            </div>
            <div className="text-[11px] text-muted-foreground truncate">{i.desc}</div>
          </div>
        </div>
        <div className="flex shrink-0 items-center gap-1.5">
          <RiskBadge risk={i?.risk || "LOW"} />
          {!scannedOverview ? (
            <Badge tone="muted" className="text-[9.5px] font-semibold tracking-wide">
              AWAITING SCAN
            </Badge>
          ) : i.status === "ELIGIBLE" ? (
            isChecked ? (
              storageSel.mode === "CUSTOM" ? (
                <Badge tone="cyan" className="text-[9.5px] font-bold tracking-wide">
                  CUSTOM SELECTED
                </Badge>
              ) : (
                <Badge tone="success" className="text-[9.5px] font-bold tracking-wide">
                  AUTO-SELECTED — ELIGIBLE
                </Badge>
              )
            ) : (
              <Badge tone="muted" className="text-[9.5px] font-semibold tracking-wide">
                NOT SELECTED
              </Badge>
            )
          ) : i.status === "ALREADY_CLEAN" ? (
            <Badge tone="muted" className="text-[9.5px] font-semibold">
              ALREADY CLEAN
            </Badge>
          ) : (
            <Badge tone="warning" className="text-[9.5px] font-semibold">
              PROTECTED
            </Badge>
          )}
        </div>
      </div>
    );
  };

  return (
    <div className="space-y-4">
      <PageHeader
        title="Storage Optimizer"
        badges={
          <>
            <Badge tone="cyan">SMART + DEEP CLEAN</Badge>
            <Badge tone="success">ELIGIBLE OPTIMIZATIONS ONLY</Badge>
          </>
        }
        sub="Smart Clean and Deep Clean in one storage workflow · Automatic eligibility selection."
        scan={{ ...scan, refresh: handleRefresh }}
      />

      <StatTiles
        items={[
          { label: "STORAGE HEALTH", value: scannedOverview ? scopedHealthStatus : "—" },
          { label: "FREE SPACE", value: scannedOverview && scopedDrives.length ? `${totalDiskFreeGb.toFixed(0)} GB` : "—" },
          { label: "USED SPACE", value: scannedOverview && scopedDrives.length ? `${totalDiskUsedGb.toFixed(0)} GB` : "—" },
          {
            label: "RECLAIMABLE SPACE",
            value: scannedOverview && scopedDrives.length ? `${totalReclaimableGB} GB` : "—",
            sub: scannedOverview && scopedDrives.length ? `${selectedItems.length} selected` : "Awaiting storage scan",
            tone: "cyan",
          },
        ]}
      />

      <Card>
        <Label className="mb-3 text-foreground">LOCAL DRIVES</Label>
        {scannedOverview && drives.length ? (
          <div className="space-y-2">
            {drives.map((d) => (
              <div key={d.name} className="rounded-lg border border-border bg-window p-3 text-xs">
                <div className="flex items-center justify-between font-semibold">
                  <span>{d.name} {d.volumeLabel ? `(${d.volumeLabel})` : ""} · {d.mediaType}</span>
                  <span>{d.freeGb} GB free / {d.totalGb} GB</span>
                </div>
                <Bar value={d.usagePercentage} className="mt-2" />
              </div>
            ))}
          </div>
        ) : (
          <p className="rounded-lg border border-dashed border-border px-3 py-3 text-xs text-muted-foreground">
            Drive capacities and storage health metrics appear here once the background service scans the system.
          </p>
        )}
      </Card>

      {/* ── UNIFIED STORAGE CLEAN CARD (Combining Smart Clean & Deep Clean) ── */}
      <Card>
        <SectionTitle
          title="STORAGE OPTIMIZATIONS"
          guide="storage.clean"
          sub="Single coordinated workflow combining Smart Clean caches with Deep Clean system logs & dumps."
          right={
            <Btn
              variant="primary"
              onClick={handleOpenModal}
              loading={unifiedRunning}
              disabled={!scannedOverview || unifiedRunning || selectedItems.length === 0 || totalReclaimableBytes === 0}
              disabledReason={whyDisabled(
                [!scannedOverview, "Waiting for the desktop service to scan your drives"],
                [unifiedRunning, "Storage optimization is already running"],
                [selectedItems.length === 0, "Select at least one cleanup area"],
                [totalReclaimableBytes === 0, "Nothing to reclaim in the selected areas"],
              )}
            >
              {runLabel("Storage")}
            </Btn>
          }
        />

        <div className="mb-4 pb-2 border-b border-border">
          <SelectionBar
            count={scannedOverview ? storageSel.sel.size : 0}
            total={scannedOverview ? storageSel.eligibleCount : 0}
            moded={storageSel}
            title="Storage Optimization"
          />
        </div>

        <div className="space-y-4">
          {/* Smart Clean Section */}
          <div>
            <div className="flex items-center justify-between mb-2">
              <div className="eo-label text-[10.5px] text-cyan font-bold tracking-wider">
                ⚡ SECTION A — SMART CLEAN SCOPE (SAFE TEMPORARY & SYSTEM CACHES)
              </div>
              <span className="text-xs text-muted-foreground">
                {smartCleanItems.length} categories ·{" "}
                {scan.ready
                  ? FORMAT_BYTES(smartCleanItems.reduce((acc, cur) => acc + cur.sizeBytes, 0))
                  : "Pending scan"}
              </span>
            </div>
            <div className="space-y-1.5">
              {smartCleanItems.map(renderCleanRow)}
            </div>
          </div>

          {/* Deep Clean Section */}
          <div className="pt-2 border-t border-border">
            <div className="flex items-center justify-between mb-2">
              <div className="eo-label text-[10.5px] text-cyan font-bold tracking-wider">
                🛡️ SECTION B — DEEP CLEAN SCOPE (DIAGNOSTIC ARCHIVES & RECYCLE BIN)
              </div>
              <span className="text-xs text-muted-foreground">
                {deepCleanItems.length} categories ·{" "}
                {scan.ready
                  ? FORMAT_BYTES(deepCleanItems.reduce((acc, cur) => acc + cur.sizeBytes, 0))
                  : "Pending scan"}
              </span>
            </div>
            <div className="space-y-1.5">
              {deepCleanItems.map(renderCleanRow)}
            </div>
          </div>
        </div>

        <div className="mt-4 border-t border-border pt-3">
          <span className="text-[11px] text-muted-foreground">
            Strict user data protection guarantee: Passwords, cookies, active browser sessions, and personal documents are never touched.
          </span>
        </div>
      </Card>

      <Cols cols="1fr" gap={12}>
        <Card>
          <SectionTitle
            title="FULL FILE EXPLORER"
            guide="storage.explorer"
            sub="Inspect large user files and manage drive space."
          />
          <Btn variant="primary" onClick={() => setExplorer(true)}>
            Open file explorer
          </Btn>
        </Card>
      </Cols>

      <UniversalOptimizationConfirmModal
        progressKey="storage"
        open={unifiedModal}
        onCancel={() => setUnifiedModal(false)}
        onConfirm={() => { setUnifiedModal(false); void handleStartUnifiedClean(); }}
        title="STORAGE OPTIMIZATION"
        description="Coordinated Smart Clean and Deep Clean of the selected cleanup categories."
        icon={<HardDrive />}
        operations={selectedItems.map((item) => ({ id: item.id, name: item.name, category: item.category === "DEEP" ? "Deep Clean" : "Smart Clean", risk: "LOW", description: connected ? `Reclaimable: ${item.size}` : undefined }))}
        metrics={[{ label: "Reclaimable", value: `${totalReclaimableGB} GB` }]}
        safety={[
          { label: "Excluded", value: "Cookies, passwords, history, documents" },
          { label: "Cleaned", value: "Caches, temp, crash dumps, Recycle Bin" },
          { label: "Recovery", value: "Deleted files cannot be restored", tone: "warn" },
        ]}
        blockedReason={!connected ? "Connect the desktop service to clean storage" : null}
      />
      <OptimizationProgressModal
        progressKey="storage"
        open={showStoreRun && storeRun !== null}
        onClose={() => setShowStoreRun(false)}
        title="STORAGE OPTIMIZATION"
        subtitle={`Cleaning ${storeRun?.ops.length ?? 0} selected categor${storeRun?.ops.length === 1 ? "y" : "ies"}`}
        icon={<HardDrive />}
        status={storeRun?.status ?? "Running"}
        percent={storeRun?.result ? progressPercent(storeRun.result.operations.length, storeRun.ops.length, storeRun.status) : null}
        completed={storeRun?.result ? storeRun.result.operations.length : null}
        total={storeRun?.ops.length ?? null}
        stages={buildStages(["execution", "verification", "completed"], storeRun?.status === "Running" ? "execution" : "verification", storeRun?.status ?? "Running")}
        details={detailRowsFromResult(storeRun?.result)}
        counts={storeRun?.result ? countResults(storeRun.result.operations) : null}
        operation={{
          name: storeRun?.status === "Running" ? "Waiting for the desktop service to finish cleanup" : storeRun?.status === "Verifying" ? "Reading drive usage back" : "Storage cleanup",
          description: storeRun?.message ?? (storeRun?.status === "Running" ? "Per-category progress is not reported for this request; results appear when it finishes." : undefined),
          category: "Storage Optimization",
        }}
        error={storeRun?.error}
      />
    </div>
  );
}

/* ───────── SYSTEM TOOLS ───────── */
const TOOLS = [
  ["System File Checker (SFC)", "REPAIR & INTEGRITY", true],
  ["DISM Component Store Repair", "REPAIR & INTEGRITY", true],
  ["Check Disk (read-only scan)", "HARDWARE & BIOS", true],
  ["Memory Diagnostic Scheduler", "MEMORY", true],
  ["Clear Standby Memory", "MEMORY", true],
  ["Temp & Cache Cleanup", "CLEANUP", false],
  ["Component Store Cleanup", "CLEANUP", true],
  ["Reset Windows Update Cache", "WINDOWS OS", true],
  ["Rebuild Icon & Thumbnail Cache", "WINDOWS OS", false],
  ["Reset Network Stack (Winsock)", "NETWORK", true],
  ["Flush DNS Resolver Cache", "NETWORK", false],
  ["Restart Graphics Driver", "GPU & DISPLAY", false],
  ["Clear DirectX Shader Cache", "GPU & DISPLAY", false],
  ["Battery & Energy Report", "HARDWARE & BIOS", true],
  ["Re-register Store Apps", "ADVANCED", true],
  ["Reboot to UEFI Firmware", "ADVANCED", true],
] as const;
/** Category order shared by the filter and the grouped panels. */
const TOOL_CATEGORIES = [
  "CLEANUP",
  "MEMORY",
  "REPAIR & INTEGRITY",
  "HARDWARE & BIOS",
  "WINDOWS OS",
  "NETWORK",
  "GPU & DISPLAY",
  "ADVANCED",
] as const;
const TOOL_CATEGORY_ICON: Record<(typeof TOOL_CATEGORIES)[number], LucideIcon> = {
  CLEANUP: Eraser,
  MEMORY: MemoryStick,
  "REPAIR & INTEGRITY": ShieldCheck,
  "HARDWARE & BIOS": Cpu,
  "WINDOWS OS": Monitor,
  NETWORK: Network,
  "GPU & DISPLAY": MonitorCog,
  ADVANCED: Settings2,
};
const DESTRUCTIVE_TOOL_IDS = new Set([
  "memory-diagnostic",
  "reset-windows-update",
  "reset-winsock",
  "restart-gpu",
  "uefi-reboot",
]);

interface SystemToolJobDto {
  jobId?: string;
  toolId?: string;
  toolName?: string;
  state?: string; // QUEUED, STARTING, RUNNING, WAITING_FOR_ELEVATION, CANCELLING, COMPLETED, COMPLETED_WITH_WARNINGS, FAILED, TIMED_OUT, CANCELLED, REQUIRES_RESTART, REQUIRES_USER_ACTION
  status?: string;
  success?: boolean;
  progress?: number;
  target?: string;
  processName?: string;
  backendOwner?: string;
  startedAtUtc?: string;
  endedAtUtc?: string;
  elapsedMs?: number;
  exitCode?: number | null;
  message?: string;
  outputSummary?: string;
  recentOutputLines?: string[];
  reportPath?: string | null;
  requiresReboot?: boolean;
  requiresUserAction?: boolean;
  reclaimedBytes?: number;
}

export function ToolsPage() {
  const connected = useIsBackendConnected();
  const [c, setC] = useState("ALL TOOLS");
  const [q, setQ] = useState("");
  const [activity, setActivity] = useState<string[]>([]);
  const [runT, setRunT] = useState<string | null>(null);
  const [runDetail, setRunDetail] = useState<string>("");
  const [toolBusy, setToolBusy] = useState(false);
  const [toolProgress, setToolProgress] = useState(0);
  const [toolStatus, setToolStatus] = useState<"running" | "success" | "failed">("running");
  const [confirmTool, setConfirmTool] = useState<string | null>(null);
  const [info, setInfo] = useState<string | null>(null);
  const [catalogStatus, setCatalogStatus] = useState<Record<string, string>>({});
  const [catalogMeta, setCatalogMeta] = useState<Record<string, {
    risk?: string;
    requiresAdmin?: boolean;
    applicability?: string;
    reason?: string;
    category?: string;
  }>>({});
  const [activeJob, setActiveJob] = useState<SystemToolJobDto | null>(null);
  const [elapsedSec, setElapsedSec] = useState(0);

  useEffect(() => {
    if (!toolBusy) return;
    const interval = setInterval(() => {
      setElapsedSec((s) => s + 1);
    }, 1000);
    return () => clearInterval(interval);
  }, [toolBusy]);

  const normToolJob = (raw: unknown): SystemToolJobDto => {
    const r = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
    const summaryVal = r["outputSummary"] ?? r["OutputSummary"];
    return {
      ...(r as unknown as SystemToolJobDto),
      jobId: String(r["jobId"] ?? r["JobId"] ?? ""),
      toolId: String(r["toolId"] ?? r["ToolId"] ?? ""),
      state: String(r["state"] ?? r["State"] ?? ""),
      status: String(r["status"] ?? r["Status"] ?? ""),
      message: String(r["message"] ?? r["Message"] ?? ""),
      ...(typeof summaryVal === "string" ? { outputSummary: summaryVal } : {}),
      progress: Number(r["progress"] ?? r["Progress"] ?? 0),
      success: Boolean(r["success"] ?? r["Success"]),
      requiresReboot: Boolean(r["requiresReboot"] ?? r["RequiresReboot"]),
    };
  };

  const refreshToolsCatalog = async (notify = false) => {
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    try {
      const res = (await sendHostRequest("tools:catalog", undefined, 15000)) as Array<Record<string, unknown>>;
      if (!Array.isArray(res)) throw new Error("System tools catalog scan did not return a tool list.");
      const map: Record<string, string> = {};
      const metaMap: Record<string, {
        risk?: string;
        requiresAdmin?: boolean;
        applicability?: string;
        reason?: string;
        category?: string;
      }> = {};
      for (const t of res) {
        const tName = t["name"] ?? t["Name"];
        const tApp = t["applicability"] ?? t["Applicability"];
        if (typeof tName === "string") {
          if (typeof tApp === "string") map[tName] = tApp;
          metaMap[tName] = {
            risk: String(t["risk"] ?? t["Risk"] ?? "Safe"),
            requiresAdmin: Boolean(t["requiresAdmin"] ?? t["RequiresAdmin"]),
            ...(typeof tApp === "string" ? { applicability: tApp } : {}),
            ...(typeof (t["reason"] ?? t["Reason"]) === "string" ? { reason: String(t["reason"] ?? t["Reason"]) } : {}),
            ...(typeof (t["category"] ?? t["Category"]) === "string" ? { category: String(t["category"] ?? t["Category"]) } : {}),
          };
        }
      }
      setCatalogStatus(map);
      setCatalogMeta(metaMap);
      if (notify) toast.success("System tools catalog refreshed");
    } catch (err) {
      if (notify) toast.error("Failed to refresh tools", { description: err instanceof Error ? err.message : String(err) });
      throw err instanceof Error ? err : new Error(String(err));
    }
  };

  const scan = usePageScan("tools", () => refreshToolsCatalog(false));

  const isTerminalState = (state?: string): boolean => {
    if (!state) return false;
    return (
      state === "COMPLETED" ||
      state === "COMPLETED_WITH_WARNINGS" ||
      state === "FAILED" ||
      state === "TIMED_OUT" ||
      state === "CANCELLED" ||
      state === "REQUIRES_RESTART" ||
      state === "REQUIRES_USER_ACTION" ||
      state === "WAITING_FOR_ELEVATION"
    );
  };

  const handleJobCompleted = (name: string, job: SystemToolJobDto) => {
    setToolBusy(false);
    setActiveJob(job);
    setToolProgress(100);
    const ok =
      job.success ||
      job.state === "COMPLETED" ||
      job.state === "COMPLETED_WITH_WARNINGS" ||
      job.state === "REQUIRES_RESTART";
    setToolStatus(ok ? "success" : "failed");
    const summary = job.message || job.outputSummary || (ok ? "Completed" : "Failed");
    setRunDetail(summary);
    setActivity((a) => [`${name} — ${summary}`, ...a]);

    if (!ok) {
      toast.error(`${name} did not succeed`, { description: summary });
    } else if (job.requiresReboot || job.state === "REQUIRES_RESTART") {
      toast.warning(`${name} finished — Restart required`, { description: summary });
    } else if (job.state === "COMPLETED_WITH_WARNINGS") {
      toast.warning(`${name} finished with warnings`, { description: summary });
    } else {
      toast.success(`${name} completed`, { description: summary });
    }
    void refreshToolsCatalog(false).catch(() => undefined);
  };

  const executeTool = async (name: string, confirmed = false) => {
    const toolId = TOOL_NAME_TO_ID[name] ?? name;
    setRunT(name);
    setRunDetail("Starting operation on Windows backend...");
    setToolStatus("running");
    setToolBusy(true);
    setToolProgress(10);
    setElapsedSec(0);
    setActiveJob(null);

    try {
      const initRes = normToolJob(await sendHostRequest("tools:execute", { toolId, confirmed }, 20000));

      if (initRes.status === "RequiresConfirmation") {
        setConfirmTool(name);
        setToolBusy(false);
        setRunT(null);
        return;
      }

      if (initRes.status === "RequiresAdmin") {
        setToolProgress(100);
        setToolStatus("failed");
        setToolBusy(false);
        setActiveJob(initRes);
        setRunDetail(initRes.message || "Administrator elevation is required.");
        toast.error(`${name} requires Administrator elevation`);
        return;
      }

      if (initRes.status === "Unsupported") {
        setToolProgress(100);
        setToolStatus("failed");
        setToolBusy(false);
        setActiveJob(initRes);
        setRunDetail(initRes.message || "Not supported on this platform.");
        toast.error(`${name} is unsupported`, { description: initRes.message });
        return;
      }

      setActiveJob(initRes);
      setRunDetail(initRes.message || "Executing operation...");
      setToolProgress(initRes.progress || 15);

      if (isTerminalState(initRes.state)) {
        handleJobCompleted(name, initRes);
        return;
      }

      const jobId = initRes.jobId;
      if (!jobId) {
        handleJobCompleted(name, initRes);
        return;
      }

      // Asynchronous status polling loop
      let finished = false;
      while (!finished) {
        await new Promise((resolve) => setTimeout(resolve, 800));
        try {
          const pollRes = normToolJob(await sendHostRequest("tools:job-status", { jobId }, 10000));
          if (pollRes && pollRes.jobId === jobId) {
            setActiveJob(pollRes);
            if (pollRes.progress !== undefined && pollRes.progress > 0) {
              setToolProgress(pollRes.progress);
            }
            if (pollRes.message) {
              setRunDetail(pollRes.message);
            }

            if (isTerminalState(pollRes.state)) {
              finished = true;
              handleJobCompleted(name, pollRes);
              break;
            }
          }
        } catch (pollErr) {
          console.warn("Tool polling transient warning:", pollErr);
        }
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      setToolProgress(100);
      setToolStatus("failed");
      setRunDetail(msg);
      setActivity((a) => [`${name} — failed: ${msg}`, ...a]);
      toast.error(`${name} failed`, { description: msg });
      setToolBusy(false);
    }
  };

  const cancelActiveJob = async () => {
    if (!activeJob?.jobId) return;
    try {
      setRunDetail("Requesting cancellation...");
      await sendHostRequest("tools:cancel", { jobId: activeJob.jobId }, 10000);
      toast.info("Cancellation requested");
    } catch (err) {
      toast.error("Failed to cancel job", { description: String(err) });
    }
  };

  const requestToolRun = (name: string) => {
    const toolId = TOOL_NAME_TO_ID[name] ?? name;
    if (DESTRUCTIVE_TOOL_IDS.has(toolId)) {
      setConfirmTool(name);
      return;
    }
    void executeTool(name, true);
  };

  const vis = TOOLS.filter(
    (t) => (c === "ALL TOOLS" || t[1] === c) && t[0].toLowerCase().includes(q.toLowerCase()),
  );

  const groups = TOOL_CATEGORIES.map((cat) => ({
    cat,
    Icon: TOOL_CATEGORY_ICON[cat],
    items: vis.filter((t) => t[1] === cat),
  })).filter((g) => g.items.length > 0);

  return (
    <div className="eo-tools space-y-3">
      <PageHeader
        title="System Tools & Health Diagnostics"
        sub="Unified toolbox — 16 advanced Windows diagnostics, repair, and cleanup tools."
        actions={
          <Btn variant="ghost" onClick={() => void refreshToolsCatalog(true)}>
            Refresh
          </Btn>
        }
      />
      <div className="eo-tools-toolbar">
        <SearchBox placeholder="Search tools, categories, or components…" value={q} onChange={setQ} />
        <Chips
          label="Tool category"
          className="eo-tools-filter"
          options={["ALL TOOLS", ...TOOL_CATEGORIES]}
          value={c}
          onChange={setC}
        />
        <span className="eo-tools-count" aria-live="polite">
          {vis.length} of {TOOLS.length} tools
        </span>
      </div>
      {groups.length > 0 && (
        <div className="eo-tools-grid">
          {groups.map(({ cat, Icon, items }) => (
            <section key={cat} className="eo-card eo-tool-group" aria-label={`${cat} tools`}>
              <header className="eo-tool-group-head">
                <span className="eo-tool-icon" aria-hidden="true">
                  <Icon className="h-3.5 w-3.5" />
                </span>
                <Label as="h2">{cat}</Label>
                <span className="eo-tool-count">{items.length}</span>
              </header>
              <ul className="eo-tool-list">
                {items.map(([n, , elev]) => (
                  <li key={n} className="eo-tool-row">
                    <div className="eo-tool-main">
                      <span className="eo-tool-name" title={n}>
                        {n}
                      </span>
                      {elev ? (
                        <Badge tone="warning">REQUIRES ELEVATION</Badge>
                      ) : (
                        <Badge tone="success">STANDARD</Badge>
                      )}
                    </div>
                    <span className="eo-tool-actions">
                      <Btn size="sm" variant="ghost" onClick={() => setInfo(n)}>
                        Info
                      </Btn>
                      <Btn
                        size="sm"
                        variant={toolBusy && runT === n ? "secondary" : "primary"}
                        onClick={() => {
                          if (toolBusy && runT === n) {
                            setRunT(n);
                          } else if (!toolBusy) {
                            requestToolRun(n);
                          }
                        }}
                      >
                        {toolBusy && runT === n ? "Running…" : "Run"}
                      </Btn>
                    </span>
                  </li>
                ))}
              </ul>
            </section>
          ))}
        </div>
      )}
      {!vis.length && (
        <EmptyState
          title="NO TOOLS FOUND"
          sub="No system tools or diagnostics match your current search query or active category."
          action={
            <Btn
              size="sm"
              onClick={() => {
                setC("ALL TOOLS");
                setQ("");
              }}
            >
              Reset all filters
            </Btn>
          }
        />
      )}
      <Card className="eo-tools-activity">
        <SectionTitle title="RECENT TOOL ACTIVITY" />
        <p className="text-xs text-muted-foreground">
          {activity.length ? activity.join(" · ") : "No tool actions executed in this session yet."}
        </p>
      </Card>
      <Modal
        open={!!runT}
        onClose={() => setRunT(null)}
        title={`TOOL: ${runT ?? ""}`}
        sub={activeJob?.target || catalogStatus[runT ?? ""] || "Windows Subsystem"}
        footer={
          <>
            <span className="mr-auto text-[11px] text-success flex items-center gap-1.5">
              <span className="inline-block h-1.5 w-1.5 rounded-full bg-success"></span>
              Transactional safety active
            </span>
            {toolBusy && activeJob?.jobId && (
              <Btn
                size="sm"
                variant="danger"
                onClick={() => void cancelActiveJob()}
              >
                Cancel Tool
              </Btn>
            )}
            <Btn
              variant="ghost"
              onClick={() => setRunT(null)}
            >
              {toolBusy ? "Run in background" : "Close"}
            </Btn>
          </>
        }
      >
        <div className="mb-2 flex items-center justify-between text-[11px] font-bold tracking-wider">
          <Badge
            tone={
              toolBusy
                ? "cyan"
                : activeJob?.state === "REQUIRES_RESTART"
                ? "warning"
                : activeJob?.state === "COMPLETED_WITH_WARNINGS"
                ? "warning"
                : activeJob?.success || toolStatus === "success"
                ? "success"
                : "danger"
            }
          >
            {activeJob?.state || (toolBusy ? "RUNNING" : toolStatus === "failed" ? "EXECUTION FAILED" : "EXECUTION COMPLETE")}
          </Badge>
          <span className="font-mono text-cyan">{toolProgress}%</span>
        </div>
        <Bar
          value={toolProgress}
          tone={
            toolBusy
              ? "cyan"
              : activeJob?.state === "REQUIRES_RESTART"
              ? "warning"
              : activeJob?.success || toolStatus === "success"
              ? "success"
              : "danger"
          }
        />
        <p className="mt-2.5 text-xs font-medium text-foreground leading-relaxed">{runDetail}</p>

        {activeJob?.requiresReboot && (
          <div className="mt-3 flex items-start gap-2 rounded border border-warning/30 bg-warning/10 p-2.5 text-xs text-warning">
            <span className="font-bold">⚠️ SYSTEM RESTART REQUIRED:</span>
            <span>This tool made changes that will take full effect after rebooting Windows.</span>
          </div>
        )}

        <div className="mt-4 grid grid-cols-2 gap-2.5 sm:grid-cols-3 lg:grid-cols-5 text-left">
          <div className="rounded border border-border/40 bg-card/40 p-2.5">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-muted-foreground">TARGET</div>
            <div className="mt-1 text-xs font-bold text-foreground truncate" title={activeJob?.target || "Local PC"}>
              {activeJob?.target || "Local PC"}
            </div>
          </div>
          <div className="rounded border border-border/40 bg-card/40 p-2.5">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-muted-foreground">PROCESS</div>
            <div className="mt-1 text-xs font-bold text-foreground truncate" title={activeJob?.processName || "System Tool"}>
              {activeJob?.processName || "System Tool"}
            </div>
          </div>
          <div className="rounded border border-border/40 bg-card/40 p-2.5">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-muted-foreground">ELAPSED</div>
            <div className="mt-1 text-xs font-mono font-bold text-cyan">
              {activeJob?.elapsedMs
                ? `${(activeJob.elapsedMs / 1000).toFixed(1)}s`
                : `${elapsedSec}s`}
            </div>
          </div>
          <div className="rounded border border-border/40 bg-card/40 p-2.5">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-muted-foreground">BACKEND</div>
            <div className="mt-1 text-xs font-bold text-foreground truncate" title={activeJob?.backendOwner || "Windows Service"}>
              {activeJob?.backendOwner || "Windows Service"}
            </div>
          </div>
          <div className="rounded border border-border/40 bg-card/40 p-2.5">
            <div className="text-[10px] font-semibold uppercase tracking-wider text-muted-foreground">STATUS</div>
            <div className="mt-1 text-xs font-bold truncate">
              <span className={toolBusy ? "text-cyan" : activeJob?.success ? "text-success" : "text-danger"}>
                {activeJob?.state || (toolBusy ? "RUNNING" : toolStatus.toUpperCase())}
              </span>
            </div>
          </div>
        </div>

        {((activeJob?.recentOutputLines && activeJob.recentOutputLines.length > 0) || activeJob?.outputSummary) && (
          <div className="mt-3.5">
            <div className="mb-1 text-[10px] uppercase font-bold tracking-wider text-cyan">Live Output Stream</div>
            <div className="max-h-44 overflow-y-auto rounded border border-border/40 bg-black/60 p-2.5 font-mono text-[11px] leading-relaxed text-muted-foreground select-text">
              {activeJob?.recentOutputLines && activeJob.recentOutputLines.length > 0 ? (
                activeJob.recentOutputLines.map((line, idx) => (
                  <div key={idx} className="whitespace-pre-wrap break-all">{line}</div>
                ))
              ) : (
                <div className="whitespace-pre-wrap break-all">{activeJob?.outputSummary}</div>
              )}
            </div>
          </div>
        )}
      </Modal>
      <Modal
        open={!!confirmTool}
        onClose={() => setConfirmTool(null)}
        title={`Confirm ${confirmTool ?? "System Action"}`}
        sub="This operation resets system subsystems or schedules an immediate reboot."
        footer={
          <>
            <Btn variant="ghost" onClick={() => setConfirmTool(null)}>
              Cancel
            </Btn>
            <Btn
              variant="danger"
              onClick={() => {
                const target = confirmTool;
                setConfirmTool(null);
                if (target) void executeTool(target, true);
              }}
            >
              Confirm & Run
            </Btn>
          </>
        }
      >
        <p className="text-xs text-muted-foreground">
          You are about to execute <strong className="text-foreground">{confirmTool}</strong>. Ensure open work is saved before proceeding.
        </p>
      </Modal>
      <Modal
        open={!!info}
        onClose={() => setInfo(null)}
        title={info ?? ""}
        footer={<Btn onClick={() => setInfo(null)}>Close</Btn>}
      >
        {(() => {
          const toolEntry = TOOLS.find((t) => t[0] === info);
          const toolId = info ? (TOOL_NAME_TO_ID[info] ?? info) : "";
          const spec = TOOL_DETAILS[toolId];
          const live = info ? catalogMeta[info] : undefined;
          const elevRequired = live?.requiresAdmin ?? toolEntry?.[2] ?? false;
          const sections: Array<[string, string]> = [
            ["FUNCTION OVERVIEW", spec?.overview ?? (live?.reason || "Executes native Windows diagnostic or maintenance command via BiosOptimizer.Service.")],
            ["TECHNICAL SPECIFICATION & ENGINE", spec?.spec ?? "Native Win32 / Service execution through SystemToolsOrchestrator."],
            ["AFFECTED SUBSYSTEMS & COMPONENTS", spec?.subsystems ?? (live?.category || toolEntry?.[1] || "Windows System")],
          ];
          return (
            <>
              {sections.map(([s, body]) => (
                <div key={s} className="mb-3">
                  <Label className="mb-1 text-cyan">{s}</Label>
                  <p className="text-xs text-muted-foreground">{body}</p>
                </div>
              ))}
              <Label className="mb-1 text-cyan">SECURITY & EXECUTION ARCHITECTURE</Label>
              <Cols cols="1fr 1fr">
                <KV k="SAFETY LEVEL" v={live?.risk || "Safe"} />
                <KV k="ELEVATION" v={elevRequired ? "Administrator" : "Standard User"} />
                <KV k="APPLICABILITY" v={live?.applicability || catalogStatus[info ?? ""] || (connected ? "Ready" : "Offline")} />
                <KV k="VERIFICATION" v="Exit code + stdout telemetry" />
              </Cols>
            </>
          );
        })()}
      </Modal>
    </div>
  );
}


/* ───────── PROCESS INTELLIGENCE ───────── */
interface ProcRow {
  n: string;
  mem: number;
  cpu: number;
  s: string;
  why: string;
  pid: number;
  publisher: string;
}

export function ProcessReductionPage() {
  const connected = useIsBackendConnected();
  const [procs, setProcs] = useState<ProcRow[]>([]);
  const [f, setF] = useState("ALL");
  const [sort, setSort] = useState("SAFETY + RAM");
  const [busy, setBusy] = useState(false);

  const loadProcesses = async () => {
    if (!hasNativeBackend()) throw new Error("Backend disconnected.");
    const res = (await sendHostRequest("processes:scan", undefined, 25000)) as Array<Record<string, unknown>>;
    if (!Array.isArray(res)) throw new Error("Process scan did not return a process list.");
    setProcs(
      res.map((p) => {
        const rawSafety = String(p["safetyLevel"] ?? p["SafetyLevel"] ?? "CAUTION").toUpperCase();
        const s = rawSafety.includes("SAFE")
          ? "SAFE TO TERMINATE"
          : rawSafety.includes("CAUTION")
            ? "CAUTION"
            : "PROTECTED / SYSTEM";
        return {
          n: String(p["processName"] ?? p["ProcessName"] ?? p["displayName"] ?? p["DisplayName"] ?? "Process"),
          mem: Math.round(Number(p["ramUsageMb"] ?? p["RamUsageMb"] ?? 0)),
          cpu: Math.round(Number(p["cpuUsagePercent"] ?? p["CpuUsagePercent"] ?? 0) * 10) / 10,
          s,
          why: String(p["reason"] ?? p["Reason"] ?? "Background process"),
          pid: Number(p["processId"] ?? p["ProcessId"] ?? 0),
          publisher: String(p["publisher"] ?? p["Publisher"] ?? "Unknown"),
        };
      }),
    );
  };

  const scan = usePageScan("process-reduction", loadProcesses);
  const procItems = useMemo(
    () =>
      procs.map((p) => ({
        id: p.pid,
        risk: p.s === "SAFE TO TERMINATE" ? ("SAFE" as const) : ("PROTECTED" as const),
      })),
    [procs],
  );
  const procSel = useModedSelection("process-reduction", procItems);
  const { sel, setSel } = procSel;
  const [confirm, setConfirm] = useState(false);
  const [d, setD] = useState<ProcRow | null>(null);
  const vis = procs
    .filter(
      (p) =>
        f === "ALL" ||
        p.s === f ||
        (f === "HIGH MEMORY (>100MB)" && p.mem > 100) ||
        (f === "HIGH CPU (>1%)" && p.cpu > 1),
    )
    .sort((a, b) =>
      sort === "RAM"
        ? b.mem - a.mem
        : sort === "CPU"
          ? b.cpu - a.cpu
          : sort === "NAME"
            ? a.n.localeCompare(b.n)
            : a.s.localeCompare(b.s) || b.mem - a.mem,
    );
  const tone = (s: string) =>
    (s === "SAFE TO TERMINATE" ? "success" : s === "CAUTION" ? "warning" : "cyan") as
      | "success"
      | "warning"
      | "cyan";
  const ready = procs.length > 0;
  const terminateReason = whyDisabled(
    [!connected, "Connect the Windows desktop service to manage background processes"],
    [busy, "Process termination already in progress"],
    [!sel.size, "Select at least one safe-to-terminate background process"],
  );

  return (
    <div className="space-y-4">
      <PageHeader
        title="Process Intelligence"
        badges={<Badge tone="cyan">PROTECTED SYSTEM PROCESSES</Badge>}
        sub="Analyze running background processes and safely recover memory."
        scan={scan}
      />
      <StatTiles
        items={[
          {
            label: "SAFE TO TERMINATE",
            value: ready ? procs.filter((p) => p.s === "SAFE TO TERMINATE").length : "—",
            sub: "Classified as safe",
            tone: "success",
          },
          { label: "SELECTED", value: ready ? sel.size : "—", sub: "Marked for safe termination", tone: "cyan" },
          {
            label: "RAM RECLAIMABLE",
            value: ready ? `${procs.filter((p) => sel.has(p.pid)).reduce((a, p) => a + p.mem, 0)} MB` : "—",
            sub: "From selected processes",
          },
          {
            label: "SYSTEM STATUS",
            value: ready ? "Healthy" : "Not scanned",
            sub: ready ? "Based on process & memory state" : "Awaiting background service",
            tone: ready ? "success" : "muted",
          },
        ]}
      />
      <Card>
        <div className="mb-3 flex flex-wrap items-center justify-between gap-3.5">
          <Chips
            options={[
              "ALL",
              "SAFE TO TERMINATE",
              "CAUTION",
              "PROTECTED / SYSTEM",
              "HIGH MEMORY (>100MB)",
              "HIGH CPU (>1%)",
            ]}
            value={f}
            onChange={setF}
          />
          <div className="flex gap-1.5">
            <SelectionBar
              count={sel.size}
              total={procSel.eligibleCount}
              onAll={procSel.selectAll}
              onClear={() => setSel(new Set())}
              allLabel="Select all safe"
              autoLabel="ALL SAFE"
              moded={procSel}
            />
          </div>
        </div>
        <div className="mb-3 flex items-center gap-2">
          <Label>SORT:</Label>
          <Chips options={["SAFETY + RAM", "RAM", "CPU", "NAME"]} value={sort} onChange={setSort} />
        </div>
        <Label className="mb-2 text-foreground">BACKGROUND PROCESS CANDIDATES</Label>
        <div className="eo-data-table rounded-lg border border-border">
          <div
            className="grid bg-window px-3 py-2 eo-label text-[10px] text-subtle"
            style={{
              gridTemplateColumns:
                "26px 60px minmax(130px, 1fr) 45px 145px minmax(90px, 1fr) 45px 50px",
            }}
          >
            <span>SEL</span>
            <span>MEMORY</span>
            <span>PROCESS &amp; IDENTITY</span>
            <span>CPU</span>
            <span>SAFETY LEVEL</span>
            <span>REASON</span>
            <span>PID</span>
            <span>ACTION</span>
          </div>
          {vis.map((p) => {
            const safe = p.s === "SAFE TO TERMINATE";
            const checked = safe && sel.has(p.pid);
            return (
              <div
                key={p.pid}
                className="grid items-center border-t border-border px-3 py-2 text-[12px]"
                style={{
                  gridTemplateColumns:
                    "26px 60px minmax(130px, 1fr) 45px 145px minmax(90px, 1fr) 45px 50px",
                }}
              >
                <button
                  type="button"
                  disabled={!safe}
                  aria-label={safe ? `Select ${p.n}` : `${p.n} protected`}
                  onClick={() => safe && procSel.toggle(p.pid)}
                  className="inline-flex"
                >
                  <SelectMark state={!safe ? "locked" : checked ? "on" : "off"} />
                </button>
                <span>{p.mem} MB</span>
                <span className="font-semibold truncate">{p.n}</span>
                <span>{p.cpu}%</span>
                <Badge tone={tone(p.s)}>{p.s}</Badge>
                <span className="text-muted-foreground truncate">{p.why}</span>
                <span className="font-mono text-subtle">{p.pid}</span>
                <Btn size="sm" variant="ghost" onClick={() => setD(p)}>
                  Info
                </Btn>
              </div>
            );
          })}
          {!vis.length && (
            <EmptyState
              title="No active process list available"
              sub="Connect the ERROR OPTIMIZER background service to inspect running background processes."
            />
          )}
        </div>
        <div className="mt-3 flex justify-end">
          <Btn
            variant="danger"
            disabled={Boolean(terminateReason)}
            disabledReason={terminateReason}
            onClick={() => setConfirm(true)}
          >
            Terminate selected
          </Btn>
        </div>
      </Card>
      <Modal
        open={confirm}
        onClose={() => setConfirm(false)}
        title="Terminate selected processes?"
        footer={
          <>
            <Btn variant="ghost" onClick={() => setConfirm(false)}>
              Cancel
            </Btn>
            <Btn
              variant="danger"
              disabled={busy}
              onClick={async () => {
                const pids = Array.from(sel).map((x) => Number(x)).filter((n) => n > 0);
                setConfirm(false);
                if (!pids.length) return;
                setBusy(true);
                try {
                  const res = (await sendHostRequest("processes:kill", { pids }, 30000)) as {
                    terminated?: number;
                    killed?: number;
                    Killed?: number;
                    accessDenied?: number;
                    skippedProtected?: number;
                  } | null;
                  setSel(new Set());
                  const terminated =
                    typeof res?.terminated === "number"
                      ? res.terminated
                      : typeof res?.killed === "number"
                        ? res.killed
                        : typeof res?.Killed === "number"
                          ? res.Killed
                          : pids.length;
                  const denied = typeof res?.accessDenied === "number" ? res.accessDenied : 0;
                  const skippedProt = typeof res?.skippedProtected === "number" ? res.skippedProtected : 0;
                  if (terminated === 0 && (denied > 0 || skippedProt > 0 || pids.length > 0)) {
                    toast.error("No processes terminated", {
                      description: denied > 0
                        ? `${denied} process(es) denied access (Administrator privilege may be required).`
                        : `${skippedProt} protected or already-exited process(es) skipped.`,
                    });
                  } else {
                    const noteParts: string[] = [];
                    if (denied > 0) noteParts.push(`${denied} access denied`);
                    if (skippedProt > 0) noteParts.push(`${skippedProt} protected skipped`);
                    toast.success(`Terminated ${terminated} selected process${terminated === 1 ? "" : "es"}`, {
                      ...(noteParts.length > 0 ? { description: noteParts.join(" · ") } : {}),
                    });
                  }
                  await loadProcesses();
                } catch (err) {
                  toast.error("Process termination failed", { description: err instanceof Error ? err.message : String(err) });
                } finally {
                  setBusy(false);
                }
              }}
            >
              Confirm terminate
            </Btn>
          </>
        }
      >
        <p className="text-sm text-muted-foreground">
          Warning: the selected background processes will be terminated immediately. Unsaved data in
          them may be lost.
        </p>
      </Modal>
      <Modal
        open={!!d}
        onClose={() => setD(null)}
        title={d?.n ?? ""}
        footer={<Btn onClick={() => setD(null)}>Close</Btn>}
      >
        {d && (
          <>
            <KV k="Process ID (PID):" v={d.pid} />
            <KV k="Publisher / Company:" v={d.publisher || "Unknown"} />
            <KV k="Working Set Memory:" v={`${d.mem} MB`} />
            <KV k="CPU Usage (Approx):" v={`${d.cpu}%`} />
            <KV k="Safety Level:" v={d.s} />
            <KV k="Analysis Reason:" v={d.why} />
          </>
        )}
      </Modal>
    </div>
  );
}
