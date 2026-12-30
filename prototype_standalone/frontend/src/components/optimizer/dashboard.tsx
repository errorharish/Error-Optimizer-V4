import { useRef, useState } from "react";
import { Link } from "@tanstack/react-router";
import {
  ArrowUpRight,
  Cpu,
  Zap,
  Thermometer,
  Monitor,
  ShieldCheck,
  Clock3,
  Play,
  Pause,
  SlidersHorizontal,
  RotateCw,
  HardDrive,
  MemoryStick,
  Check,
} from "lucide-react";
import { useDemo, RunButton, useTelemetry } from "./engine";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import {
  Card,
  PageHeader,
  Toggle,
  MiniChart,
  MetricCard,
  HealthScanButton,
  metricOperation,
  timeLabel,
} from "./shared";
import { AutoCountdown } from "./precision";
import { ScoreRing } from "./score";
import { AutoConfigDialog } from "./auto-config";
function formatUptime(seconds: number | null): string {
  if (seconds === null || !Number.isFinite(seconds) || seconds < 0) return "Unavailable";
  const mins = Math.floor(seconds / 60);
  const days = Math.floor(mins / 1440);
  const hours = Math.floor((mins % 1440) / 60);
  const remMins = mins % 60;
  if (days > 0) return `${days} day${days === 1 ? "" : "s"}, ${hours} hour${hours === 1 ? "" : "s"}`;
  if (hours > 0) return `${hours} hour${hours === 1 ? "" : "s"}, ${remMins} minute${remMins === 1 ? "" : "s"}`;
  return `${remMins} minute${remMins === 1 ? "" : "s"}`;
}

export function Dashboard() {
  const { state, update, desktop, jobs } = useDemo();
  const { telemetry, ramTotalGb, uptimeSeconds, available } = useTelemetry();
  const [config, setConfig] = useState(false);
  const [autoBusy, setAutoBusy] = useState(false);
  const [temp, setTemp] = useState("CPU");
  const opener = useRef<HTMLButtonElement | null>(null);
  const openConfig = (button: HTMLButtonElement) => {
    opener.current = button;
    setConfig(true);
  };
  const autoEnabled = desktop.isDesktop ? desktop.autoState.enabled : state.auto.enabled;
  const autoPaused = desktop.isDesktop ? desktop.autoState.paused : state.auto.paused;
  const autoTasks = desktop.isDesktop ? desktop.autoState.tasks : state.auto.tasks;
  const autoLast = desktop.isDesktop ? (desktop.autoState.lastRunUtc ?? "") : state.auto.last;
  const autoDoneCount = desktop.isDesktop
    ? desktop.autoState.doneCount
    : state.activity.filter((a) => a.name === "Auto Optimization" && a.status === "Completed").length;
  const autoFailedCount = desktop.isDesktop
    ? desktop.autoState.failedCount
    : state.activity.filter((a) => a.name === "Auto Optimization" && a.status === "Failed").length;
  const autoRunning = jobs["auto-run"]?.status === "running" || (desktop.isDesktop && desktop.autoState.isRunning);
  const hwStr = (k: string, fallback: string) => {
    if (!desktop.isDesktop) return fallback;
    const v = desktop.hardware?.[k];
    return typeof v === "string" && v.trim() ? v : "Unavailable";
  };
  const hwNum = (k: string): number | null => {
    if (!desktop.isDesktop) return null;
    const v = desktop.hardware?.[k];
    return typeof v === "number" && Number.isFinite(v) ? v : null;
  };
  const displayScore = desktop.isDesktop ? desktop.health.score : state.score;
  const memTotalGb =
    ramTotalGb ?? hwNum("ramUsableGb") ?? hwNum("ramInstalledGb") ?? (desktop.isDesktop ? null : 32);
  const temperature =
    temp === "CPU"
      ? telemetry.cpuTemperature
      : temp === "GPU"
        ? telemetry.gpuTemperature
        : telemetry.storageTemperature;
  const tempAvailable =
    temp === "CPU"
      ? available.cpuTemperature
      : temp === "GPU"
        ? available.gpuTemperature
        : available.storageTemperature;
  const hasTempHistory = temperature.history.length > 0 && (!desktop.isDesktop || tempAvailable);
  const temperatureMin = hasTempHistory ? Math.min(...temperature.history) : null;
  const temperatureMax = hasTempHistory ? Math.max(...temperature.history) : null;
  const temperatureAverage = hasTempHistory
    ? temperature.history.reduce((total, value) => total + value, 0) / temperature.history.length
    : null;
  return (
    <>
      <PageHeader
        title="Dashboard"
        subtitle="A clearer view of your system. A smarter way to optimize."
        children={
          <>
            <span className="updated">
              <span className="status-dot" />
              System up to date
            </span>
            <HealthScanButton label="Scan system" />
          </>
        }
      />
      <div className="welcome-strip">
        <div>
          <span className="status-dot" />
          <b>Your system is in good shape</b>
          <span>Everything you need for a smoother experience, in one place.</span>
        </div>
        <span className="welcome-tag">
          <ShieldCheck size={14} />
          Safety protected
        </span>
      </div>
      <div className="dashboard-top">
        <Card
          title="Performance score"
          icon={<ActivityIcon />}
          extra={<span className="label-pill">System health</span>}
          className="performance-card"
        >
          <div className="score-layout">
            <ScoreRing />
            <div className="score-copy">
              <span className="green">
                <ArrowUpRight size={15} />{" "}
                {desktop.isDesktop
                  ? desktop.health.score !== null
                    ? `${desktop.health.score}/100`
                    : "Measuring…"
                  : "+8 points"}
              </span>
              <h3>
                {desktop.isDesktop
                  ? desktop.health.score !== null && desktop.health.score < 75
                    ? "Attention needed.\nTune for stability."
                    : "Running better.\nFeeling faster."
                  : (
                    <>
                      Running better.
                      <br />
                      Feeling faster.
                    </>
                  )}
              </h3>
              <p>
                {desktop.isDesktop
                  ? desktop.health.summary || "Live Windows health telemetry active."
                  : (
                    <>
                      Your system is well optimized.
                      <br />A little maintenance goes a long way.
                    </>
                  )}
              </p>
            </div>
          </div>
          <div className="score-footer">
            <span>
              <span className="status-dot" />{" "}
              {desktop.isDesktop
                ? desktop.health.summary || "Backend health monitor active"
                : "No critical issues detected"}
            </span>
            <Link to="/telemetry">
              View health report
              <ArrowUpRight size={14} />
            </Link>
          </div>
        </Card>
        <Card
          title="Auto Optimization"
          icon={<Zap size={18} />}
          extra={
            <Toggle
              label="Enable Auto Optimization"
              checked={autoEnabled}
              disabled={autoBusy}
              onChange={() => {
                if (desktop.isDesktop) {
                  if (autoBusy) return;
                  const nextEnabled = !desktop.autoState.enabled;
                  setAutoBusy(true);
                  void sendHostRequest<Record<string, unknown>>("auto:save-config", {
                    enabled: nextEnabled,
                    paused: false,
                    intervalMin: desktop.autoState.intervalMin,
                    tasks: desktop.autoState.tasks,
                    autoBackup: desktop.autoState.autoBackup,
                  })
                    .then((snap) => {
                      if (snap && typeof snap === "object") {
                        desktop.applyAutoSnapshot(snap);
                      } else {
                        void desktop.refreshAutoState();
                      }
                    })
                    .catch(() => void desktop.refreshAutoState())
                    .finally(() => setAutoBusy(false));
                  return;
                }
                update((s) => ({
                  ...s,
                  auto: { ...s.auto, enabled: !s.auto.enabled, paused: false },
                }));
              }}
            />
          }
          className="auto-card"
        >
          <div className="auto-status-line">
            <span className="label-pill">
              {autoRunning
                ? "Running maintenance"
                : autoEnabled
                  ? autoPaused
                    ? "Paused"
                    : "Automation enabled"
                  : "Ready when you are"}
            </span>
          </div>
          <AutoCountdown />
          <div className="auto-specs">
            <div>
              <span>Selected tasks</span>
              <b>{autoTasks.length} safe optimizations</b>
            </div>
            <div>
              <span>Last run</span>
              <b>{autoLast ? timeLabel(autoLast) : "No runs yet"}</b>
            </div>
            <div>
              <span>Results</span>
              <b>
                {autoDoneCount} done · {autoFailedCount} failed
              </b>
            </div>
          </div>
          <div className="auto-actions">
            <button onClick={(e) => openConfig(e.currentTarget)}>
              <SlidersHorizontal size={14} />
              Configure
            </button>
            <button
              disabled={!autoEnabled}
              onClick={() => {
                if (desktop.isDesktop) {
                  void sendHostRequest("auto:pause", { paused: !desktop.autoState.paused }).then(() =>
                    desktop.refreshAutoState(),
                  );
                  return;
                }
                update((s) => ({ ...s, auto: { ...s.auto, paused: !s.auto.paused } }));
              }}
            >
              {autoPaused ? <Play size={14} /> : <Pause size={14} />}{" "}
              {autoPaused ? "Resume" : "Pause"}
            </button>
            <RunButton
              op={metricOperation("auto-run", "Auto Optimization")}
              label="Run now"
              optimization
              done={() => {
                if (desktop.isDesktop) return;
                update((s) => ({
                  ...s,
                  score: Math.min(99, s.score + 1),
                  auto: { ...s.auto, last: new Date().toISOString() },
                }));
              }}
            />
          </div>
          <AutoConfigDialog
            open={config}
            onOpenChange={setConfig}
            returnFocus={() => opener.current?.focus()}
          />
        </Card>
      </div>
      <div className="metric-grid">
        {[
          {
            name: "CPU utilization",
            value: desktop.isDesktop && !available.cpu ? "—" : telemetry.cpu.value.toFixed(0),
            unit: desktop.isDesktop && !available.cpu ? "" : "%",
            sub: hwStr("cpuName", "Intel Core i7-13700K"),
            icon: Cpu,
            trend:
              desktop.isDesktop && !available.cpu
                ? "Awaiting telemetry"
                : telemetry.cpu.value >= 80
                  ? "High load"
                  : telemetry.cpu.value >= 50
                    ? "Moderate load"
                    : "Normal load",
            series: telemetry.cpu.history,
            max: 100,
          },
          {
            name: "Memory usage",
            value: desktop.isDesktop && !available.memory ? "—" : telemetry.memory.value.toFixed(1),
            unit: desktop.isDesktop && !available.memory ? "" : " GB",
            sub:
              desktop.isDesktop && memTotalGb !== null
                ? `of ${memTotalGb.toFixed(1)} GB available`
                : hwStr("ramSpec", "of 32 GB available"),
            icon: MemoryStick,
            trend:
              desktop.isDesktop && (!available.memory || !memTotalGb)
                ? "Awaiting telemetry"
                : `${Math.round((telemetry.memory.value / (memTotalGb ?? 32)) * 100)}% in use`,
            series: telemetry.memory.history,
            max: memTotalGb ?? 32,
          },
          {
            name: "GPU utilization",
            value: desktop.isDesktop && !available.gpu ? "—" : telemetry.gpu.value.toFixed(0),
            unit: desktop.isDesktop && !available.gpu ? "" : "%",
            sub: hwStr("gpuName", "NVIDIA GeForce RTX 4070"),
            icon: Monitor,
            trend:
              desktop.isDesktop && !available.gpu
                ? "Sensor unavailable"
                : telemetry.gpu.value >= 80
                  ? "Heavy load"
                  : telemetry.gpu.value >= 30
                    ? "Active load"
                    : "Low activity",
            series: telemetry.gpu.history,
            max: 100,
          },
          {
            name: "Storage activity",
            value: desktop.isDesktop && !available.storage ? "—" : telemetry.storage.value.toFixed(0),
            unit: desktop.isDesktop && !available.storage ? "" : "%",
            sub: desktop.isDesktop ? hwStr("storageModel", "Primary storage") : "Simulated read/write activity",
            icon: HardDrive,
            trend:
              desktop.isDesktop && !available.storage
                ? "Sensor unavailable"
                : telemetry.storage.value >= 75
                  ? "Busy I/O"
                  : telemetry.storage.value >= 35
                    ? "Moderate activity"
                    : "Healthy activity",
            series: telemetry.storage.history,
            max: 100,
          },
        ].map((m, i) => (
          <MetricCard
            key={m.name}
            name={m.name}
            icon={<m.icon size={17} />}
            value={m.value}
            unit={m.unit}
            series={m.series}
            max={m.max}
            chartUnit={m.unit === "%" ? "%" : ""}
            note={m.sub}
            status={m.trend}
            valueTestId={`dashboard-metric-value-${i}`}
            chartTestId={`dashboard-metric-chart-${i}`}
          />
        ))}
      </div>
      <div className="dashboard-bottom">
        <Card
          title="Temperature monitoring"
          icon={<Thermometer size={18} />}
          extra={<span className="label-pill">{desktop.isDesktop ? "Live Windows sensors" : "Simulated live data"}</span>}
        >
          <div className="temp-tabs" role="group" aria-label="Temperature sensor">
            {["CPU", "GPU", "Storage"].map((t) => (
              <button
                key={t}
                className={t === temp ? "selected" : ""}
                aria-pressed={t === temp}
                onClick={() => setTemp(t)}
              >
                {t}
              </button>
            ))}
          </div>
          <div className="temp-reading">
            <div>
              <b data-testid="dashboard-temperature-value">
                {desktop.isDesktop && (!tempAvailable || temperature.value <= 0) ? (
                  "N/A"
                ) : (
                  <>
                    {temperature.value.toFixed(0)}
                    <span>°C</span>
                  </>
                )}
              </b>
              <span className="temp-source">
                {temp} sensor ·{" "}
                {desktop.isDesktop
                  ? tempAvailable && temperature.value > 0
                    ? "live"
                    : "unavailable"
                  : "simulated"}
              </span>
            </div>
            <span className={desktop.isDesktop && (!tempAvailable || temperature.value <= 0) ? "muted" : "green"}>
              <span className="status-dot" />
              {desktop.isDesktop && (!tempAvailable || temperature.value <= 0)
                ? "Sensor unavailable"
                : temperature.value >= 85
                  ? "Elevated temperature"
                  : "Optimal temperature"}
            </span>
          </div>
          <MiniChart
            key={temp}
            values={hasTempHistory ? temperature.history : []}
            min={30}
            max={75}
            unit="°"
            tipUnit="°C"
            testId="dashboard-temperature-chart"
            label={`${temp} temperature ${desktop.isDesktop ? "live" : "simulated"} trend`}
          />
          <div className="chart-axis">
            <span>5 min ago</span>
            <span>4 min</span>
            <span>3 min</span>
            <span>2 min</span>
            <span>Now</span>
          </div>
          <div className="temp-footer">
            <span>
              Min <b>{temperatureMin !== null ? `${temperatureMin.toFixed(0)}°C` : "—"}</b>
            </span>
            <span>
              Average <b>{temperatureAverage !== null ? `${temperatureAverage.toFixed(0)}°C` : "—"}</b>
            </span>
            <span>
              Max <b>{temperatureMax !== null ? `${temperatureMax.toFixed(0)}°C` : "—"}</b>
            </span>
          </div>
        </Card>
        <Card
          title="System overview"
          icon={<Monitor size={18} />}
          extra={
            <Link className="text-button" to="/telemetry">
              View details
              <ArrowUpRight size={14} />
            </Link>
          }
        >
          <div className="device-summary">
            <div className="device-icon">
              <Monitor size={32} />
            </div>
            <div>
              <b>{hwStr("machineName", "DESKTOP-ERROR-V4")}</b>
              <p>
                {hwStr("osName", "Windows 11 Pro")} <span>•</span> {hwStr("osArchitecture", "64-bit")}
              </p>
            </div>
            <span className="label-pill">{desktop.isDesktop ? "Verified host" : "Demo device"}</span>
          </div>
          <dl className="system-details">
            <div>
              <dt>Processor</dt>
              <dd>{hwStr("cpuName", "Intel Core i7-13700K")}</dd>
            </div>
            <div>
              <dt>Graphics</dt>
              <dd>{hwStr("gpuName", "NVIDIA GeForce RTX 4070")}</dd>
            </div>
            <div>
              <dt>Memory</dt>
              <dd>{hwStr("ramSpec", "32 GB DDR5 · 5600 MHz")}</dd>
            </div>
            <div>
              <dt>Primary storage</dt>
              <dd>{hwStr("storageModel", "Samsung 980 PRO · 1 TB")}</dd>
            </div>
            <div>
              <dt>System uptime</dt>
              <dd>
                {desktop.isDesktop
                  ? formatUptime(uptimeSeconds ?? hwNum("uptimeSeconds"))
                  : "2 hours, 34 minutes"}
              </dd>
            </div>
            <div>
              <dt>Last health check</dt>
              <dd>
                <span
                  className="green"
                  data-testid="dashboard-health-score"
                  data-revision={state.health.revision}
                >
                  {desktop.isDesktop
                    ? displayScore !== null
                      ? `${displayScore}% health score · verified`
                      : "Pending system scan"
                    : `${state.health.overall}% health score · simulated`}
                </span>
              </dd>
            </div>
          </dl>
        </Card>
      </div>
    </>
  );
}
function ActivityIcon() {
  return <Cpu size={18} />;
}
