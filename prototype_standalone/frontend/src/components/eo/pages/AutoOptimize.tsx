// AutoOptimizeView — settings workspace for the recurring maintenance engine.
import { toast } from "sonner";
import { useEffect, useMemo, useRef, useState, type ComponentType } from "react";
import { useNavigate } from "@tanstack/react-router";
import {
  AlertTriangle,
  ChevronDown,
  Cpu,
  Files,
  Globe,
  MemoryStick,
  Play,
  RefreshCw,
  RotateCcw,
  Save,
  Square,
  Trash2,
} from "lucide-react";
import {
  BackLink,
  Badge,
  Btn,
  Card,
  Check,
  Modal,
  PageHeader,
  SectionTitle,
  Toggle,
} from "../kit";
import { Segmented } from "../controls";
import { autoOptimize, useAutoOptimize, useNow, type HistoryEntry } from "../autoOptimizeStore";
import { AutoStatusBadge, clockTime, deriveAutoPhase, engineStatus, relTime } from "../AutoOptimizePanel";
import { isDesktopApp, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import {
  MAINT_CATEGORIES,
  MAINT_TASKS,
  PRESET_INTERVALS,
  STARTUP_DELAY_MIN,
  formatCountdown,
  formatInterval,
  validateCustomInterval,
  type AutoConfig,
  type AutoTaskScanInfo,
  type IntervalUnit,
  type MaintCategory,
} from "@/lib/eo/autoOptimize";
import { cn } from "@/lib/utils";

const CAT_ICON: Record<MaintCategory, ComponentType<{ className?: string }>> = {
  TEMP: Files,
  MEMORY: MemoryStick,
  BROWSER: Globe,
  RECYCLE: Trash2,
  SYSTEM: Cpu,
};
const PRESET_LABELS = PRESET_INTERVALS.map((m) => `${m} min`);

/** Fields saved atomically through Save & apply (including master enabled switch). */
const comparable = ({ paused: _p, ...rest }: AutoConfig) => JSON.stringify(rest);

/** Unsaved edits survive leaving the page (sidebar, Back) until saved or discarded. */
let pendingDraft: AutoConfig | null = null;

function formatBytesUi(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

export function AutoOptimizePage() {
  const s = useAutoOptimize();
  const connected = useIsBackendConnected();
  const now = useNow();
  const navigate = useNavigate();
  const [draft, setDraft] = useState<AutoConfig>(() => pendingDraft ?? s.config);
  const dirty = comparable(draft) !== comparable(s.config);
  const dirtyRef = useRef(dirty);
  dirtyRef.current = dirty;
  const draftRef = useRef(draft);
  draftRef.current = draft;
  // Adopt the stored configuration when it loads or changes elsewhere, unless you are editing.
  const loadedRef = useRef(s.loaded);
  useEffect(() => {
    const justLoaded = s.loaded && !loadedRef.current;
    loadedRef.current = s.loaded;
    if ((justLoaded && !pendingDraft) || !dirtyRef.current) setDraft(s.config);
  }, [s.config, s.loaded]);
  useEffect(() => {
    setDraft((d) => (d.enabled === s.config.enabled ? d : { ...d, enabled: s.config.enabled }));
  }, [s.config.enabled]);
  useEffect(() => {
    if (connected) autoOptimize.refresh();
  }, [connected]);
  useEffect(
    () => () => {
      if (dirtyRef.current) pendingDraft = draftRef.current;
    },
    [],
  );
  const [leaving, setLeaving] = useState(false);

  const presetIdx = PRESET_INTERVALS.indexOf(
    draft.intervalMin as (typeof PRESET_INTERVALS)[number],
  );
  const [custom, setCustom] = useState(presetIdx === -1);
  const [unit, setUnit] = useState<IntervalUnit>(
    presetIdx === -1 && draft.intervalMin % 60 === 0 ? "hours" : "minutes",
  );
  const [customText, setCustomText] = useState(
    String(
      presetIdx === -1 && draft.intervalMin % 60 === 0 ? draft.intervalMin / 60 : draft.intervalMin,
    ),
  );
  useEffect(() => {
    if (pendingDraft) return;
    const m = s.config.intervalMin;
    if (PRESET_INTERVALS.indexOf(m as (typeof PRESET_INTERVALS)[number]) === -1) {
      setCustom(true);
      if (m % 60 === 0) {
        setUnit("hours");
        setCustomText(String(m / 60));
      } else setCustomText(String(m));
    } else {
      setCustom(false);
    }
  }, [s.loaded, s.config.intervalMin]);
  const check = custom ? validateCustomInterval(customText, unit) : null;
  const intervalError = check && !check.ok ? check.error : null;
  const taskError = draft.enabled && !draft.tasks.length ? "Select at least one maintenance task before enabling." : null;
  const validationError = intervalError ?? taskError;

  const patch = (p: Partial<AutoConfig>) => setDraft((d) => ({ ...d, ...p }));
  const toggleTask = (id: string) =>
    patch({
      tasks: draft.tasks.includes(id) ? draft.tasks.filter((t) => t !== id) : [...draft.tasks, id],
    });
  const status = engineStatus(s);
  const phase = deriveAutoPhase(s, connected);

  const save = async (): Promise<boolean> => {
    if (validationError) {
      toast.error("Invalid configuration", { description: validationError });
      return false;
    }
    const targetCfg = { ...draft, enabled: s.config.enabled, paused: s.config.paused };
    const res = await autoOptimize.saveAndApply(targetCfg);
    if (!res.ok) {
      toast.error("Configuration failed", { description: res.error ?? "Backend rejected configuration." });
      return false;
    }
    pendingDraft = null;
    toast.success(targetCfg.enabled ? "Auto Optimize saved & activated" : "Auto Optimize configuration saved", {
      description: targetCfg.enabled
        ? `${targetCfg.tasks.length} tasks scheduled every ${targetCfg.intervalMin} min.`
        : "Scheduler is disabled.",
    });
    return true;
  };
  const discard = () => {
    pendingDraft = null;
    setDraft(s.config);
  };
  const goBack = () => {
    if (dirty) setLeaving(true);
    else navigate({ to: "/" });
  };

  const nextRun = s.run
    ? "Running…"
    : isDesktopApp() && !connected
      ? "Unavailable (disconnected)"
      : status === "Paused" && s.pausedRemaining !== null
        ? `Paused · ${formatCountdown(s.pausedRemaining)} left`
        : phase === "Enabled, waiting for next run" && s.nextAt && now
          ? `${clockTime(s.nextAt)} · in ${formatCountdown(s.nextAt - now)}`
          : status === "Suspended"
            ? "Paused until relaunch"
            : "Not scheduled";

  return (
    <div className="eo-ao space-y-3">
      <PageHeader
        back={<BackLink onClick={goBack} />}
        title="Auto Optimize"
        sub="Configure automatic scheduled maintenance and safety rules."
        actions={
          <div className="flex items-center gap-2">
            <Btn size="sm" variant="quiet" disabled={s.scanningTasks} onClick={() => autoOptimize.refresh()}>
              <RefreshCw aria-hidden="true" className={cn("h-3.5 w-3.5", s.scanningTasks && "animate-spin")} /> Refresh
            </Btn>
            {s.config.enabled && !s.config.paused && (
              <Btn size="sm" variant="quiet" disabled={s.applying} onClick={() => autoOptimize.pause()}>
                Pause
              </Btn>
            )}
            {s.config.enabled && s.config.paused && (
              <Btn size="sm" variant="quiet" disabled={s.applying} onClick={() => autoOptimize.resume()}>
                Resume
              </Btn>
            )}
            <Btn
              size="sm"
              variant="primary"
              disabled={!!s.run || !draft.tasks.length || (isDesktopApp() && !connected)}
              onClick={() => autoOptimize.runNow()}
            >
              <Play aria-hidden="true" className="h-3.5 w-3.5" /> Run now
            </Btn>
          </div>
        }
      />

      {/* Master switch · verified backend state · schedule facts */}
      <Card className="eo-hero eo-ao-hero">
        <div className="eo-ao-master">
          <Toggle
            on={s.config.enabled}
            label="Auto Optimize"
            disabledReason={
              isDesktopApp() && !connected
                ? "Connect BiosOptimizer.Service to change Auto Optimize."
                : s.applying
                  ? "Applying and verifying Auto Optimize configuration…"
                  : undefined
            }
            onChange={(on) => {
              const targetTasks = draft.tasks.length > 0 ? draft.tasks : s.config.tasks;
              if (on && targetTasks.length === 0) {
                toast.error("Select at least one maintenance task before enabling Auto Optimize.");
                return;
              }
              void autoOptimize.setEnabled(on, { ...s.config, tasks: targetTasks }).then((r) => {
                if (r.ok) {
                  setDraft((d) => ({ ...d, enabled: on, paused: false }));
                } else {
                  setDraft((d) => ({ ...d, enabled: s.config.enabled, paused: s.config.paused }));
                }
              });
            }}
          />
          <div className="min-w-0">
            <div className="flex flex-wrap items-center gap-2">
              <span className="text-[13px] font-semibold text-foreground">Auto Optimize</span>
              <AutoStatusBadge s={s} />
              <Badge
                tone={
                  phase === "Enabled and running" || phase === "Enabled, waiting for next run"
                    ? "success"
                    : phase === "Configuration failed" || phase === "Scheduler failed" || phase === "Provider disconnected"
                      ? "danger"
                      : phase === "Disabled"
                        ? "muted"
                        : "warning"
                }
              >
                {phase === "Provider disconnected"
                  ? "Service disconnected"
                  : phase === "Scheduler failed"
                    ? "Scheduler unavailable"
                    : phase === "Suspended until launch"
                      ? "Suspended by lifecycle policy"
                      : phase}
              </Badge>
            </div>
            <p className="truncate text-[11px] text-muted-foreground">
              {dirty
                ? "Unsaved schedule/task edits below — click Save & apply."
                : !s.config.tasks.length
                  ? "Select at least one task to enable."
                  : phase === "Enabled, waiting for next run" || phase === "Enabled and running"
                    ? `${s.config.tasks.length} of ${MAINT_TASKS.length} tasks · Owner: ${s.schedulerOwner}`
                    : s.lastError
                      ? s.lastError
                      : "Off — nothing runs automatically."}
            </p>
          </div>
          <dl className="eo-ao-facts">
            <div>
              <dt>Interval</dt>
              <dd>{formatInterval(s.config.intervalMin).replace("Every ", "")}</dd>
            </div>
            <div>
              <dt>Next run</dt>
              <dd>{nextRun}</dd>
            </div>
            <div>
              <dt>Last scheduled</dt>
              <dd title={s.lastScheduledRun?.kind === "run" ? `${s.lastScheduledRun.summary.status}` : undefined}>
                {s.lastScheduledRun?.kind === "run"
                  ? `${relTime(s.lastScheduledRun.at, now)} · ${s.lastScheduledRun.summary.status}`
                  : "Never"}
              </dd>
            </div>
            <div>
              <dt>Last manual</dt>
              <dd title={s.lastManualRun?.kind === "run" ? `${s.lastManualRun.summary.status}` : undefined}>
                {s.lastManualRun?.kind === "run"
                  ? `${relTime(s.lastManualRun.at, now)} · ${s.lastManualRun.summary.status}`
                  : "Never"}
              </dd>
            </div>
          </dl>
          {s.run && (
            <Btn variant="danger" onClick={autoOptimize.cancel}>
              <Square aria-hidden="true" className="h-3 w-3" /> Cancel
            </Btn>
          )}
        </div>

        {(phase === "Provider disconnected" || phase === "Configuration failed" || phase === "Scheduler failed") && (
          <div className="mt-2.5 flex items-center justify-between gap-3 rounded-md border border-destructive/40 bg-destructive/10 px-3 py-2 text-[11.5px] text-destructive">
            <div className="flex items-center gap-2">
              <AlertTriangle className="h-4 w-4 shrink-0" />
              <span>
                {phase === "Provider disconnected"
                  ? "Service disconnected — BiosOptimizer.Service pipe is unavailable. Live scheduling cannot be verified."
                  : (s.lastError ?? `${phase} — inspect BiosOptimizer.Service status.`)}
              </span>
            </div>
            <Btn size="sm" variant="quiet" onClick={() => autoOptimize.reconnect()}>
              <RefreshCw className="h-3.5 w-3.5" /> Reconnect / Retry
            </Btn>
          </div>
        )}

        {s.unavailableFeatures.length > 0 && (
          <div className="mt-2 rounded-md border border-warning/30 bg-warning/10 px-3 py-1.5 text-[11px] text-warning">
            Unavailable capabilities: {s.unavailableFeatures.join(" · ")}
          </div>
        )}

        {s.run && <RunStrip />}
      </Card>

      <div className="eo-ao-layout">
        {/* Maintenance tasks */}
        <Card>
          <SectionTitle
            title="MAINTENANCE TASKS"
            badge={
              <span className="text-[11px] font-medium text-subtle tabular-nums">
                {draft.tasks.length}/{MAINT_TASKS.length}
              </span>
            }
            right={
              <>
                <Btn
                  size="sm"
                  variant="quiet"
                  onClick={() =>
                    patch({ tasks: MAINT_TASKS.filter((t) => t.recommended).map((t) => t.id) })
                  }
                >
                  Recommended
                </Btn>
                <Btn
                  size="sm"
                  variant="quiet"
                  disabled={!draft.tasks.length}
                  disabledReason="No tasks selected"
                  onClick={() => patch({ tasks: [] })}
                >
                  Clear
                </Btn>
              </>
            }
          />
          <div className="eo-ao-groups">
            {MAINT_CATEGORIES.map((cat) => {
              const items = MAINT_TASKS.filter((t) => t.category === cat.key);
              const on = items.filter((t) => draft.tasks.includes(t.id)).length;
              const Icon = CAT_ICON[cat.key];
              return (
                <section key={cat.key} aria-labelledby={`eo-cat-${cat.key}`} className="eo-ao-group">
                  <div className="eo-ao-group-head">
                    <Icon aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-cyan" />
                    <h3
                      id={`eo-cat-${cat.key}`}
                      className="min-w-0 flex-1 truncate text-[11.5px] font-semibold text-foreground"
                    >
                      {cat.title}
                      {cat.key === "BROWSER" && (
                        <span className="ml-2 text-[10.5px] font-normal text-muted-foreground">
                          Cache only
                        </span>
                      )}
                    </h3>
                    <span className="text-[10.5px] text-subtle tabular-nums">
                      {on}/{items.length}
                    </span>
                    {items.length > 1 && (
                      <Check
                        label={`Select all ${cat.title}`}
                        on={on === items.length}
                        mixed={on > 0}
                        onChange={(v) =>
                          patch({
                            tasks: v
                              ? [...new Set([...draft.tasks, ...items.map((t) => t.id)])]
                              : draft.tasks.filter((id) => !items.some((t) => t.id === id)),
                          })
                        }
                      />
                    )}
                  </div>
                  <ul>
                    {items.map((t) => (
                      <TaskRow
                        key={t.id}
                        id={t.id}
                        on={draft.tasks.includes(t.id)}
                        onToggle={() => toggleTask(t.id)}
                        recycleAsk={t.id === "recycle-bin" && draft.recycleConfirm}
                        lowSkipped={t?.risk === "LOW" && (draft.safeOnly || draft.profile === "Light")}
                        scanInfo={s.taskScanInfo[t.id]}
                      />
                    ))}
                  </ul>
                </section>
              );
            })}
          </div>
        </Card>

        {/* Schedule · safety · save */}
        <div className="eo-ao-side">
          <Card>
            <SectionTitle title="SCHEDULE & SAFETY" />
            <Segmented
              label="Schedule interval"
              fill
              options={[...PRESET_LABELS, "Custom"]}
              value={custom ? "Custom" : (PRESET_LABELS[presetIdx] ?? "Custom")}
              onChange={(v) => {
                if (v === "Custom") {
                  setCustom(true);
                  const r = validateCustomInterval(customText, unit);
                  if (r.ok) patch({ intervalMin: r.minutes });
                  return;
                }
                setCustom(false);
                const m = PRESET_INTERVALS[PRESET_LABELS.indexOf(v)];
                if (m) patch({ intervalMin: m });
              }}
            />
            {custom && (
              <div className="eo-swap mt-2.5">
                <div className="flex items-center gap-2">
                  <label htmlFor="eo-custom-interval" className="text-[11.5px] font-semibold">
                    Every
                  </label>
                  <input
                    id="eo-custom-interval"
                    inputMode="numeric"
                    value={customText}
                    aria-invalid={!!intervalError}
                    aria-describedby="eo-custom-interval-hint"
                    onChange={(e) => {
                      setCustomText(e.target.value);
                      const r = validateCustomInterval(e.target.value, unit);
                      if (r.ok) patch({ intervalMin: r.minutes });
                    }}
                    className={cn(
                      "eo-input h-8 w-20 font-mono",
                      intervalError && "eo-input-invalid",
                    )}
                  />
                  <Segmented
                    label="Interval unit"
                    options={["minutes", "hours"]}
                    value={unit}
                    onChange={(v) => {
                      const u = v as IntervalUnit;
                      setUnit(u);
                      const r = validateCustomInterval(customText, u);
                      if (r.ok) patch({ intervalMin: r.minutes });
                    }}
                  />
                </div>
                <p
                  id="eo-custom-interval-hint"
                  role={intervalError ? "alert" : undefined}
                  className={cn(
                    "mt-1 text-[11px]",
                    intervalError ? "text-destructive" : "text-subtle",
                  )}
                >
                  {intervalError ?? "1 minute to 24 hours, whole minutes."}
                </p>
              </div>
            )}

            <div className="eo-ao-section">
              <span className="eo-ao-sub">Lifecycle</span>
              <ToggleRow
                title="Run on application launch"
                on={draft.runOnLaunch}
                onChange={(v) => patch({ runOnLaunch: v })}
              />
              <ToggleRow
                title="Continue in background after closing"
                on={draft.closeBehavior === "background"}
                onChange={(v) => patch({ closeBehavior: v ? "background" : "stop" })}
              />
              {draft.closeBehavior !== "background" && (
                <ToggleRow
                  title="Run once when the app closes"
                  on={draft.closeBehavior === "exit-run"}
                  onChange={(v) => patch({ closeBehavior: v ? "exit-run" : "stop" })}
                />
              )}
              <ToggleRow
                title="Run when Windows starts"
                on={draft.runOnWindowsStartup}
                onChange={(v) => patch({ runOnWindowsStartup: v })}
              />
              {draft.runOnWindowsStartup && (
                <ToggleRow
                  title={`Run ${STARTUP_DELAY_MIN} min after Windows starts`}
                  on={draft.startupPolicy === "after-delay"}
                  onChange={(v) => patch({ startupPolicy: v ? "after-delay" : "next-interval" })}
                />
              )}
            </div>

            <div className="eo-ao-section">
              <span className="eo-ao-sub">Safety & Policy</span>
              <ToggleRow
                title="Safe tasks only on scheduled runs"
                on={draft.safeOnly}
                onChange={(v) => patch({ safeOnly: v })}
              />
              <ToggleRow
                title="Skip temp files modified in last 24h"
                on={draft.skipRecentTemp}
                onChange={(v) => patch({ skipRecentTemp: v })}
              />
              <ToggleRow
                title="Ask before emptying Recycle Bin"
                on={draft.recycleConfirm}
                onChange={(v) => patch({ recycleConfirm: v })}
              />
              <div className="eo-ao-policy-row">
                <span className="text-[11.5px] font-medium text-muted-foreground">Profile</span>
                <Segmented
                  label="Automation profile"
                  options={["Light", "Balanced", "Thorough"]}
                  value={draft.profile}
                  onChange={(v) => patch({ profile: v as AutoConfig["profile"] })}
                />
              </div>
              <div className="eo-ao-policy-row">
                <span className="text-[11.5px] font-medium text-muted-foreground">If run active</span>
                <Segmented
                  label="Overlap policy"
                  options={["Skip", "Queue"]}
                  value={draft.overlap === "skip" ? "Skip" : "Queue"}
                  onChange={(v) => patch({ overlap: v === "Skip" ? "skip" : "queue" })}
                />
              </div>
            </div>

            <div className="eo-ao-foot" data-dirty={dirty || undefined}>
              <span className="min-w-0 truncate text-[11.5px] font-semibold" aria-live="polite">
                {s.applying ? (
                  <span className="text-cyan">Applying configuration…</span>
                ) : validationError ? (
                  <span className="text-destructive">{validationError}</span>
                ) : dirty ? (
                  <span className="text-cyan">Unsaved changes</span>
                ) : s.lastError ? (
                  <span className="text-destructive">{s.lastError}</span>
                ) : (
                  <span className="text-subtle">All changes saved & verified</span>
                )}
              </span>
              <div className="flex shrink-0 gap-2">
                {dirty && (
                  <Btn size="sm" variant="quiet" disabled={s.applying} onClick={discard}>
                    <RotateCcw aria-hidden="true" className="h-3 w-3" /> Discard
                  </Btn>
                )}
                <Btn
                  size="sm"
                  variant="primary"
                  disabled={!dirty || !!validationError || s.applying || (isDesktopApp() && !connected)}
                  disabledReason={
                    isDesktopApp() && !connected
                      ? "Provider disconnected"
                      : validationError ?? (s.applying ? "Applying configuration" : "No unsaved changes")
                  }
                  onClick={() => void save()}
                >
                  <Save aria-hidden="true" className="h-3 w-3" /> {s.applying ? "Applying…" : "Save & apply"}
                </Btn>
              </div>
            </div>
          </Card>
        </div>
      </div>

      <History entries={s.history} now={now} />

      <Modal
        open={s.pendingRecyclePrompt}
        onClose={() => autoOptimize.dismissRecyclePrompt()}
        title="Confirm Empty Recycle Bin"
        sub="Ask before emptying Recycle Bin is enabled for manual runs."
        width="max-w-md"
        icon={<Trash2 className="h-4 w-4 text-destructive" />}
        footer={
          <>
            <Btn variant="quiet" onClick={() => autoOptimize.dismissRecyclePrompt()}>
              Cancel
            </Btn>
            <Btn
              variant="quiet"
              onClick={() => {
                autoOptimize.dismissRecyclePrompt();
                autoOptimize.runNow(false);
              }}
            >
              Skip Recycle Bin & Run Others
            </Btn>
            <Btn
              variant="danger"
              onClick={() => {
                autoOptimize.dismissRecyclePrompt();
                autoOptimize.runNow(true);
              }}
            >
              Empty Recycle Bin & Run All
            </Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">
          {s.taskScanInfo["recycle-bin"]
            ? `Currently ${s.taskScanInfo["recycle-bin"].fileCount} item(s) (${formatBytesUi(s.taskScanInfo["recycle-bin"].estimatedBytes)}) in the Windows Recycle Bin. Emptying permanently removes them.`
            : "Emptying the Windows Recycle Bin permanently deletes its contents."}
        </p>
      </Modal>

      <Modal
        open={leaving}
        onClose={() => setLeaving(false)}
        title="Unsaved changes"
        sub="Save your Auto Optimize settings before returning to the Dashboard?"
        width="max-w-md"
        icon={<Save className="h-4 w-4" />}
        footer={
          <>
            <Btn variant="quiet" onClick={() => setLeaving(false)}>
              Keep editing
            </Btn>
            <Btn
              variant="quiet"
              onClick={() => {
                discard();
                setLeaving(false);
                navigate({ to: "/" });
              }}
            >
              Discard
            </Btn>
            <Btn
              variant="primary"
              disabled={!!validationError || s.applying}
              onClick={() => {
                void save().then((ok) => {
                  if (ok) {
                    setLeaving(false);
                    navigate({ to: "/" });
                  }
                });
              }}
            >
              Save & return
            </Btn>
          </>
        }
      >
        <p className="text-[12.5px] text-muted-foreground">
          Your saved schedule keeps running either way. Discarding only drops the edits you made on
          this page.
        </p>
      </Modal>
    </div>
  );
}

function RunStrip() {
  const s = useAutoOptimize();
  const run = s.run;
  if (!run) return null;
  const done = run.completedTasks ?? run.items.filter((i) => i.state !== "Pending" && i.state !== "Running").length;
  const total = run.totalTasks || run.items.length;
  const current = run.items.find((i) => i.state === "Running");
  const currentLabel = run.currentTaskName ?? current?.name ?? null;
  return (
    <div className="eo-swap mt-3 border-t border-border pt-3" aria-live="polite">
      <div className="mb-2 flex items-center justify-between gap-3 text-[11px] font-bold">
        <span className="text-cyan">
          {run.trigger.toUpperCase()} RUN · {done}/{total}
        </span>
        <span className="min-w-0 truncate text-muted-foreground">
          {currentLabel ? `Working on ${currentLabel}…` : "Finalizing backend report…"}
        </span>
      </div>
      <ul className="grid grid-cols-2 gap-1">
        {run.items.map((i) => (
          <li key={i.taskId} className="eo-run-row" data-state={i.state} data-result={i.result}>
            <span aria-hidden="true" className="eo-run-dot" />
            <span className="min-w-0 flex-1 truncate">{i.name}</span>
            {i.reclaimedBytes ? (
              <span className="shrink-0 font-mono text-[10px] text-emerald-400">
                {formatBytesUi(i.reclaimedBytes)}
              </span>
            ) : i.itemsProcessed ? (
              <span className="shrink-0 font-mono text-[10px] text-cyan">
                {i.itemsProcessed} items
              </span>
            ) : null}
            <span className="eo-run-state">
              {i.state === "Running" ? "Working…" : (i.result ?? i.state)}
            </span>
          </li>
        ))}
      </ul>
    </div>
  );
}

function ToggleRow({
  title,
  sub,
  on,
  onChange,
}: {
  title: string;
  sub?: string;
  on: boolean;
  onChange: (v: boolean) => void;
}) {
  return (
    <div className="eo-ao-toggle">
      <div className="min-w-0">
        <div className="truncate text-[12px] font-medium text-foreground">{title}</div>
        {sub && <div className="truncate text-[11px] text-muted-foreground">{sub}</div>}
      </div>
      <Toggle on={on} label={title} onChange={onChange} />
    </div>
  );
}

function TaskRow({
  id,
  on,
  onToggle,
  recycleAsk,
  lowSkipped,
  scanInfo,
}: {
  id: string;
  on: boolean;
  onToggle: () => void;
  recycleAsk: boolean;
  lowSkipped: boolean;
  scanInfo?: AutoTaskScanInfo | undefined;
}) {
  const t = MAINT_TASKS.find((x) => x.id === id);
  const [open, setOpen] = useState(false);
  if (!t) return null;
  const note = scanInfo && !scanInfo.installed
    ? "Not installed"
    : scanInfo?.browserRunning
      ? "Running (skipped while open)"
      : recycleAsk
        ? "Skipped on scheduled runs"
        : lowSkipped
          ? "Skipped (safe / light)"
          : null;
  return (
    <li className="eo-ao-row" data-selected={on || undefined}>
      <div className="eo-ao-row-main">
        <Check label={t.name} on={on} onChange={onToggle} />
        <div className="min-w-0 flex-1">
          <div className="flex min-w-0 items-baseline gap-2">
            <span className="shrink-0 text-[12px] font-semibold">{t.name}</span>
            <span className="truncate text-[11px] text-muted-foreground">{t.desc}</span>
          </div>
        </div>
        {scanInfo && scanInfo.installed && (scanInfo.estimatedBytes > 0 || scanInfo.fileCount > 0) && (
          <span className="shrink-0 font-mono text-[10.5px] text-subtle">
            {scanInfo.estimatedBytes > 0 ? formatBytesUi(scanInfo.estimatedBytes) : `${scanInfo.fileCount} items`}
          </span>
        )}
        {on && note && (
          <span className="shrink-0 text-[10.5px] font-semibold text-warning">{note}</span>
        )}
        {t?.risk === "LOW" && <Badge tone="warning">LOW RISK</Badge>}
        {t?.risk === "CONFIRM" && <Badge tone="danger">PERMANENT</Badge>}
        <Btn
          variant="quiet"
          size="icon-sm"
          label={`${open ? "Hide" : "Show"} details for ${t.name}`}
          expanded={open}
          controls={`eo-task-${t.id}`}
          onClick={() => setOpen((o) => !o)}
        >
          <ChevronDown
            aria-hidden="true"
            className={cn("eo-chevron h-3.5 w-3.5", open && "rotate-180")}
          />
        </Btn>
      </div>
      {open && (
        <div id={`eo-task-${t.id}`} className="eo-swap eo-ao-row-details">
          <p>{t.details}</p>
          {scanInfo?.statusNote && (
            <p className="text-cyan">Live status: {scanInfo.statusNote}</p>
          )}
          <p className="text-subtle">Source in this project: {t.source}</p>
        </div>
      )}
    </li>
  );
}

function History({ entries, now }: { entries: HistoryEntry[]; now: number }) {
  const [open, setOpen] = useState<number | null>(null);
  const [filter, setFilter] = useState("All");
  const shown = useMemo(
    () =>
      entries.filter((e) =>
        filter === "All" ? true : filter === "Runs" ? e.kind === "run" : e.kind === "event",
      ),
    [entries, filter],
  );
  return (
    <section id="history" aria-labelledby="eo-history-title" className="scroll-mt-4">
      <Card>
        <SectionTitle
          id="eo-history-title"
          title="HISTORY"
          badge={
            <span className="text-[11px] font-medium text-subtle tabular-nums">
              {entries.filter((e) => e.kind === "run").length} runs
            </span>
          }
          right={
            entries.length > 0 ? (
              <>
                <Segmented
                  label="History filter"
                  options={["All", "Runs", "Events"]}
                  value={filter}
                  onChange={setFilter}
                />
                <Btn
                  size="sm"
                  variant="quiet"
                  onClick={autoOptimize.clearHistory}
                >
                  <Trash2 aria-hidden="true" className="h-3.5 w-3.5" /> Clear
                </Btn>
              </>
            ) : undefined
          }
        />
        {!shown.length ? (
          <p className="text-[11.5px] text-muted-foreground">
            {entries.length ? "No matching history entries." : "No maintenance runs recorded yet."}
          </p>
        ) : (
          <div className="eo-data-table rounded-lg border border-border">
            <div className="eo-history-row eo-history-head">
              <span>TIME</span>
              <span>TRIGGER / EVENT</span>
              <span>RESULT</span>
              <span>STATUS</span>
              <span />
            </div>
            <ul>
              {shown.slice(0, 20).map((e) =>
                e.kind === "event" ? (
                  <li key={e.id} className="eo-history-row">
                    <span className="font-mono text-[11px] text-subtle">{clockTime(e.at)}</span>
                    <span className="truncate font-semibold">{e.title}</span>
                    <span className="truncate text-muted-foreground">{e.detail}</span>
                    <Badge tone={e.tone}>EVENT</Badge>
                    <span />
                  </li>
                ) : (
                  <li key={e.id}>
                    <div className="eo-history-row">
                      <span
                        className="font-mono text-[11px] text-subtle"
                        title={relTime(e.at, now)}
                      >
                        {clockTime(e.at)}
                      </span>
                      <span className="truncate font-semibold">{e.trigger} run</span>
                      <span className="truncate text-muted-foreground">
                        {e.summary.completed} completed · {e.summary.skipped} skipped
                        {e.summary.failed ? ` · ${e.summary.failed} failed` : ""}
                        {e.summary.cancelled ? ` · ${e.summary.cancelled} cancelled` : ""}
                        {e.summary.totalReclaimedBytes ? ` · ${formatBytesUi(e.summary.totalReclaimedBytes)} reclaimed` : ""}
                        {` · ${(e.durationMs / 1000).toFixed(1)} s`}
                      </span>
                      <Badge
                        tone={
                          e.summary.status === "Completed"
                            ? "success"
                            : e.summary.status === "Cancelled" || e.summary.status === "Failed"
                              ? "danger"
                              : "warning"
                        }
                      >
                        {e.summary.status}
                      </Badge>
                      <Btn
                        variant="quiet"
                        size="icon-sm"
                        label={`${open === e.id ? "Hide" : "Show"} tasks for run at ${clockTime(e.at)}`}
                        expanded={open === e.id}
                        onClick={() => setOpen(open === e.id ? null : e.id)}
                      >
                        <ChevronDown
                          aria-hidden="true"
                          className={cn("eo-chevron h-3.5 w-3.5", open === e.id && "rotate-180")}
                        />
                      </Btn>
                    </div>
                    {open === e.id && (
                      <ul className="eo-swap eo-history-items">
                        {e.items.map((i) => {
                          const detailParts = [
                            i.note ?? "",
                            i.beforeState && i.afterState && i.beforeState !== i.afterState
                              ? `${i.beforeState} → ${i.afterState}`
                              : i.beforeState || "",
                            i.itemsProcessed ? `${i.itemsProcessed} processed` : "",
                            i.itemsSkipped ? `${i.itemsSkipped} skipped` : "",
                            i.readbackVerified ? "Readback verified" : "",
                            i.failureReason ? `Error: ${i.failureReason}` : "",
                          ].filter(Boolean);
                          return (
                            <li key={i.taskId} className="eo-run-row" data-state={i.state} data-result={i.result}>
                              <span aria-hidden="true" className="eo-run-dot" />
                              <span className="w-52 shrink-0 truncate font-semibold">{i.name}</span>
                              <span
                                className="min-w-0 flex-1 truncate text-muted-foreground"
                                title={detailParts.join(" · ")}
                              >
                                {detailParts.join(" · ")}
                              </span>
                              <span className="eo-run-state">{i.result ?? i.state}</span>
                            </li>
                          );
                        })}
                      </ul>
                    )}
                  </li>
                ),
              )}
            </ul>
          </div>
        )}
      </Card>
    </section>
  );
}
