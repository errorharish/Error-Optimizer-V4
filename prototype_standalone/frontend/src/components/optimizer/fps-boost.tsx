import { useCallback, useEffect, useState } from "react";
import { Gauge } from "lucide-react";
import { Card, Choice } from "./shared";
import { useDemo, RunButton } from "./engine";
import { emulators, connectedEmulator } from "@/lib/demo";
import { sendHostRequest } from "@/lib/eo/hostRpc";

interface FpsTargetStatus {
  emulatorName?: string;
  isInstalled?: boolean;
  isRunning?: boolean;
  isApplied?: boolean;
  installDir?: string;
  availabilityMessage?: string;
}

export function FpsBoost({
  liveConnected = false,
  liveEmulatorName = "",
  detectedEmulators = [],
}: {
  liveConnected?: boolean;
  liveEmulatorName?: string;
  liveInstanceId?: string;
  liveDeviceSerial?: string;
  liveEmulatorKind?: string;
  detectedEmulators?: string[];
} = {}) {
  const { state, jobs, dismiss, desktop } = useDemo();
  const [picked, setPicked] = useState("");
  const [inspectTargets, setInspectTargets] = useState<FpsTargetStatus[]>([]);
  const [scriptAvailable, setScriptAvailable] = useState<boolean | null>(null);

  const loadInspect = useCallback(async () => {
    if (!desktop.isDesktop) return;
    try {
      const res = await sendHostRequest<{
        targets?: FpsTargetStatus[];
        scriptAvailable?: boolean;
      }>("emulator-debloater:ff-boost-inspect", undefined, 15000);
      if (Array.isArray(res?.targets)) setInspectTargets(res.targets);
      if (typeof res?.scriptAvailable === "boolean") setScriptAvailable(res.scriptAvailable);
    } catch {
      // Keep non-blocking; Optimize will still report backend error if clicked
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    let cancelled = false;
    sendHostRequest<{
      targets?: FpsTargetStatus[];
      scriptAvailable?: boolean;
    }>("emulator-debloater:ff-boost-inspect", undefined, 15000)
      .then((res) => {
        if (cancelled) return;
        if (Array.isArray(res?.targets)) setInspectTargets(res.targets);
        if (typeof res?.scriptAvailable === "boolean") setScriptAvailable(res.scriptAvailable);
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [desktop.isDesktop]);

  const job = jobs["fps-boost"];
  const busy = job?.status === "running";
  const inspectNames =
    inspectTargets.length > 0
      ? inspectTargets.map((t) => t.emulatorName || "").filter(Boolean)
      : ["MSI App Player 5", "BlueStacks 5"];
  const supportedNames = desktop.isDesktop
    ? Array.from(new Set([...detectedEmulators.filter(Boolean), ...inspectNames]))
    : emulators;
  const installedTarget = inspectTargets.find((t) => t.isInstalled)?.emulatorName ?? "";
  // A running job keeps its own target, so it is still shown after leaving the page.
  const target = busy
    ? (job.targets?.[0] ?? "")
    : picked || (desktop.isDesktop ? liveEmulatorName || installedTarget : "");
  const targetInfo = inspectTargets.find((t) => {
    const en = (t.emulatorName || "").toLowerCase();
    const tg = target.toLowerCase();
    return en === tg || (tg && en && (tg.includes(en) || en.includes(tg)));
  });
  const available = desktop.isDesktop
    ? targetInfo
      ? Boolean(targetInfo.isInstalled) && scriptAvailable !== false
      : liveConnected && (!!target ? !liveEmulatorName || target === liveEmulatorName : false)
    : !!target && connectedEmulator(state) === target;
  const status = !target
    ? "Waiting for selection"
    : desktop.isDesktop && targetInfo
      ? targetInfo.isApplied
        ? "Applied · Verified"
        : targetInfo.isInstalled
          ? scriptAvailable === false
            ? "Script unavailable"
            : targetInfo.isRunning
              ? "Installed · Running (will close on apply)"
              : "Installed · Ready"
          : "Not installed"
      : available
        ? desktop.isDesktop ? "Connected" : "Connected · simulated"
        : desktop.isDesktop ? "Not connected" : "Not connected · simulated";
  return (
    <Card
      title="Free Fire FPS Boost"
      icon={<Gauge size={18} />}
      className="fps-card"
      extra={
        <span className="label-pill">
          {desktop.isDesktop ? "Windows install target" : "Demo emulator states"}
        </span>
      }
    >
      <p className="operation-description">
        {desktop.isDesktop
          ? "Apply verified frame-pacing optimization to MSI App Player 5 or BlueStacks 5 with automatic backup."
          : "Improve simulated frame pacing for a smoother gaming experience."}
      </p>
      <div className="fps-grid">
        <Choice
          label="Target emulator"
          value={target}
          options={supportedNames}
          placeholder="Select an emulator"
          disabled={busy}
          onChange={(value) => {
            setPicked(value);
            dismiss("fps-boost");
          }}
        />
        <div className="fps-target" data-testid="fps-target">
          <b>{target || "No emulator selected"}</b>
          <span className={available ? "green" : "muted"}>
            <i aria-hidden="true" />
            {status}
          </span>
        </div>
        <RunButton
          op={{
            id: "fps-boost",
            name: "Free Fire FPS Boost",
            description: desktop.isDesktop
              ? `Apply Free Fire FPS Boost to ${target}.`
              : `Improve simulated frame pacing in ${target}.`,
            risk: "High",
            group: "Emulator",
            targets: target ? [target] : [],
            eligible: !desktop.isDesktop || available,
            ineligibleReason:
              targetInfo?.availabilityMessage ||
              `Install ${target || "MSI App Player 5 or BlueStacks 5"} before running Free Fire FPS Boost.`,
            confirmLabel: "Apply FPS Boost",
            warning:
              "Applies frame-pacing optimization to the emulator installation directory with automatic backup of version.dll.",
            success: desktop.isDesktop
              ? `${target} FPS Boost applied and verified.`
              : `${target} optimized (simulated).`,
            details: [
              ["Target emulator", target || "Not selected"],
              ["Status", status],
              ...(targetInfo?.installDir ? [["Install path", targetInfo.installDir] as [string, string]] : []),
            ],
          }}
          {...(desktop.isDesktop
            ? {
                payload: {
                  targetName: target,
                  confirmed: true,
                  ...(targetInfo?.installDir ? { expectedInstallDir: targetInfo.installDir } : {}),
                },
                onResult: () => {
                  void loadInspect();
                },
              }
            : {})}
          label="Optimize"
          optimization
          disabled={!target}
          showResult
        />
      </div>
      {!!target && !available && !busy && (
        <p className="fps-note warning">
          {desktop.isDesktop
            ? targetInfo?.availabilityMessage ||
              `${target} was not detected on this PC.`
            : `To connect ${target}, choose it in Device console above, then press Connect Default.`}
        </p>
      )}
    </Card>
  );
}
