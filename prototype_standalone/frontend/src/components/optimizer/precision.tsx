import { useEffect, useState } from "react";
import { MemoryStick, ShieldCheck, Lock } from "lucide-react";
import { useDemo, RunButton } from "./engine";
import { Card, metricOperation, timeLabel } from "./shared";
import { ramThreshold, countdownParts, intervalLabel } from "@/lib/demo";
import { sendHostRequest } from "@/lib/eo/hostRpc";
export function AutoCountdown() {
  const { state, jobs, desktop } = useDemo();
  const [now, setNow] = useState(0);
  const enabled = desktop.isDesktop ? desktop.autoState.enabled : state.auto.enabled;
  const paused = desktop.isDesktop ? desktop.autoState.paused : state.auto.paused;
  const nextRun = desktop.isDesktop ? (desktop.autoState.nextRunUtc ?? "") : state.auto.next;
  const intervalSec = desktop.isDesktop ? Math.max(60, desktop.autoState.intervalMin * 60) : state.auto.interval;
  const engineRunning = jobs["auto-run"]?.status === "running" || (desktop.isDesktop && desktop.autoState.isRunning);
  useEffect(() => {
    setNow(Date.now());
    if (!enabled || paused) return;
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, [enabled, paused, nextRun]);
  const remaining = nextRun
    ? Math.max(0, Math.ceil((Date.parse(nextRun) - now) / 1000))
    : 0;
  const parts = countdownParts(remaining);
  return (
    <div className="auto-countdown">
      <div className="countdown-caption">
        <span>NEXT MAINTENANCE IN</span>
        <span>{nextRun ? `at ${timeLabel(nextRun)}` : "Not scheduled"}</span>
      </div>
      <div className="countdown-digits" aria-label="Next maintenance countdown">
        {parts.map((part, i) => (
          <div key={i}>
            <b>{String(part).padStart(2, "0")}</b>
            <small>{["DAYS", "HOURS", "MINUTES", "SECONDS"][i]}</small>
          </div>
        ))}
      </div>
      <div className="countdown-track">
        <span
          style={{
            width: `${nextRun ? Math.max(0, Math.min(100, 100 - (remaining / intervalSec) * 100)) : 0}%`,
          }}
        />
      </div>
      <div className="countdown-caption">
        <b>{intervalLabel(intervalSec)}</b>
        <span>
          {engineRunning
            ? desktop.isDesktop ? "Running maintenance" : "Running demo maintenance"
            : paused
              ? "Paused"
              : enabled
                ? desktop.isDesktop ? `Engine: ${desktop.autoState.status}` : "Engine: Waiting"
                : "Engine: Disabled"}
        </span>
      </div>
    </div>
  );
}
export function RamWorkspace() {
  const { state, update, desktop } = useDemo();
  const [details, setDetails] = useState(false);
  const [ramScan, setRamScan] = useState<Record<string, unknown> | null>(null);
  const [ramError, setRamError] = useState<string | null>(null);

  const applyRamScanResponse = (res: unknown) => {
    const item = Array.isArray(res)
      ? ((res[0] as Record<string, unknown> | undefined) ?? null)
      : res && typeof res === "object"
        ? (res as Record<string, unknown>)
        : null;
    setRamScan(item);
    setRamError(item ? null : "Windows RAM registry scan returned no entries.");
  };

  const loadRam = async () => {
    if (!desktop.isDesktop) return;
    try {
      const res = await sendHostRequest<unknown>("registry:ram-scan");
      applyRamScanResponse(res);
    } catch (err) {
      setRamError(err instanceof Error ? err.message : "Failed to read Windows RAM registry state.");
    }
  };

  useEffect(() => {
    void loadRam();
  }, [desktop.isDesktop, desktop.connection.phase]);

  const threshold = ramThreshold(32);
  const current = state.registry["SvcHostSplitThresholdInKB"] ?? "380000";
  const currentHex = `0x${Number(current).toString(16).padStart(8, "0").toUpperCase()}`;

  const num = (k: string) => (ramScan && typeof ramScan[k] === "number" ? (ramScan[k] as number) : undefined);
  const str = (k: string) => (ramScan && typeof ramScan[k] === "string" ? (ramScan[k] as string) : undefined);
  const bool = (k: string) => (ramScan && typeof ramScan[k] === "boolean" ? (ramScan[k] as boolean) : undefined);
  const ramId = str("id") ?? "svchost_split_threshold";
  const detGb = num("detectedInstalledRamGb");
  const usableGb = num("detectedUsableRamGb");
  const hwDetected = !desktop.isDesktop || (bool("hardwareDetectionAvailable") !== false && detGb != null && detGb > 0);
  const tierGb = desktop.isDesktop ? (num("recommendedRamTierGb") ?? 0) : 32;
  const recKb = desktop.isDesktop ? (num("recommendedSplitThresholdKb") ?? 0) : threshold.kb;
  const curKb = num("currentSplitThresholdKb");
  const svcCount = num("svchostCount");
  const svcMem = num("svchostMemoryMb");
  const isApplicable = desktop.isDesktop ? bool("isApplicable") !== false && hwDetected && tierGb > 0 && recKb > 0 : true;
  const rawStatus = str("status");
  const statusMessage = str("statusMessage");
  const readbackOk = !desktop.isDesktop || curKb != null;

  const displayRecHex = desktop.isDesktop
    ? recKb > 0
      ? `0x${recKb.toString(16).padStart(8, "0").toUpperCase()}`
      : "Unavailable"
    : threshold.hex;
  const displayCurHex = desktop.isDesktop
    ? curKb != null
      ? `0x${curKb.toString(16).padStart(8, "0").toUpperCase()}`
      : "Unavailable"
    : currentHex;
  const displayCurKb = desktop.isDesktop
    ? curKb != null
      ? `${curKb.toLocaleString("en-US")} KB`
      : ramError || statusMessage || "Unavailable"
    : `${Number(current).toLocaleString("en-US")} KB`;

  return (
    <div className="ram-workspace">
      <Card
        title="Target value"
        extra={<button onClick={() => setDetails(!details)}>Details</button>}
      >
        <b>Service Host split threshold</b>
        {details && (
          <p className="muted">
            {desktop.isDesktop
              ? "Registry path: HKLM\\SYSTEM\\CurrentControlSet\\Control · SvcHostSplitThresholdInKB. Recommended value is calculated from verified physical RAM."
              : "Demo path: HKLM\\SYSTEM\\CurrentControlSet\\Control · SvcHostSplitThresholdInKB. Recommended value is calculated from simulated physical RAM. No actual registry access."}
          </p>
        )}
      </Card>
      <div className="two-columns">
        <Card title="Installed Physical RAM Tier" icon={<MemoryStick size={17} />}>
          <p className="muted">
            {desktop.isDesktop
              ? "Locked to verified physical RAM capacity."
              : "Locked to the exact capacity of the simulated device."}
          </p>
          <div className="locked-field">
            <b>
              {desktop.isDesktop
                ? ramError
                  ? "Hardware detection failed"
                  : !ramScan
                    ? "Scanning…"
                    : hwDetected && tierGb > 0
                      ? `${tierGb} GB · ${isApplicable ? "ELIGIBLE" : "INELIGIBLE"}`
                      : "Unavailable · INELIGIBLE"
                : `${tierGb} GB · ELIGIBLE`}
            </b>
            <Lock size={14} aria-label="Locked to installed capacity" />
          </div>
          <div className="ram-tags">
            <span className="label-pill">
              {desktop.isDesktop
                ? detGb != null && detGb > 0
                  ? `DETECTED: ${detGb.toFixed(1)} GB${usableGb ? ` (${usableGb.toFixed(1)} GB usable)` : ""} · TIER: ${tierGb} GB`
                  : ramError
                    ? "HARDWARE PROBE FAILED"
                    : ramScan
                      ? "HARDWARE DETECTION UNAVAILABLE"
                      : "AWAITING RAM PROBE"
                : "DETECTED: 32 GB · SELECTED: 32 GB"}
            </span>
            <span className={isApplicable ? "green" : "muted"}>
              {desktop.isDesktop && !ramScan && !ramError
                ? "Scanning"
                : isApplicable
                  ? rawStatus === "AlreadyConfigured"
                    ? "Already Optimal"
                    : "Eligible"
                  : "Ineligible"}
            </span>
          </div>
          <div className="readback">
            <span className="eyebrow">TARGET CONFIGURATION</span>
            <dl className="system-details">
              <div>
                <dt>Detected Physical RAM</dt>
                <dd>
                  {desktop.isDesktop
                    ? detGb != null && detGb > 0
                      ? `${detGb.toFixed(1)} GB (${tierGb} GB tier)`
                      : "Unavailable"
                    : "32 GB (simulated)"}
                </dd>
              </div>
              <div>
                <dt>Hex Value</dt>
                <dd className="mono">{displayRecHex}</dd>
              </div>
              <div>
                <dt>Decimal KB</dt>
                <dd>{desktop.isDesktop && recKb <= 0 ? "Unavailable" : recKb.toLocaleString("en-US")}</dd>
              </div>
              <div>
                <dt>Formula</dt>
                <dd>{desktop.isDesktop && tierGb <= 0 ? "Unavailable" : `${tierGb} GB × 1024 × 1024`}</dd>
              </div>
            </dl>
          </div>
        </Card>
        <Card title="Current Registry State" icon={<ShieldCheck size={17} />}>
          <p className="muted">
            {desktop.isDesktop
              ? readbackOk
                ? statusMessage || "Verified Windows registry readback."
                : ramError || statusMessage || "Windows registry readback unavailable."
              : "Simulated Windows registry readback."}
          </p>
          <div className="readback">
            <span className="eyebrow">READBACK VALUE</span>
            <dl className="system-details">
              <div>
                <dt>Hex Value</dt>
                <dd className="mono">{displayCurHex}</dd>
              </div>
              <div>
                <dt>Decimal KB</dt>
                <dd data-testid="ram-current">{displayCurKb}</dd>
              </div>
            </dl>
          </div>
          <div className="ram-stats">
            <div>
              <span>SERVICE HOST INSTANCES</span>
              <b>{desktop.isDesktop ? (svcCount != null && svcCount > 0 ? String(svcCount) : "Unavailable") : "38"}</b>
            </div>
            <div>
              <span>MEMORY USAGE</span>
              <b>{desktop.isDesktop ? (svcMem != null && svcMem > 0 ? `${svcMem.toFixed(1)} MB` : "Unavailable") : "857.4 MB"}</b>
            </div>
          </div>
        </Card>
      </div>
      <div className="ram-actions panel">
        <RunButton
          op={metricOperation("ram-tier-apply", "Apply RAM split threshold", "Medium", "Registry")}
          payload={desktop.isDesktop ? { id: ramId, kb: recKb, ramGb: tierGb } : undefined}
          disabled={desktop.isDesktop && !isApplicable}
          label="Optimize RAM values"
          optimization
          done={() => {
            if (desktop.isDesktop) {
              void loadRam();
              return;
            }
            update((s) => ({
              ...s,
              registry: { ...s.registry, SvcHostSplitThresholdInKB: String(threshold.kb) },
            }));
          }}
        />
        <RunButton
          op={metricOperation("ram-tier-reset", "Restore RAM Default", "Medium", "Registry")}
          payload={desktop.isDesktop ? { id: ramId } : undefined}
          disabled={desktop.isDesktop && !ramScan}
          label="Restore RAM Default"
          done={() => {
            if (desktop.isDesktop) {
              void loadRam();
              return;
            }
            update((s) => ({
              ...s,
              registry: { ...s.registry, SvcHostSplitThresholdInKB: "380000" },
            }));
          }}
        />
        <RunButton
          op={metricOperation("ram-scan", "Refresh RAM hardware scan")}
          label="Refresh hardware scan"
          onResult={(res) => {
            if (desktop.isDesktop) applyRamScanResponse(res);
          }}
        />
        <RunButton
          op={metricOperation("ram-restart", "Schedule RAM restart", "Medium", "Registry")}
          payload={desktop.isDesktop ? { confirmed: true, delaySeconds: 60 } : undefined}
          label="Schedule restart"
        />
      </div>
    </div>
  );
}
