import { useCallback, useEffect, useState } from "react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import {
  Activity,
  MonitorSmartphone,
  ShieldCheck,
  BrainCircuit,
  Settings as SettingsIcon,
  Zap,
  Wifi,
  Info,
  ShieldAlert,
} from "lucide-react";
import {
  PageHeader,
  Card,
  Choice,
  SearchField,
  Toggle,
  OperationCard,
  Inventory,
  metricOperation,
  timeLabel,
} from "./shared";
import { RunButton, useDemo, applyBackendSettingsToState } from "./engine";
import {
  configurationSnapshot,
  removablePackages,
  emulators,
  connectedEmulator,
  type Operation,
} from "@/lib/demo";
import { FpsBoost } from "./fps-boost";
import { PowerProfiles } from "./power-profiles";
import { Workload } from "./workload";
import { ProcessKiller } from "./process-killer";
import { getRouteApi } from "@tanstack/react-router";

export function Emulator() {
  const { state, update, desktop } = useDemo();
  const [picked, setEmulator] = useState<string | null>(null);
  const [showDevices, setShowDevices] = useState(false);
  const [liveScan, setLiveScan] = useState<Record<string, unknown> | null>(null);
  const [devicesList, setDevicesList] = useState<Array<Record<string, unknown>> | null>(null);
  const [devicesMessage, setDevicesMessage] = useState<string | null>(null);
  const [discovering, setDiscovering] = useState(false);
  const [scanError, setScanError] = useState<string | null>(null);

  const refreshDetection = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setDiscovering(true);
    setScanError(null);
    try {
      const res = await sendHostRequest<Record<string, unknown>>("emulator-debloater:detect", undefined, 15000);
      if (res && typeof res === "object") {
        setLiveScan(res);
      }
    } catch (err) {
      setScanError(err instanceof Error ? err.message : "Emulator discovery failed.");
    } finally {
      setDiscovering(false);
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    let cancelled = false;
    setDiscovering(true);
    setScanError(null);
    sendHostRequest<Record<string, unknown>>("emulator-debloater:detect", undefined, 15000)
      .then((res) => {
        if (!cancelled && res && typeof res === "object") {
          setLiveScan(res);
        }
      })
      .catch((err) => {
        if (!cancelled) {
          setScanError(err instanceof Error ? err.message : "Emulator discovery failed.");
        }
      })
      .finally(() => {
        if (!cancelled) setDiscovering(false);
      });
    return () => {
      cancelled = true;
    };
  }, [desktop.isDesktop]);

  const activeInst =
    liveScan && typeof liveScan["activeInstance"] === "object" && liveScan["activeInstance"] !== null
      ? (liveScan["activeInstance"] as Record<string, unknown>)
      : null;
  const detectedList = Array.isArray(liveScan?.["detectedEmulators"])
    ? (liveScan!["detectedEmulators"] as Array<Record<string, unknown>>)
    : [];
  const firstInst = activeInst ?? detectedList[0] ?? null;
  const connectedDevs = Array.isArray(liveScan?.["connectedDevices"])
    ? (liveScan!["connectedDevices"] as Array<Record<string, unknown>>)
    : [];
  const livePackages = Array.isArray(liveScan?.["packages"])
    ? (liveScan!["packages"] as Array<Record<string, unknown>>)
    : [];
  const guestCap =
    liveScan && typeof liveScan["guestCapability"] === "object" && liveScan["guestCapability"] !== null
      ? (liveScan["guestCapability"] as Record<string, unknown>)
      : null;

  const liveInstalled = liveScan ? liveScan["emulatorInstalled"] === true : false;
  const liveRunning = liveScan ? liveScan["emulatorRunning"] === true : false;
  const liveAdbRunning = liveScan ? liveScan["adbServerRunning"] === true : false;
  const liveConnected = liveScan ? liveScan["deviceConnected"] === true : false;
  const liveSerial =
    (typeof firstInst?.["deviceSerial"] === "string" && firstInst["deviceSerial"]) ||
    (typeof connectedDevs[0]?.["serial"] === "string" && connectedDevs[0]["serial"]) ||
    "";
  const liveAndroid =
    (typeof firstInst?.["androidVersion"] === "string" && firstInst["androidVersion"]) || "";
  const liveName =
    (typeof firstInst?.["displayName"] === "string" && firstInst["displayName"]) || "";
  const liveAdbPath =
    (typeof liveScan?.["adbResolvedPath"] === "string" && liveScan["adbResolvedPath"]) || "";
  const liveMsg =
    (typeof liveScan?.["connectionMessage"] === "string" && liveScan["connectionMessage"]) || "";

  const desktopStatusSummary = !desktop.isDesktop
    ? ""
    : scanError
      ? scanError
      : discovering
        ? "Scanning for installed Android emulators…"
        : !liveScan
          ? "Ready to detect emulators"
          : !liveInstalled
            ? !liveAdbPath
              ? "No Android emulator detected · ADB is not installed or could not be located"
              : "No Android emulator detected"
            : !liveConnected
              ? "No Android devices connected"
              : liveMsg || "Device connected";

  const emulatorOptions =
    desktop.isDesktop && detectedList.length > 0
      ? detectedList
          .map((inst) => String(inst["displayName"] ?? inst["emulatorKind"] ?? ""))
          .filter(Boolean)
      : emulators;
  const selectedInst =
    (picked
      ? detectedList.find(
          (inst) =>
            String(inst["displayName"] ?? "") === picked ||
            String(inst["emulatorKind"] ?? "") === picked,
        )
      : null) ?? firstInst;
  const emulator =
    picked ??
    (desktop.isDesktop
      ? liveName || emulatorOptions[0] || "BlueStacks 5"
      : state.connectedEmulator || "BlueStacks 5");
  const linked = desktop.isDesktop ? (liveConnected ? liveName || liveSerial || "Connected" : "") : connectedEmulator(state);
  const connected = desktop.isDesktop ? liveConnected : !!linked;
  const detected = desktop.isDesktop ? liveInstalled : !!state.settings["deviceDetected"];
  const conn = () =>
    update((s) => ({
      ...s,
      settings: { ...s.settings, deviceDetected: true, deviceConnected: true },
      connectedEmulator: emulator,
    }));
  const applyLiveScan = (res: unknown) => {
    if (desktop.isDesktop && res && typeof res === "object") {
      const rec = res as Record<string, unknown>;
      setScanError(null);
      setLiveScan((prev) => {
        const hasDetected = Array.isArray(rec["detectedEmulators"]) && rec["detectedEmulators"].length > 0;
        if (rec["success"] === false && !hasDetected && prev) {
          return {
            ...prev,
            deviceConnected: false,
            connectionMessage:
              typeof rec["connectionMessage"] === "string" && rec["connectionMessage"]
                ? rec["connectionMessage"]
                : prev["connectionMessage"],
          };
        }
        return rec;
      });
      setDevicesList(null);
      setDevicesMessage(null);
    }
  };
  const applyBatchUpdatedScan = (res: unknown) => {
    if (!desktop.isDesktop || !res || typeof res !== "object") return;
    const rec = res as Record<string, unknown>;
    if (rec["updatedScan"] && typeof rec["updatedScan"] === "object") {
      setLiveScan(rec["updatedScan"] as Record<string, unknown>);
    } else {
      void refreshDetection();
    }
  };
  const deviceOp = (id: string, name: string, risk: Operation["risk"] = "Low"): Operation => ({
    ...metricOperation(id, name, risk, "Emulator"),
    dependencies: ["device"],
  });
  const liveRemovableIds = livePackages
    .filter((p) => Number(p["safetyTier"]) === 0 && p["isEnabled"] !== false)
    .map((p) => String(p["packageId"] ?? ""))
    .filter(Boolean);
  const liveUninstallIds = livePackages
    .filter(
      (p) =>
        (Number(p["safetyTier"]) === 0 || p["eligibleForAggressiveUninstall"] === true) &&
        p["isInstalledForUser0"] !== false,
    )
    .map((p) => String(p["packageId"] ?? ""))
    .filter(Boolean);
  const targets = desktop.isDesktop ? liveRemovableIds : removablePackages(state.packages);
  const uninstallTargets = desktop.isDesktop ? liveUninstallIds : removablePackages(state.packages);
  const liveInstanceId =
    (typeof selectedInst?.["instanceId"] === "string" && selectedInst["instanceId"]) || "";
  const liveEmulatorKind =
    (typeof selectedInst?.["emulatorKind"] === "string" && selectedInst["emulatorKind"]) || "";
  const liveActivity = desktop.isDesktop
    ? state.activity
        .filter(
          (entry) =>
            [
              "Detect Emulator",
              "Connect Default",
              "Restart ADB",
              "List devices",
              "One-Click Bulk Disable",
              "One-Click Bulk Uninstall",
              "80+ Pro Perfect Tweaks",
              "Free Fire FPS Boost",
            ].includes(entry.name) || entry.name.startsWith("Connect "),
        )
        .slice(0, 6)
    : state.activity
        .filter(
          (entry) =>
            [
              "Detect Emulator",
              "Connect Default",
              "Restart ADB",
              "List demo devices",
              "One-Click Bulk Disable",
              "One-Click Bulk Uninstall",
              "80+ Pro Perfect Tweaks",
              "Free Fire FPS Boost",
            ].includes(entry.name) || entry.name.startsWith("Connect "),
        )
        .slice(0, 6);
  const activity = liveActivity;
  const noTargets = desktop.isDesktop
    ? liveConnected
      ? "No eligible removable packages found on the connected emulator."
      : "Connect an emulator via Device console before running package actions."
    : "No removable packages left. Reset demo data in Settings to restore them.";
  const setPackages = (status: string) =>
    update((s) => ({
      ...s,
      packages: {
        ...s.packages,
        ...Object.fromEntries(removablePackages(s.packages).map((p) => [p, status])),
      },
    }));
  return (
    <>
      <PageHeader
        title="Emulator Debloater"
        subtitle="A leaner emulator. A better gaming experience."
        eyebrow="ANDROID PERFORMANCE SUITE"
      />
      <div className="welcome-strip">
        <span>
          <MonitorSmartphone size={17} />
          {desktop.isDesktop
            ? "Live Windows ADB & emulator integration."
            : "All devices, packages, and ADB operations are simulated."}
        </span>
        <span className={connected ? "green" : scanError ? "warning" : "muted"}>
          {desktop.isDesktop
            ? desktopStatusSummary
            : connected ? "Demo device connected" : "Ready to detect"}
        </span>
      </div>
      <Card
        title="Device console"
        icon={<MonitorSmartphone size={18} />}
        extra={
          <span className="label-pill">
            {desktop.isDesktop
              ? connected ? "Connected · ADB" : "Not connected · ADB"
              : connected ? "Connected · Demo ADB" : "Not connected · Demo ADB"}
          </span>
        }
      >
        <dl className="device-stats">
          {[
            [
              "Emulator",
              desktop.isDesktop
                ? liveName || (liveScan ? "Not detected" : "Not scanned")
                : linked || (detected ? emulator : "Not detected"),
              detected,
            ],
            [
              "Process",
              desktop.isDesktop ? (liveRunning ? "Running" : "Stopped") : detected ? "Running" : "Stopped",
              desktop.isDesktop ? liveRunning : detected,
            ],
            [
              "Android version",
              desktop.isDesktop ? (liveAndroid || "—") : detected ? "Android 11" : "—",
              desktop.isDesktop ? !!liveAndroid : detected,
            ],
            [
              "Device serial",
              desktop.isDesktop ? (liveSerial || "—") : connected ? "emulator-5554" : "—",
              connected,
            ],
            [
              "ADB server",
              desktop.isDesktop
                ? liveAdbRunning
                  ? liveAdbPath ? `Running (${liveAdbPath})` : "Running"
                  : liveAdbPath ? `Idle (${liveAdbPath})` : "Not located"
                : connected ? "Demo running" : "Idle",
              desktop.isDesktop ? liveAdbRunning : connected,
            ],
            [
              "Root status",
              desktop.isDesktop
                ? guestCap?.["rootAvailable"] === true
                  ? `Rooted (${String(guestCap["rootMethod"] ?? "su")})`
                  : liveConnected
                    ? "Not rooted"
                    : "—"
                : connected
                  ? "Not rooted"
                  : "—",
              connected,
            ],
          ].map(([k, v, on]) => (
            <div key={String(k)} className={on ? "live" : ""}>
              <dt>{k}</dt>
              <dd>{v}</dd>
            </div>
          ))}
        </dl>
        <div className="console-grid">
          <Choice
            label="Emulator selection"
            value={emulator}
            options={emulatorOptions}
            onChange={setEmulator}
          />
          <RunButton
            op={metricOperation("custom-connect", "Connect Custom")}
            label="Connect Custom"
            {...(desktop.isDesktop && liveInstanceId ? { payload: { instanceId: liveInstanceId } } : {})}
            onResult={applyLiveScan}
            done={() => {
              if (!desktop.isDesktop) conn();
            }}
          />
          <RunButton
            op={metricOperation("detect-emulator", "Detect Emulator")}
            label="Detect Emulator"
            onResult={applyLiveScan}
            done={() => {
              if (!desktop.isDesktop) {
                update((s) => ({ ...s, settings: { ...s.settings, deviceDetected: true } }));
              }
            }}
          />
          <RunButton
            op={metricOperation("connect-default", "Connect Default")}
            label="Connect Default"
            {...(desktop.isDesktop && liveInstanceId ? { payload: { instanceId: liveInstanceId } } : {})}
            onResult={applyLiveScan}
            done={() => {
              if (!desktop.isDesktop) conn();
            }}
          />
          <RunButton
            op={metricOperation("restart-adb", "Restart ADB")}
            label="Restart ADB"
            {...(desktop.isDesktop && liveInstanceId ? { payload: { instanceId: liveInstanceId } } : {})}
            onResult={(res) => {
              if (!desktop.isDesktop || !res || typeof res !== "object") return;
              const rec = res as Record<string, unknown>;
              setLiveScan((prev) =>
                prev
                  ? {
                      ...prev,
                      adbServerRunning: rec["adbServerRunning"] === true,
                      deviceConnected: false,
                      connectionMessage:
                        typeof rec["message"] === "string" ? rec["message"] : prev["connectionMessage"],
                    }
                  : prev,
              );
              void refreshDetection();
            }}
            done={() => {
              if (!desktop.isDesktop) {
                update((s) => ({ ...s, settings: { ...s.settings, deviceConnected: false } }));
              }
            }}
          />
          <RunButton
            op={metricOperation("devices", desktop.isDesktop ? "List devices" : "List demo devices")}
            label="Devices"
            onResult={(res) => {
              if (!desktop.isDesktop || !res || typeof res !== "object") return;
              const rec = res as Record<string, unknown>;
              const list = Array.isArray(rec["devices"])
                ? (rec["devices"] as Array<Record<string, unknown>>)
                : [];
              setDevicesList(list);
              setDevicesMessage(typeof rec["message"] === "string" ? rec["message"] : null);
              setShowDevices(true);
            }}
            done={() => {
              if (!desktop.isDesktop) setShowDevices((shown) => !shown);
            }}
          />
        </div>
        {showDevices && (
          <div className="device-list">
            <b>{desktop.isDesktop ? "Connected ADB devices" : "Demo devices"}</b>
            <p className="muted">
              {desktop.isDesktop
                ? (devicesList ?? connectedDevs).length > 0
                  ? (devicesList ?? connectedDevs)
                      .map((d) => `${String(d["serial"] ?? "device")} · ${String(d["state"] ?? "device")}`)
                      .join(" | ")
                  : devicesMessage || liveMsg || "No connected ADB devices found."
                : connected
                  ? `${linked} · emulator-5554 · Android 11 · Connected`
                  : "No connected demo devices. Use Connect Default to add a simulated device."}
            </p>
          </div>
        )}
      </Card>
      <div className="emulator-operation-grid">
        <OperationCard
          op={{
            ...deviceOp("bulk-disable", "One-Click Bulk Disable", "Medium"),
            description: desktop.isDesktop
              ? liveConnected
                ? `Safely disable ${targets.length} eligible bloatware package(s) via ADB. System components stay protected.`
                : "Safely disable eligible bloatware packages via ADB. System components stay protected."
              : "Disable unnecessary demo packages. System components stay protected.",
            eligible: targets.length > 0,
            ineligibleReason: noTargets,
            success: desktop.isDesktop
              ? `${targets.length} eligible packages disabled.`
              : `${targets.length} demo packages disabled.`,
          }}
          {...(desktop.isDesktop
            ? {
                payload: {
                  instanceId: liveInstanceId,
                  expectedDeviceSerial: liveSerial,
                  packageIds: targets,
                },
                onResult: applyBatchUpdatedScan,
              }
            : {})}
          done={() => {
            if (!desktop.isDesktop) setPackages("Disabled");
          }}
        />
        <OperationCard
          op={{
            ...deviceOp("bulk-uninstall", "One-Click Bulk Uninstall", "High"),
            description: desktop.isDesktop
              ? liveConnected
                ? `Uninstall ${uninstallTargets.length} eligible bloatware package(s) for user 0 via ADB. System components stay protected.`
                : "Uninstall eligible bloatware packages for user 0 via ADB. System components stay protected."
              : "Remove unwanted demo packages. System components stay protected.",
            eligible: uninstallTargets.length > 0,
            ineligibleReason: noTargets,
            success: desktop.isDesktop
              ? `${uninstallTargets.length} eligible packages uninstalled.`
              : `${uninstallTargets.length} demo packages uninstalled.`,
          }}
          {...(desktop.isDesktop
            ? {
                payload: {
                  instanceId: liveInstanceId,
                  expectedDeviceSerial: liveSerial,
                  packageIds: uninstallTargets,
                  confirmed: true,
                },
                onResult: applyBatchUpdatedScan,
              }
            : {})}
          done={() => {
            if (!desktop.isDesktop) setPackages("Uninstalled");
          }}
        />
        <OperationCard
          op={{
            ...deviceOp("emulator-tweaks", "80+ Pro Perfect Tweaks", "Medium"),
            description: desktop.isDesktop
              ? "Apply verified Android graphics, memory, and input tweaks via ADB."
              : "Fine-tune graphics, memory, and input in the demo emulator.",
            eligible: !desktop.isDesktop || liveConnected,
            ineligibleReason: noTargets,
            success: desktop.isDesktop ? "Emulator performance tweaks applied." : "Demo performance tweaks applied.",
          }}
          {...(desktop.isDesktop
            ? {
                payload: {
                  instanceId: liveInstanceId,
                  expectedDeviceSerial: liveSerial,
                  emulatorKind: liveEmulatorKind,
                },
              }
            : {})}
        />
      </div>
      <FpsBoost
        liveConnected={liveConnected}
        liveEmulatorName={liveName}
        liveInstanceId={liveInstanceId}
        liveDeviceSerial={liveSerial}
        liveEmulatorKind={liveEmulatorKind}
        detectedEmulators={detectedList
          .map((inst) => String(inst["displayName"] ?? inst["emulatorKind"] ?? ""))
          .filter(Boolean)}
      />
      <Card
        title="Live activity"
        icon={<Activity size={18} />}
        extra={
          <span className="label-pill">
            {desktop.isDesktop ? "ADB & operation feed" : "Simulated event feed"}
          </span>
        }
      >
        <div aria-live="polite">
          {activity.length ? (
            <Inventory
              headers={["Operation", "Status", "Time", "Details"]}
              rowKeys={activity.map((entry) => entry.id)}
              rows={activity.map((entry) => [
                entry.name,
                <span
                  key={entry.id}
                  className={
                    entry.status === "Completed"
                      ? "green"
                      : entry.status === "Failed"
                        ? "warning"
                        : "muted"
                  }
                >
                  {entry.status}
                </span>,
                timeLabel(entry.time),
                entry.detail,
              ])}
            />
          ) : (
            <div className="empty-activity">
              {desktop.isDesktop
                ? "No emulator activity yet. Run a device console or optimization operation to see live results here."
                : "No emulator activity yet. Run a device console or optimization operation to see simulated events here."}
            </div>
          )}
        </div>
      </Card>
    </>
  );
}
export function AI() {
  const { state, update, desktop } = useDemo();
  const route = getRouteApi("/ai");
  const navigate = route.useNavigate();
  const search = route.useSearch();
  const [guide, setGuide] = useState(false);
  const tab = ["workload", "power", "process"].includes(search.tab ?? "")
    ? (search.tab ?? "workload")
    : "workload";
  const changeTab = (tab: string) =>
    navigate({ search: (prev) => ({ ...prev, tab }), replace: true });
  const lastScan = state.lastProcessScan || state.lastWorkloadScan;
  const toggleAiEngine = (key: string) => {
    const next = !state.settings[key];
    update((s) => ({
      ...s,
      settings: { ...s.settings, [key]: next },
    }));
    if (desktop.isDesktop) {
      if (key === "aiProcessEngine") {
        sendHostRequest("ai-process-killer:toggle-master", { enabled: next }).catch(() => {});
      } else {
        if (key === "workloadAuto" && next) {
          sendHostRequest("workload:monitor-start").catch(() => {});
        }
        sendHostRequest("settings:save", { [key]: next }).catch(() => {});
      }
    }
  };
  return (
    <>
      <PageHeader
        title="AI Optimization"
        subtitle="Workload-aware optimization and Windows power scheme governance."
        eyebrow="INTELLIGENT, WORKLOAD-AWARE DECISIONS"
      >
        <span className="label-pill active-pill">
          <span className="status-dot" aria-hidden="true" />
          Engine: Ready
        </span>
        <span className="label-pill">System Scan: {lastScan ? "Scanned" : "Idle"}</span>
        <span className="muted">Last scan · {timeLabel(lastScan)}</span>
        <button aria-expanded={guide} onClick={() => setGuide(!guide)}>
          Guide
        </button>
      </PageHeader>
      {guide && (
        <div className="inline-config">
          <b>How AI Optimization works</b>
          <p>
            {desktop.isDesktop
              ? "Three Windows engines coordinate workload detection, power scheme governance, and safe background process cleanup while protecting essential system components."
              : "Three engines run on the demo inventory: Workload Optimization detects running apps, Power Plan recommends one Windows power scheme, and Process Killer protects essential components. Every operation is simulated — your PC is never modified."}
          </p>
          <button onClick={() => setGuide(false)}>Close</button>
        </div>
      )}
      <div className="welcome-strip">
        <span>
          <BrainCircuit size={17} />
          {desktop.isDesktop
            ? "Live Windows workload, power scheme, and process intelligence"
            : "Rule-based demo recommendations · no external AI service or real process access"}
        </span>
        <span className="green">
          <ShieldCheck size={14} />
          Essential components protected
        </span>
      </div>
      <div className="ai-engine-controls">
        <span className="eyebrow">AI ENGINE CONTROLS</span>
        <div className="engine-grid">
          {[
            {
              name: "AI Workload Optimization",
              key: "workloadAuto",
              description: "Detect workloads and prepare safe, supported recommendations.",
              tab: "workload",
            },
            {
              name: "AI Power Plan",
              key: "aiPowerEngine",
              description: desktop.isDesktop
                ? "Recommend and enforce optimal Windows power schemes."
                : "Recommend one of the two simulated AI power profiles.",
              tab: "power",
            },
            {
              name: "AI Process Killer",
              key: "aiProcessEngine",
              description: desktop.isDesktop
                ? "Monitor background applications while protecting essential Windows components."
                : "Monitor demo applications while protecting essential components.",
              tab: "process",
            },
          ].map((engine) => (
            <div className="engine-control" key={engine.key}>
              <div>
                <button className="text-button" onClick={() => changeTab(engine.tab)}>
                  {engine.name}
                </button>
                <Toggle
                  label={`${engine.name} engine`}
                  checked={!!state.settings[engine.key]}
                  onChange={() => toggleAiEngine(engine.key)}
                />
              </div>
              <p>{engine.description}</p>
              <span className="label-pill">
                <span className="status-dot" />
                {state.settings[engine.key]
                  ? desktop.isDesktop
                    ? "Monitoring active"
                    : "Demo monitoring enabled"
                  : "Ready · manual operations"}
              </span>
            </div>
          ))}
        </div>
      </div>
      <div className="ai-tabs" role="tablist" aria-label="AI optimization modules">
        {[
          { id: "workload", name: "Workload Optimization" },
          { id: "power", name: "Power Plan Optimization" },
          { id: "process", name: "AI Process Killer" },
        ].map((t) => (
          <button
            role="tab"
            aria-selected={tab === t.id}
            key={t.id}
            onClick={() => changeTab(t.id)}
          >
            {t.name}
          </button>
        ))}
        <RunButton
          op={{
            ...metricOperation("ai-refresh", "Refresh AI inventory"),
            success: "Demo inventory refreshed.",
          }}
          label="Refresh"
          done={() => {
            const now = new Date().toISOString();
            // A fresh read of the demo inventory: closed processes have started again.
            update((s) => ({
              ...s,
              lastProcessScan: now,
              lastWorkloadScan: now,
              closedProcesses: [],
            }));
          }}
        />
      </div>
      <div hidden={tab !== "workload"} role="tabpanel" aria-label="Workload Optimization">
        <Workload />
      </div>
      <div hidden={tab !== "power"} role="tabpanel" aria-label="Power Plan Optimization">
        <PowerProfiles />
      </div>
      <div hidden={tab !== "process"} role="tabpanel" aria-label="AI Process Killer">
        <ProcessKiller />
      </div>
    </>
  );
}
type LiveBackup = {
  id: string;
  sourceKind: "transaction" | "v4Backup";
  optimizationId?: string;
  name: string;
  time: string;
  type: string;
  status: string;
  integrity?: string;
  target?: string;
  restoreSupported: boolean;
  errorDetail?: string;
  snapshot: Record<string, boolean>;
};

const BLOCKED_BACKUP_STATUSES = new Set([
  "BACKUP_WRITE_FAILED",
  "BACKUP_FAILED",
  "FAILED",
  "CANCELLED",
  "BACKUP_CANCELLED",
  "UNSUPPORTED",
  "BACKUP_UNSUPPORTED",
]);

function formatBackupTimestamp(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  const pad = (n: number) => String(n).padStart(2, "0");
  return `${pad(d.getDate())}-${pad(d.getMonth() + 1)}-${d.getFullYear()} ${pad(d.getHours())}-${pad(d.getMinutes())}-${pad(d.getSeconds())}`;
}

export function Backup() {
  const { state, update, desktop } = useDemo();
  const [q, setQ] = useState("");
  const [type, setType] = useState("All backups");
  const [detail, setDetail] = useState("");
  const [liveBackups, setLiveBackups] = useState<LiveBackup[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);

  const refreshBackups = () => {
    if (!desktop.isDesktop) return;
    setLoadError(null);
    sendHostRequest<{
      transactions?: Array<{
        transactionId?: string;
        optimizationId?: string;
        optimizationName?: string;
        category?: string;
        timestamp?: string;
        status?: string;
        canRollback?: boolean;
        verificationStatus?: string;
        integrityHash?: string;
        sha256Hash?: string;
        targetKey?: string;
        registryPath?: string;
        errorMessage?: string;
      }>;
      v4Backups?: Array<{
        id?: string;
        backupId?: string;
        optimizationId?: string;
        name?: string;
        description?: string;
        createdAt?: string;
        timestamp?: string;
        type?: string;
        status?: string;
        integrityValid?: boolean;
        canRestore?: boolean;
        target?: string;
      }>;
    }>("backup:list", { offset: 0, limit: 150 })
      .then((res) => {
        const items: LiveBackup[] = [];
        const seen = new Set<string>();

        for (const tx of res?.transactions ?? []) {
          const id = tx.transactionId || "";
          const rawStatus = (tx.status || "").toUpperCase();
          if (!id || seen.has(id) || BLOCKED_BACKUP_STATUSES.has(rawStatus)) continue;
          seen.add(id);
          const ts = tx.timestamp || "";
          const baseName = tx.optimizationName || tx.optimizationId || id;
          const displayName =
            ts && !baseName.includes(" - ")
              ? `${baseName} - ${formatBackupTimestamp(ts)}`
              : baseName;
          items.push({
            id,
            sourceKind: "transaction",
            ...(tx.optimizationId ? { optimizationId: tx.optimizationId } : {}),
            name: displayName,
            time: ts || new Date().toISOString(),
            type: tx.category || "Transactional",
            status:
              rawStatus === "ROLLED_BACK"
                ? "Restored"
                : tx.verificationStatus === "INTEGRITY_FAILED"
                  ? "Integrity Failed"
                  : "Valid · Ready",
            ...(tx.sha256Hash || tx.integrityHash
              ? { integrity: tx.sha256Hash || tx.integrityHash }
              : {}),
            ...(tx.registryPath || tx.targetKey ? { target: tx.registryPath || tx.targetKey } : {}),
            restoreSupported: tx.canRollback !== false && tx.verificationStatus !== "INTEGRITY_FAILED",
            ...(tx.errorMessage ? { errorDetail: tx.errorMessage } : {}),
            snapshot: {},
          });
        }

        for (let i = 0; i < (res?.v4Backups ?? []).length; i++) {
          const b = res!.v4Backups![i]!;
          const id = b.backupId || b.id || "";
          const rawStatus = (b.status || "").toUpperCase();
          if (!id || seen.has(id) || BLOCKED_BACKUP_STATUSES.has(rawStatus)) continue;
          if (b.integrityValid === false) continue;
          seen.add(id);
          const ts = b.createdAt || b.timestamp || "";
          const baseName = b.name || b.description || `Snapshot ${id}`;
          const displayName =
            ts && !baseName.includes(" - ")
              ? `${baseName} - ${formatBackupTimestamp(ts)}`
              : baseName;
          items.push({
            id,
            sourceKind: "v4Backup",
            ...(b.optimizationId ? { optimizationId: b.optimizationId } : {}),
            name: displayName,
            time: ts || new Date().toISOString(),
            type: b.type || "Pre-optimization snapshot",
            status: "Valid · Ready",
            restoreSupported: b.canRestore !== false,
            ...(b.target ? { target: b.target } : {}),
            snapshot: {},
          });
        }

        items.sort((a, b) => Date.parse(b.time) - Date.parse(a.time));
        setLiveBackups(items);
      })
      .catch((err) => {
        setLoadError(err instanceof Error ? err.message : "Failed to load persisted backups.");
      });
  };

  useEffect(() => {
    if (!desktop.isDesktop) return;
    refreshBackups();
  }, [desktop.isDesktop]);

  const backupRows: LiveBackup[] = desktop.isDesktop
    ? (liveBackups ?? [])
    : state.backups.map((b) => ({
        id: b.id,
        sourceKind: "v4Backup" as const,
        name: b.name,
        time: b.time,
        type: b.type,
        status: "Valid · Ready",
        restoreSupported: true,
        snapshot: b.snapshot,
      }));

  const availableTypes = [
    "All backups",
    ...Array.from(new Set(backupRows.map((b) => b.type).filter(Boolean))),
  ];
  const selectedDetail = backupRows.find((b) => b.id === detail);

  return (
    <>
      <PageHeader
        title="Backup"
        subtitle="Peace of mind, before every change. Recovery, when you need it."
      />
      <Card
        title="Backup inventory"
        extra={
          <div className="actions">
            <RunButton
              op={{
                ...metricOperation("restore-all", "Restore All Backups", "High", "Backup"),
                eligible: backupRows.some((b) => b.restoreSupported),
                ineligibleReason: "No valid persisted backups are available to restore.",
                warning:
                  "This restores all valid persisted backups in safe reverse order.",
                success: "All eligible persisted backups restored.",
              }}
              label="Restore All Backups"
              done={() => {
                if (desktop.isDesktop) {
                  refreshBackups();
                  return;
                }
                const first = state.backups[0];
                if (!first) return;
                update((s) => ({
                  ...s,
                  startup: { ...first.snapshot },
                  auto: { ...s.auto, enabled: false, paused: false, next: "" },
                }));
              }}
            />
          </div>
        }
      >
        <div className="toolbar">
          <SearchField value={q} onChange={setQ} placeholder="Search backups..." />
          <Choice
            label="Backup type"
            value={availableTypes.includes(type) ? type : "All backups"}
            options={availableTypes}
            onChange={setType}
          />
        </div>
        {loadError && (
          <p className="field-error" role="alert">
            {loadError}
          </p>
        )}
        <Inventory
          headers={["Backup name", "Timestamp", "Type", "Status", "Actions"]}
          rowKeys={backupRows
            .filter(
              (b) =>
                b.name.toLowerCase().includes(q.toLowerCase()) &&
                (type === "All backups" || b.type === type),
            )
            .map((b) => b.id)}
          rows={backupRows
            .filter(
              (b) =>
                b.name.toLowerCase().includes(q.toLowerCase()) &&
                (type === "All backups" || b.type === type),
            )
            .map((b) => [
              b.name,
              new Date(b.time).toLocaleString(),
              b.type,
              <span className={b.status.includes("Failed") ? "field-error" : "green"} key={b.id}>
                {b.status}
              </span>,
              <div className="actions" key={b.id}>
                <button onClick={() => setDetail(detail === b.id ? "" : b.id)}>Details</button>
                <RunButton
                  op={{
                    ...metricOperation(
                      b.sourceKind === "transaction" ? `restore-tx-${b.id}` : `restore-${b.id}`,
                      `Restore ${b.name}`,
                      "Medium",
                      "Backup",
                    ),
                    eligible: b.restoreSupported,
                    ineligibleReason: "This backup cannot be restored or failed integrity checks.",
                  }}
                  label="Restore"
                  payload={
                    b.sourceKind === "transaction"
                      ? { transactionId: b.id }
                      : { id: b.id, backupId: b.id }
                  }
                  done={() => {
                    if (desktop.isDesktop) {
                      refreshBackups();
                      return;
                    }
                    const demoMatch = state.backups.find((x) => x.id === b.id);
                    const cfg =
                      demoMatch && "configuration" in demoMatch && demoMatch.configuration
                        ? (demoMatch.configuration as ReturnType<typeof configurationSnapshot>)
                        : undefined;
                    update((s) => ({
                      ...s,
                      ...(b.type !== "Startup configuration" && cfg ? cfg : {}),
                      startup: { ...b.snapshot },
                      auto: {
                        ...(b.type !== "Startup configuration" && cfg ? cfg.auto : s.auto),
                        enabled: false,
                        paused: false,
                        next: "",
                      },
                    }));
                  }}
                />
              </div>,
            ])}
        />
        {selectedDetail && (
          <div className="inline-config">
            <b>Validated recovery record</b>
            <p>
              ID: <code>{selectedDetail.id}</code> · Type: {selectedDetail.type} · Status:{" "}
              {selectedDetail.status}
              {selectedDetail.optimizationId ? ` · Optimization: ${selectedDetail.optimizationId}` : ""}
              {selectedDetail.target ? ` · Target: ${selectedDetail.target}` : ""}
              {selectedDetail.integrity ? ` · Integrity: ${selectedDetail.integrity}` : ""}
              {selectedDetail.errorDetail ? ` · Error: ${selectedDetail.errorDetail}` : ""}
            </p>
            <button onClick={() => setDetail("")}>Close</button>
          </div>
        )}
      </Card>
    </>
  );
}
export function Settings() {
  const { state, update, desktop } = useDemo();
  const theme = state.settings["themeLight"] ? "Light" : "Charcoal";
  const accent = state.settings["accentNeutral"]
    ? "Neutral"
    : state.settings["accentSage"]
      ? "Sage"
      : "Mint";
  const [busyKeys, setBusyKeys] = useState<Record<string, boolean>>({});
  const [settingsFeedback, setSettingsFeedback] = useState<{ kind: "ok" | "err"; text: string } | null>(null);
  const [updateResult, setUpdateResult] = useState<{ kind: "ok" | "err"; text: string } | null>(null);
  const [licenseError, setLicenseError] = useState<string | null>(null);
  const [licenseInfo, setLicenseInfo] = useState<{
    planName?: string;
    status?: string;
    isLicensed?: boolean;
    maskedLicenseKey?: string;
    supportId?: string;
    expiresAtUtc?: string;
    daysRemaining?: number;
    failureReason?: string;
    entitlements?: Array<{ name?: string; feature?: string; code?: string }>;
  } | null>(null);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    let cancelled = false;
    sendHostRequest<typeof licenseInfo>("license:status")
      .then((res) => {
        if (!cancelled && res) {
          setLicenseInfo(res);
          setLicenseError(null);
        }
      })
      .catch((err) => {
        if (!cancelled) {
          setLicenseError(err instanceof Error ? err.message : "Failed to load license status.");
        }
      });
    sendHostRequest<Record<string, unknown>>("settings:get")
      .then((res) => {
        if (cancelled || !res) return;
        update((s) => applyBackendSettingsToState(s, res));
      })
      .catch((err) => {
        if (!cancelled) {
          setSettingsFeedback({
            kind: "err",
            text: err instanceof Error ? err.message : "Failed to load backend settings.",
          });
        }
      });
    void desktop.refreshAutoState();
    return () => {
      cancelled = true;
    };
  }, [desktop.isDesktop, desktop.refreshAutoState, update]);

  const isBusy = (key: string) => !!busyKeys[key];
  const setKeyBusy = (key: string, val: boolean) =>
    setBusyKeys((prev) => (val ? { ...prev, [key]: true } : { ...prev, [key]: false }));

  const saveBackendPatch = async (key: string, patch: Record<string, unknown>) => {
    if (isBusy(key)) return;
    setKeyBusy(key, true);
    setSettingsFeedback(null);
    try {
      const saved = await sendHostRequest<Record<string, unknown>>("settings:save", patch);
      if (saved && typeof saved === "object") {
        update((s) => applyBackendSettingsToState(s, saved));
      }
    } catch (err) {
      setSettingsFeedback({
        kind: "err",
        text: err instanceof Error ? err.message : `Failed to update ${key}.`,
      });
    } finally {
      setKeyBusy(key, false);
    }
  };

  const toggle = async (name: string) => {
    if (!desktop.isDesktop) {
      update((s) =>
        name === "Auto Optimization"
          ? { ...s, auto: { ...s.auto, enabled: !s.auto.enabled, paused: false } }
          : { ...s, settings: { ...s.settings, [name]: !s.settings[name] } },
      );
      return;
    }
    if (isBusy(name)) return;
    if (name === "Start with Windows" || name === "Start Minimized") {
      const nextWin =
        name === "Start with Windows"
          ? !state.settings["Start with Windows"]
          : !!state.settings["Start with Windows"];
      const nextMin =
        name === "Start Minimized"
          ? !state.settings["Start Minimized"]
          : !!state.settings["Start Minimized"];
      await saveBackendPatch(name, {
        startWithWindows: nextWin,
        startMinimized: nextMin,
      });
      return;
    }
    if (name === "AI Optimization") {
      setKeyBusy(name, true);
      setSettingsFeedback(null);
      try {
        const res = await sendHostRequest<{
          aiOptimizationEnabled?: boolean;
          config?: Record<string, unknown>;
        }>("global-config:toggle-ai");
        if (res?.config && typeof res.config === "object") {
          update((s) => applyBackendSettingsToState(s, res.config!));
        } else if (typeof res?.aiOptimizationEnabled === "boolean") {
          update((s) => ({
            ...s,
            settings: { ...s.settings, "AI Optimization": !!res.aiOptimizationEnabled },
          }));
        }
      } catch (err) {
        setSettingsFeedback({
          kind: "err",
          text: err instanceof Error ? err.message : "Failed to toggle AI Optimization.",
        });
      } finally {
        setKeyBusy(name, false);
      }
      return;
    }
    if (name === "Auto Optimization") {
      setKeyBusy(name, true);
      setSettingsFeedback(null);
      try {
        const snap = await sendHostRequest<Record<string, unknown>>("auto:save-config", {
          enabled: !desktop.autoState.enabled,
          paused: false,
          intervalMin: desktop.autoState.intervalMin,
          tasks: desktop.autoState.tasks,
          autoBackup: desktop.autoState.autoBackup,
        });
        if (snap && typeof snap === "object") {
          desktop.applyAutoSnapshot(snap);
        } else {
          await desktop.refreshAutoState();
        }
      } catch (err) {
        setSettingsFeedback({
          kind: "err",
          text: err instanceof Error ? err.message : "Failed to update Auto Optimization.",
        });
      } finally {
        setKeyBusy(name, false);
      }
      return;
    }
    const keyMap: Record<string, string> = {
      "Animations & Motions": "uiAnimations",
      "Automatic Transactional Backup": "autoBackup",
      "Emulator Debloater Safe Mode Only": "emulatorDebloaterSafeModeOnly",
      "Allow Emulator Advanced Uninstall": "emulatorAdvancedUninstallEnabled",
    };
    const backendKey = keyMap[name];
    if (backendKey) {
      await saveBackendPatch(name, { [backendKey]: !state.settings[name] });
    }
  };

  const handleCheckForUpdates = async () => {
    if (!desktop.isDesktop || isBusy("update:check")) return;
    setKeyBusy("update:check", true);
    setUpdateResult(null);
    try {
      const res = await sendHostRequest<{
        success?: boolean;
        message?: string;
        snapshot?: {
          phase?: string;
          latestVersion?: string | null;
          updateAvailable?: boolean;
          errorMessage?: string;
        };
      }>("update:check");
      const msg =
        res?.message ||
        res?.snapshot?.errorMessage ||
        (res?.snapshot?.updateAvailable && res.snapshot.latestVersion
          ? `Update available: v${res.snapshot.latestVersion}`
          : "Application is up to date.");
      setUpdateResult({
        kind: res?.success === false ? "err" : "ok",
        text: msg,
      });
    } catch (err) {
      setUpdateResult({
        kind: "err",
        text: err instanceof Error ? err.message : "Update check failed.",
      });
    } finally {
      setKeyBusy("update:check", false);
    }
  };

  const handleRestoreDefaults = async () => {
    if (!desktop.isDesktop || isBusy("settings:reset-defaults")) return;
    setKeyBusy("settings:reset-defaults", true);
    setSettingsFeedback(null);
    try {
      const resetSettings = await sendHostRequest<Record<string, unknown>>("settings:reset-defaults");
      if (resetSettings && typeof resetSettings === "object") {
        update((s) => applyBackendSettingsToState(s, resetSettings));
      }
      await desktop.refreshAutoState();
      setSettingsFeedback({
        kind: "ok",
        text: "Default settings restored and persisted. Mandatory safety confirmations remain active.",
      });
    } catch (err) {
      setSettingsFeedback({
        kind: "err",
        text: err instanceof Error ? err.message : "Failed to restore default settings.",
      });
    } finally {
      setKeyBusy("settings:reset-defaults", false);
    }
  };

  const groups: Record<string, string[]> = {
    Appearance: ["Animations & Motions"],
    Startup: ["Start with Windows", "Start Minimized", "AI Optimization", "Auto Optimization"],
    "Safety & Recovery": [
      "Confirm Medium Risk",
      "Confirm High Risk",
      "Automatic Transactional Backup",
      "Emulator Debloater Safe Mode Only",
      "Allow Emulator Advanced Uninstall",
    ],
  };

  const describeSetting = (n: string) => {
    if (n.startsWith("Confirm")) {
      return "Mandatory safety confirmation remains active for all medium and high-risk operations.";
    }
    if (!desktop.isDesktop) {
      return n.includes("Windows")
        ? "Simulated preference only; no Windows startup integration."
        : n === "Auto Optimization"
          ? "Use Dashboard configuration for the active recurring schedule."
          : "Persisted demo preference. No real system changes.";
    }
    switch (n) {
      case "Start with Windows":
        return "Register ERROR OPTIMIZER V4 to launch automatically when you sign in to Windows.";
      case "Start Minimized":
        return "Start in the background / system tray when launched at Windows startup.";
      case "AI Optimization":
        return "Enable backend AI optimization policies and workload/power automation.";
      case "Auto Optimization":
        return "Enable the active recurring background optimization schedule.";
      case "Automatic Transactional Backup":
        return "Capture a real SafetyKernel rollback snapshot before applying optimizations.";
      case "Emulator Debloater Safe Mode Only":
        return "Restrict Emulator Debloater actions to verified safe packages only.";
      case "Allow Emulator Advanced Uninstall":
        return "Permit advanced package uninstall actions inside Emulator Debloater.";
      default:
        return "Persisted application preference.";
    }
  };

  const licenseFeaturesText =
    licenseInfo?.entitlements && licenseInfo.entitlements.length > 0
      ? licenseInfo.entitlements
          .map((e) => e.name || e.feature || e.code)
          .filter(Boolean)
          .join(", ")
      : licenseInfo?.isLicensed
        ? "All Optimization Engines"
        : "Activation required";

  const licenseExpirationText = licenseInfo?.expiresAtUtc
    ? `${new Date(licenseInfo.expiresAtUtc).toLocaleDateString()}${typeof licenseInfo.daysRemaining === "number" ? ` (${licenseInfo.daysRemaining}d left)` : ""}`
    : licenseInfo?.isLicensed
      ? "Active / Perpetual"
      : "Not activated";

  return (
    <>
      <PageHeader title="Settings" subtitle="Make it yours. Keep it safe. Stay in control." />
      {settingsFeedback && (
        <p
          role="status"
          className={settingsFeedback.kind === "err" ? "inline-error" : "muted"}
          style={{ marginBottom: 12 }}
        >
          {settingsFeedback.text}
        </p>
      )}
      <Card title="Appearance" icon={<SettingsIcon size={18} />}>
        <div className="two-columns">
          <Choice
            label="Themes"
            value={theme}
            options={["Charcoal", "Light"]}
            onChange={(value) => {
              if (desktop.isDesktop) {
                void saveBackendPatch("Themes", { uiTheme: value });
              } else {
                update((s) => ({ ...s, settings: { ...s.settings, themeLight: value === "Light" } }));
              }
            }}
          />
          <Choice
            label="Customize Theme"
            value={accent}
            options={["Mint", "Neutral", "Sage"]}
            onChange={(value) => {
              if (desktop.isDesktop) {
                void saveBackendPatch("Customize Theme", { uiAccent: value });
              } else {
                update((s) => ({
                  ...s,
                  settings: {
                    ...s.settings,
                    accentNeutral: value === "Neutral",
                    accentSage: value === "Sage",
                  },
                }));
              }
            }}
          />
        </div>
        {groups["Appearance"]?.map((n) => (
          <div className="setting-row" key={n}>
            <div>
              <b>{n}</b>
              <p>Subtle interface transitions. Reduced-motion preferences are respected.</p>
            </div>
            <Toggle
              label={n}
              checked={!!state.settings[n]}
              disabled={isBusy(n)}
              onChange={() => void toggle(n)}
            />
          </div>
        ))}
      </Card>
      <Card
        title="License Details"
        icon={<ShieldCheck size={18} />}
        extra={
          <span className="label-pill active-pill">
            {desktop.isDesktop
              ? licenseInfo?.status || (licenseError ? "Unavailable" : "Checking…")
              : "Demo · Active"}
          </span>
        }
      >
        <dl className="license-grid">
          {(desktop.isDesktop
            ? [
                ["License Type", licenseInfo?.planName || (licenseInfo?.isLicensed ? "PRO License" : "Unactivated")],
                ["Product Name", "ERROR OPTIMIZER V4"],
                ["License Status", licenseInfo?.status || (licenseError ? "Unavailable" : "Checking…")],
                ["License ID", licenseInfo?.supportId || licenseInfo?.maskedLicenseKey || "Not available"],
                ["Expiration", licenseExpirationText],
                ["Available Features", licenseFeaturesText],
              ]
            : [
                ["License Type", "Demo License"],
                ["Product Name", "ERROR OPTIMIZER V4"],
                ["License Status", "Demo / Active"],
                ["License ID", "DEMO-EO-V4-001"],
                ["Expiration", "No expiration for frontend demo"],
                ["Available Features", "Frontend Demo Features"],
              ]
          ).map(([k, v]) => (
            <div key={k}>
              <dt>{k}</dt>
              <dd className={k === "License ID" ? "mono" : ""}>{v}</dd>
            </div>
          ))}
        </dl>
        <div className="license-footer">
          <p className="muted">
            {desktop.isDesktop
              ? licenseError ||
                licenseInfo?.failureReason ||
                "Connected to Windows license and update service."
              : "These are demo details, not an activated commercial license. No activation is required."}
          </p>
          <div className="button-row">
            {desktop.isDesktop ? (
              <button
                type="button"
                disabled={isBusy("update:check")}
                onClick={() => void handleCheckForUpdates()}
              >
                {isBusy("update:check") ? "Checking…" : "Check for Updates"}
              </button>
            ) : (
              <RunButton
                op={{
                  ...metricOperation("license-update-check", "Check for Updates", "Low", "License"),
                  success: "Demo update check completed. No update service is connected.",
                }}
                label="Check for Updates"
                showResult
              />
            )}
          </div>
          {updateResult && (
            <p className={updateResult.kind === "err" ? "inline-error" : "muted"} role="status">
              {updateResult.text}
            </p>
          )}
        </div>
      </Card>
      {["Startup", "Safety & Recovery"].map((group) => (
        <Card
          key={group}
          title={group}
          icon={group === "Startup" ? <Zap size={18} /> : <ShieldCheck size={18} />}
        >
          {groups[group]?.map((n) => (
            <div className="setting-row" key={n}>
              <div>
                <b>{n}</b>
                <p>{describeSetting(n)}</p>
              </div>
              <Toggle
                label={n}
                checked={
                  n === "Auto Optimization"
                    ? desktop.isDesktop
                      ? desktop.autoState.enabled
                      : state.auto.enabled
                    : !!state.settings[n]
                }
                disabled={n.startsWith("Confirm") || isBusy(n)}
                onChange={() => void toggle(n)}
              />
            </div>
          ))}
          {group === "Safety & Recovery" && (
            <div className="setting-row">
              <span>Restore & Recovery</span>
              {desktop.isDesktop ? (
                <button
                  type="button"
                  disabled={isBusy("settings:reset-defaults")}
                  onClick={() => void handleRestoreDefaults()}
                >
                  {isBusy("settings:reset-defaults") ? "Restoring…" : "Restore defaults"}
                </button>
              ) : (
                <RunButton
                  op={metricOperation(
                    "recover-defaults",
                    "Restore demo startup defaults",
                    "Medium",
                    "Recovery",
                  )}
                  label="Restore defaults"
                  done={() =>
                    update((s) => ({
                      ...s,
                      startup: {
                        Discord: true,
                        Spotify: true,
                        "Microsoft OneDrive": true,
                        Steam: false,
                        "Windows Security": true,
                        "Realtek Audio Service": true,
                      },
                    }))
                  }
                />
              )}
            </div>
          )}
        </Card>
      ))}
      <Card title="About ERROR OPTIMIZER V4" icon={<Info size={18} />}>
        <div className="setting-row">
          <div>
            <b>ERROR OPTIMIZER V4</b>
            <p>
              {desktop.isDesktop
                ? `Version 4.2.0 · ${
                    desktop.connection.serviceConnected
                      ? "Windows service connected"
                      : desktop.connection.hostConnected
                        ? "In-process engine active"
                        : "Backend disconnected"
                  }`
                : "Version 4.0.0 · Professional frontend demo"}
            </p>
          </div>
          <span className="label-pill">
            {desktop.isDesktop
              ? desktop.connection.hostConnected || desktop.connection.serviceConnected
                ? "Stable · Connected"
                : "Disconnected"
              : "Stable"}
          </span>
        </div>
        <p className="muted">
          {desktop.isDesktop
            ? "Connected to the Windows optimization host, SafetyKernel, and transactional backup engine."
            : "A thoughtfully designed system optimization workspace. All telemetry, operations, licenses, and inventories are simulated. No real Windows or emulator integration is enabled."}
        </p>
      </Card>
    </>
  );
}
