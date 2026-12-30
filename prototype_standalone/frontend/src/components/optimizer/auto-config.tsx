import { useState } from "react";
import { SlidersHorizontal } from "lucide-react";
import { Dialog, DialogContent, DialogTitle, DialogDescription } from "@/components/ui/dialog";
import { useDemo } from "./engine";
import { Toggle } from "./shared";
import { intervalLabel } from "@/lib/demo";
import { sendHostRequest } from "@/lib/eo/hostRpc";

const TASK_TO_ID: Record<string, string> = {
  "Memory Cleanup": "mem-standby",
  "Temporary File Cleanup": "temp-windows",
  "Cache Cleanup": "browser-edge",
};
const ID_TO_TASK: Record<string, string> = {
  "mem-standby": "Memory Cleanup",
  "temp-windows": "Temporary File Cleanup",
  "temp-user": "Temporary File Cleanup",
  "browser-edge": "Cache Cleanup",
  mem_standby: "Memory Cleanup",
  temp_windows: "Temporary File Cleanup",
  temp_user: "Temporary File Cleanup",
  browser_edge: "Cache Cleanup",
};

const DEMO_INTERVALS = [10, 30, 60, 300, 900];
const DESKTOP_INTERVALS = [60, 300, 900, 1800, 3600];
const TASKS: [string, string][] = [
  ["Memory Cleanup", "Release unused standby memory."],
  ["Temporary File Cleanup", "Clear eligible temporary files."],
  ["Cache Cleanup", "Clear rebuildable application caches."],
];
const BACKUP = "Automatic Transactional Backup";

/** Edits a draft copy; nothing reaches the backend or demo state until Save. */
function ConfigForm({ close }: { close: () => void }) {
  const { state, update, desktop } = useDemo();
  const intervals = desktop.isDesktop ? DESKTOP_INTERVALS : DEMO_INTERVALS;
  const initialInterval = desktop.isDesktop
    ? Math.max(60, desktop.autoState.intervalMin * 60)
    : state.auto.interval;
  const [interval, setInterval] = useState<number>(initialInterval || (intervals[0] ?? 60));
  const [tasks, setTasks] = useState<string[]>(() => {
    const raw = desktop.isDesktop ? desktop.autoState.tasks : state.auto.tasks;
    return Array.from(new Set(raw.map((t) => ID_TO_TASK[t] ?? t).filter((t) => TASKS.some(([n]) => n === t))));
  });
  const [backup, setBackup] = useState(!!state.settings[BACKUP]);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const save = async () => {
    if (desktop.isDesktop) {
      if (tasks.length === 0) {
        setError("Select at least one task before saving.");
        return;
      }
      setError(null);
      setSaving(true);
      try {
        const taskIds = Array.from(new Set(tasks.map((t) => TASK_TO_ID[t] ?? t)));
        const [snap] = await Promise.all([
          sendHostRequest<Record<string, unknown>>("auto:save-config", {
            enabled: desktop.autoState.enabled,
            paused: desktop.autoState.paused,
            intervalMin: Math.max(1, Math.round(interval / 60)),
            tasks: taskIds,
            autoBackup: backup,
          }),
          backup !== !!state.settings[BACKUP]
            ? sendHostRequest<Record<string, unknown>>("settings:save", { autoBackup: backup })
            : Promise.resolve(null),
        ]);
        update((s) => ({
          ...s,
          settings: { ...s.settings, [BACKUP]: backup },
        }));
        if (snap && typeof snap === "object") {
          desktop.applyAutoSnapshot(snap);
        } else {
          await desktop.refreshAutoState();
        }
        close();
      } catch (err) {
        setError(err instanceof Error ? err.message : "Failed to save Auto Optimization settings.");
      } finally {
        setSaving(false);
      }
      return;
    }
    update((s) => ({
      ...s,
      auto: { ...s.auto, interval, tasks },
      settings: { ...s.settings, [BACKUP]: backup },
    }));
    close();
  };
  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        void save();
      }}
    >
      <div className="modal-body">
        <fieldset>
          <legend>Schedule</legend>
          <div className="segmented">
            {intervals.map((seconds) => (
              <label key={seconds}>
                <input
                  type="radio"
                  name="interval"
                  aria-label={intervalLabel(seconds)}
                  checked={interval === seconds}
                  onChange={() => setInterval(seconds)}
                />
                <span>{seconds < 60 ? `${seconds} sec` : `${seconds / 60} min`}</span>
              </label>
            ))}
          </div>
          <p className="muted">
            {intervalLabel(interval)}.{" "}
            {desktop.isDesktop
              ? "Managed by the Windows Auto Optimize scheduler when enabled."
              : "Runs only while this demo is open and automation is enabled."}
          </p>
        </fieldset>
        <fieldset>
          <legend>Tasks</legend>
          {TASKS.map(([task, help]) => (
            <label className="task-row" key={task}>
              <input
                type="checkbox"
                aria-label={task}
                checked={tasks.includes(task)}
                onChange={() => {
                  setError(null);
                  setTasks((t) => (t.includes(task) ? t.filter((n) => n !== task) : [...t, task]));
                }}
              />
              <span>
                <b>{task}</b>
                <small>{help}</small>
              </span>
            </label>
          ))}
          {!tasks.length && <p className="warning">Select at least one task to schedule a run.</p>}
          {error && <p className="warning">{error}</p>}
        </fieldset>
        <fieldset>
          <legend>Safety</legend>
          <div className="task-row">
            <span>
              <b>Automatic backup</b>
              <small>
                {desktop.isDesktop
                  ? "Create a transactional backup before higher-risk actions."
                  : "Record a demo restore point before higher-risk actions."}
              </small>
            </span>
            <Toggle
              label="Automation backup"
              checked={backup}
              onChange={() => setBackup(!backup)}
            />
          </div>
        </fieldset>
      </div>
      <div className="modal-footer">
        <button type="button" onClick={close} disabled={saving}>
          Cancel
        </button>
        <button type="submit" className="primary" disabled={saving}>
          {saving ? "Saving…" : "Save changes"}
        </button>
      </div>
    </form>
  );
}

export function AutoConfigDialog({
  open,
  onOpenChange,
  returnFocus,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  returnFocus: () => void;
}) {
  const { desktop } = useDemo();
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent
        className="config-modal"
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          returnFocus();
        }}
      >
        <div className="modal-header">
          <span className="module-icon">
            <SlidersHorizontal size={17} />
          </span>
          <div>
            <DialogTitle>Auto Optimization settings</DialogTitle>
            <DialogDescription>
              {desktop.isDesktop
                ? "Choose when and what automated maintenance runs."
                : "Choose when and what the demo maintenance runs."}
            </DialogDescription>
          </div>
        </div>
        <ConfigForm close={() => onOpenChange(false)} />
      </DialogContent>
    </Dialog>
  );
}
