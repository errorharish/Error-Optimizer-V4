import { useCallback, useEffect, useState } from "react";
import { ChevronDown, CircleHelp, Plus } from "lucide-react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { Inventory } from "./shared";
import { RunButton, useDemo } from "./engine";
import { Dialog, DialogContent, DialogDescription, DialogTitle } from "@/components/ui/dialog";
import {
  activePlan,
  planList,
  planSettings,
  recommendedPlan,
  selectedProfile,
  systemPowerPlan,
  verificationSummary,
  type Operation,
  type PlanBase,
  type PowerPlan,
  type Risk,
} from "@/lib/demo";

type LivePowerSettingDto = {
  name?: string;
  currentAC?: number;
  currentDC?: number;
  unit?: string;
  supported?: boolean;
  applied?: boolean;
  verified?: boolean;
};

type LivePowerPlanDto = {
  guid?: string;
  name?: string;
  description?: string;
  isActive?: boolean;
  tag?: string;
  settings?: LivePowerSettingDto[];
};

type LivePowerDiscover = {
  activeGuid?: string;
  activeName?: string;
  plans?: LivePowerPlanDto[];
  hardware?: string;
  recommendedPlan?: string;
  recommendedGuid?: string;
  recommendationReason?: string;
  isOptimal?: boolean;
  autoGovernorRunning?: boolean;
  governorState?: string;
  lastActivationError?: string | null;
};

/** One job id per plan, so activating a plan never blocks another plan's button. */
const activateId = (key: string) => `activate-plan:${key}`;

const planOperation = (
  plan: { key: string; name: string; description: string },
  isDesktop: boolean,
  risk: Risk = "Medium",
): Operation => ({
  id: activateId(plan.key),
  name: `Activate ${plan.name}`,
  description: plan.description,
  risk,
  group: "Power",
  targets: [plan.name],
  confirmLabel: "Activate plan",
  warning: isDesktop
    ? `This switches the active Windows power scheme to ${plan.name}.`
    : "This switches the active demo plan. Your Windows power settings stay as they are.",
  success: isDesktop
    ? `${plan.name} activated and verified via Windows powercfg.`
    : `${plan.name} activated (simulated). Windows power settings unchanged.`,
});

const restoreBalancedOp = (isDesktop: boolean): Operation => ({
  id: "restore-balanced",
  name: "Restore Balanced",
  description: isDesktop
    ? "Restore the Windows Balanced power scheme."
    : "Switch the demo plan back to the Windows standard plan.",
  risk: "Low",
  group: "Power",
  targets: [systemPowerPlan],
  success: isDesktop
    ? "Windows Balanced power scheme restored and verified."
    : `${systemPowerPlan} is active again (simulated).`,
});

/** Creates a power plan (real Windows scheme in desktop mode; demo plan otherwise). */
function CreatePlanDialog({
  open,
  onOpenChange,
  onCreated,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onCreated?: () => void;
}) {
  const { state, update, desktop } = useDemo();
  const [name, setName] = useState("");
  const [base, setBase] = useState<PlanBase>("max");
  const draft = name.trim();
  const op: Operation = {
    id: "create-plan",
    name: "Create power plan",
    description: desktop.isDesktop
      ? `Create and activate Windows power plan "${draft || "your plan"}" based on ${
          base === "max" ? "maximum performance" : "battery efficiency"
        }.`
      : `Save "${draft || "your plan"}" as a demo plan based on ${
          base === "max" ? "maximum performance" : "battery efficiency"
        }.`,
    risk: "Low",
    group: "Power",
    targets: [draft],
    success: desktop.isDesktop
      ? `${draft} created and activated in Windows.`
      : `${draft} added to the demo plan list.`,
  };
  const close = () => {
    setName("");
    onOpenChange(false);
  };
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="config-modal">
        <div className="modal-header">
          <span className="module-icon">
            <Plus size={17} />
          </span>
          <div>
            <DialogTitle>Create power plan</DialogTitle>
            <DialogDescription>
              {desktop.isDesktop
                ? "Create and activate a custom Windows power scheme."
                : "Save a demo plan. Your Windows power settings are never touched."}
            </DialogDescription>
          </div>
        </div>
        <div className="modal-body">
          <fieldset>
            <legend>Plan name</legend>
            <input
              className="plan-name-field"
              aria-label="Plan name"
              placeholder={desktop.isDesktop ? "My custom power plan" : "My demo plan"}
              value={name}
              onChange={(event) => setName(event.target.value)}
            />
          </fieldset>
          <fieldset>
            <legend>Based on</legend>
            <div className="segmented" style={{ gridTemplateColumns: "repeat(2, 1fr)" }}>
              {(["battery", "max"] as const).map((option) => (
                <label key={option}>
                  <input
                    type="radio"
                    name="plan-base"
                    aria-label={option === "max" ? "Maximum performance" : "Battery efficiency"}
                    checked={base === option}
                    onChange={() => setBase(option)}
                  />
                  <span>{option === "max" ? "Maximum performance" : "Battery efficiency"}</span>
                </label>
              ))}
            </div>
            {!desktop.isDesktop && (
              <p className="muted">
                {planList(state).length} plans in the demo list. A name must be unique.
              </p>
            )}
          </fieldset>
        </div>
        <div className="modal-footer">
          <button type="button" onClick={close}>
            Cancel
          </button>
          <RunButton
            op={op}
            label="Create Plan"
            payload={{ name: draft, baseScheme: base === "max" ? "max" : "battery" }}
            done={() => {
              if (!desktop.isDesktop) {
                update((s) => ({
                  ...s,
                  customPlans: [...s.customPlans, { name: draft, base: base as "battery" | "max" }],
                }));
              } else {
                onCreated?.();
              }
              close();
            }}
          />
        </div>
      </DialogContent>
    </Dialog>
  );
}

export function PowerProfiles() {
  const { state, update, jobs, desktop } = useDemo();
  const [whyOpen, setWhyOpen] = useState(false);
  const [verificationOpen, setVerificationOpen] = useState(false);
  const [creating, setCreating] = useState(false);
  const [livePower, setLivePower] = useState<LivePowerDiscover | null>(null);

  const discoverPower = useCallback(async () => {
    if (!desktop.isDesktop) return;
    try {
      const res = await sendHostRequest<LivePowerDiscover>("power:discover");
      if (res && typeof res === "object") setLivePower(res);
    } catch {
      // Keep prior snapshot or unavailable fallback
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    void discoverPower();
  }, [desktop.isDesktop, discoverPower]);

  const demoPlans = planList(state);
  const livePlans: Array<{
    key: string;
    name: string;
    tag: string;
    description: string;
    base: PlanBase;
  }> = (livePower?.plans ?? []).map((p, idx) => ({
    key: String(p.guid || p.name || idx),
    name: String(p.name || p.guid || `Scheme ${idx + 1}`),
    tag: p.isActive ? "Active" : p.tag || "Windows Scheme",
    description:
      p.description || "Windows power scheme managed via powercfg readback verification.",
    base:
      (p.name || "").toLowerCase().includes("battery") ||
      (p.name || "").toLowerCase().includes("saver")
        ? "battery"
        : "max",
  }));

  const plans = desktop.isDesktop ? livePlans : demoPlans;
  const activeDemo = activePlan(state);
  const workload = selectedProfile(state);
  const recommendedName = desktop.isDesktop
    ? livePower?.recommendedPlan || "Unavailable"
    : recommendedPlan.name;
  const activeName = desktop.isDesktop
    ? livePower?.activeName || "Reading…"
    : activeDemo.name;
  const applied = desktop.isDesktop
    ? !!livePower?.isOptimal
    : activeDemo.key === recommendedPlan.key;
  const settings = planSettings(activeDemo.base);
  const busy = plans.some((plan) => jobs[activateId(plan.key)]?.status === "running");
  const setPower = (power: string) => update((s) => ({ ...s, power }));
  const governorLabel = desktop.isDesktop
    ? livePower?.autoGovernorRunning
      ? "Governor running"
      : "Governor stopped"
    : "Governor running";

  const createBatteryOp: Operation = desktop.isDesktop
    ? {
        id: "create-ai-battery",
        name: "AI battery efficiency",
        description: "Create or activate the Windows AI Battery Efficiency power scheme.",
        risk: "Low",
        group: "Power",
        targets: ["AI Battery Efficiency"],
        success: "AI Battery Efficiency scheme activated and verified.",
      }
    : planOperation(demoPlans.find((p) => p.key === "battery") ?? recommendedPlan, false, "Low");

  const createMaxOp: Operation = desktop.isDesktop
    ? {
        id: "create-ai-max",
        name: "AI max performance",
        description: "Create or activate the Windows AI Max Performance power scheme.",
        risk: "Low",
        group: "Power",
        targets: ["AI Max Performance"],
        success: "AI Max Performance scheme activated and verified.",
      }
    : planOperation(demoPlans.find((p) => p.key === "max") ?? recommendedPlan, false, "Low");

  return (
    <>
      <section className="panel">
        <div className="module-head">
          <div>
            <h2 className="accent-title">Power recommendation</h2>
            <div className="badge-row">
              <span
                className={`label-pill ${applied ? "active-pill" : ""}`}
                data-testid="reco-status"
              >
                {applied ? "Fully applied" : "Adjustment suggested"}
              </span>
              <span className="label-pill active-pill">Scheme active</span>
            </div>
          </div>
          <div className="module-actions">
            <button className="config-button" onClick={() => setCreating(true)}>
              <Plus size={14} aria-hidden="true" />
              Create plan
            </button>
            <RunButton
              op={restoreBalancedOp(desktop.isDesktop)}
              label="Restore Balanced"
              disabled={busy}
              done={() => {
                if (desktop.isDesktop) void discoverPower();
                else setPower(systemPowerPlan);
              }}
            />
          </div>
        </div>

        <dl className="power-facts">
          <div>
            <dt>Recommended plan</dt>
            <dd data-testid="recommended-plan">{recommendedName}</dd>
          </div>
          <div>
            <dt>Workload</dt>
            <dd data-testid="reco-workload">
              {desktop.isDesktop
                ? livePower?.hardware || workload?.name || "Windows System"
                : workload?.name ?? "Idle / Multitasking"}
            </dd>
          </div>
          <div>
            <dt>Active plan (readback)</dt>
            <dd data-testid="active-plan">{activeName}</dd>
          </div>
        </dl>

        <button
          className="expand-row"
          aria-expanded={whyOpen}
          onClick={() => setWhyOpen((open) => !open)}
        >
          <span>Why this plan</span>
          <span className="expand-value">
            {applied ? "Current plan already optimal" : `${recommendedName} fits this workload`}
            <ChevronDown size={14} aria-hidden="true" />
          </span>
        </button>
        {whyOpen && (
          <p className="expand-body">
            {desktop.isDesktop
              ? livePower?.recommendationReason ||
                `${recommendedName} is recommended based on live Windows hardware and workload telemetry.`
              : applied
                ? `The active demo plan already matches the recommendation for a ${
                    workload?.name.toLowerCase() ?? "idle"
                  } workload. No further change is suggested.`
                : `${recommendedName} is recommended for a ${
                    workload?.name.toLowerCase() ?? "idle"
                  } workload. Activate it from the plan list below to apply the simulated policy.`}
          </p>
        )}
      </section>

      <section className="panel">
        <div className="module-head">
          <div>
            <h2 className="accent-title">
              Power plans
              <CircleHelp size={14} aria-hidden="true" />
              <span className="label-pill">{governorLabel}</span>
            </h2>
            <p>
              {desktop.isDesktop
                ? "Live Windows power schemes verified via powercfg readback."
                : "Simulated Windows power schemes. Activating one never edits your PC."}
            </p>
          </div>
          <div className="module-actions">
            <RunButton
              op={createBatteryOp}
              label="AI battery efficiency"
              optimization
              disabled={busy}
              done={() => {
                if (desktop.isDesktop) void discoverPower();
                else setPower((demoPlans.find((p) => p.key === "battery") ?? recommendedPlan).name);
              }}
            />
            <RunButton
              op={createMaxOp}
              label="AI max performance"
              optimization
              disabled={busy}
              done={() => {
                if (desktop.isDesktop) void discoverPower();
                else setPower((demoPlans.find((p) => p.key === "max") ?? recommendedPlan).name);
              }}
            />
          </div>
        </div>

        <div className="plan-list">
          {plans.map((plan) => {
            const liveItem = desktop.isDesktop
              ? livePower?.plans?.find((lp) => String(lp.guid || lp.name) === plan.key)
              : null;
            const isActive = desktop.isDesktop
              ? !!(liveItem?.isActive || (livePower?.activeGuid && liveItem?.guid === livePower.activeGuid))
              : activeDemo.key === plan.key;
            return (
              <div className={`plan-row ${isActive ? "current" : ""}`} key={plan.key}>
                <div className="plan-id">
                  <div className="plan-title">
                    <b>{plan.name}</b>
                    <span className="label-pill">{plan.tag}</span>
                    {((desktop.isDesktop && livePower?.recommendedGuid === liveItem?.guid) ||
                      (!desktop.isDesktop && plan.key === recommendedPlan.key)) && (
                      <span className="label-pill">Recommended</span>
                    )}
                  </div>
                  <p>{plan.description}</p>
                </div>
                {isActive ? (
                  <span
                    className="label-pill active-pill scheme-active"
                    data-testid="scheme-active"
                  >
                    <span className="status-dot" aria-hidden="true" />
                    Scheme Active
                  </span>
                ) : (
                  <RunButton
                    op={planOperation(plan, desktop.isDesktop)}
                    label="Activate"
                    {...(desktop.isDesktop && liveItem?.guid ? { payload: { guid: liveItem.guid } } : {})}
                    disabled={busy}
                    done={() => {
                      if (desktop.isDesktop) void discoverPower();
                      else setPower(plan.name);
                    }}
                  />
                )}
              </div>
            );
          })}
        </div>

        <button
          className="expand-row"
          aria-expanded={verificationOpen}
          onClick={() => setVerificationOpen((open) => !open)}
        >
          <span>Setting verification</span>
          <span className="expand-value">
            {(() => {
              if (!desktop.isDesktop) return verificationSummary(settings);
              const activeLivePlan =
                livePower?.plans?.find((lp) => lp.isActive || lp.guid === livePower?.activeGuid) ??
                livePower?.plans?.[0];
              const liveSettings = activeLivePlan?.settings ?? [];
              if (!liveSettings.length) return "Awaiting Windows readback";
              const confirmed = liveSettings.filter((s) => s.verified !== false && s.supported !== false).length;
              return `${confirmed} confirmed / ${liveSettings.length} read back`;
            })()}
            <ChevronDown size={14} aria-hidden="true" />
          </span>
        </button>
        {verificationOpen && (
          <div className="expand-body">
            {(() => {
              const displaySettings = !desktop.isDesktop
                ? settings
                : (
                    livePower?.plans?.find((lp) => lp.isActive || lp.guid === livePower?.activeGuid) ??
                    livePower?.plans?.[0]
                  )?.settings?.map((s, idx) => ({
                    name: s.name || `Setting ${idx + 1}`,
                    value: `AC ${s.currentAC ?? 0}${s.unit ?? ""} / DC ${s.currentDC ?? 0}${s.unit ?? ""}`,
                    status:
                      s.supported === false
                        ? "Unsupported"
                        : s.verified
                          ? "Confirmed"
                          : s.applied
                            ? "Applied"
                            : "Unverified",
                  })) ?? [];
              return (
                <Inventory
                  headers={["Setting", "Value", "Status"]}
                  rowKeys={displaySettings.map((s) => s.name)}
                  rows={displaySettings.map((s) => [
                    s.name,
                    s.value,
                    <span
                      key={s.name}
                      className={`label-pill ${s.status === "Confirmed" ? "active-pill" : ""}`}
                    >
                      {s.status}
                    </span>,
                  ])}
                />
              );
            })()}
          </div>
        )}
      </section>

      <CreatePlanDialog
        open={creating}
        onOpenChange={setCreating}
        onCreated={() => void discoverPower()}
      />
    </>
  );
}
