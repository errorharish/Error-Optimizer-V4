import { useCallback, useEffect, useRef, useState } from "react";
import { Play, Plus, Trash2 } from "lucide-react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { Dialog, DialogContent, DialogTitle, DialogDescription } from "@/components/ui/dialog";
import {
  Card,
  Choice,
  Inventory,
  JobStatus,
  SearchField,
  metricOperation,
  timeLabel,
} from "./shared";
import { useDemo, RunButton } from "./engine";
import {
  workloadProfiles,
  workloadInventory,
  detectedWorkloads,
  selectedProfile,
  type WorkloadApp,
  type WorkloadId,
} from "@/lib/demo";

const profileName = (id: string) => workloadProfiles.find((p) => p.id === id)?.name ?? id;

type LiveWorkloadItem = {
  id?: string;
  name?: string;
  displayName?: string;
  path?: string;
  exe?: string;
  category?: string;
  isRunning?: boolean;
  running?: boolean;
  pid?: number;
  isOptimized?: boolean;
  optimized?: boolean;
  isCustom?: boolean;
  custom?: boolean;
  eligible?: boolean;
};

function mapCategoryToProfileId(category?: string): WorkloadId {
  const c = (category || "").trim().toLowerCase();
  if (c.includes("ai")) return "ai";
  if (c.includes("edit") || c.includes("video") || c.includes("creative") || c.includes("3d")) {
    return "creative";
  }
  return "gaming";
}

function mapProfileIdToBackendCategory(profileId: WorkloadId): string {
  if (profileId === "ai") return "AI";
  if (profileId === "creative") return "CREATIVE";
  return "GAMES";
}

/** Adds an application; in desktop mode uses the native picker and `workload:custom-add`. */
function AddAppDialog({
  open,
  onOpenChange,
  initialProfile,
  onAdded,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  initialProfile: WorkloadId;
  onAdded?: () => void;
}) {
  const { state, update, desktop } = useDemo();
  const fileInput = useRef<HTMLInputElement>(null);
  const [name, setName] = useState("");
  const [fileName, setFileName] = useState("");
  const [localPath, setLocalPath] = useState("");
  const [category, setCategory] = useState<WorkloadId>(initialProfile);
  const [touched, setTouched] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);
  const draft = name.trim();
  const duplicate =
    !desktop.isDesktop &&
    workloadInventory({ ...state, workloadProfile: "all" }).some(
      (a) =>
        a.name.toLowerCase() === draft.toLowerCase() ||
        (!!fileName && a.fileName?.toLowerCase() === fileName.toLowerCase()),
    );
  const error = !draft
    ? "Application name is required."
    : duplicate
      ? `${draft} is already in the inventory.`
      : "";
  const fileError = touched && !fileName ? "Select an application file before adding." : "";
  const change = (next: boolean) => {
    if (next) {
      setName("");
      setFileName("");
      setLocalPath("");
      setCategory(initialProfile);
      setTouched(false);
      setSubmitError(null);
    }
    onOpenChange(next);
  };

  const pickDesktopExe = async () => {
    setSubmitError(null);
    try {
      const res = await sendHostRequest<{
        cancelled?: boolean;
        path?: string;
        exe?: string;
        displayName?: string;
        category?: string;
      }>("workload:pick-exe");
      if (!res || res.cancelled || !res.path) return;
      setLocalPath(res.path);
      setFileName(res.exe || res.path.split(/[\\/]/).pop() || res.path);
      setName(res.displayName || (res.exe ? res.exe.replace(/\.[^.]+$/, "") : ""));
      if (res.category) setCategory(mapCategoryToProfileId(res.category));
      setTouched(false);
    } catch (err) {
      setSubmitError(err instanceof Error ? err.message : "Failed to select executable.");
    }
  };

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent className="config-modal compact-modal">
        <div className="modal-header">
          <span className="module-icon">
            <Plus size={17} />
          </span>
          <div>
            <DialogTitle>Add Custom Application</DialogTitle>
            <DialogDescription>
              {desktop.isDesktop
                ? "Select a Windows executable to register in the AI Workload inventory."
                : "Select an application and add demo metadata to the workload inventory."}
            </DialogDescription>
          </div>
        </div>
        <form
          noValidate
          onSubmit={async (event) => {
            event.preventDefault();
            setTouched(true);
            setSubmitError(null);
            if (error || !fileName) return;
            if (!desktop.isDesktop) {
              update((s) => ({
                ...s,
                customApps: [
                  ...s.customApps,
                  { name: draft, profile: category, custom: true, fileName, localPath },
                ],
              }));
              change(false);
              return;
            }
            setSubmitting(true);
            try {
              await sendHostRequest("workload:custom-add", {
                name: draft,
                path: localPath,
                category: mapProfileIdToBackendCategory(category),
              });
              onAdded?.();
              change(false);
            } catch (err) {
              setSubmitError(
                err instanceof Error ? err.message : "Failed to add custom application.",
              );
            } finally {
              setSubmitting(false);
            }
          }}
        >
          <div className="modal-body compact-body">
            <div className="choice">
              <label htmlFor="custom-app-file">Application File</label>
              {!desktop.isDesktop && (
                <input
                  ref={fileInput}
                  id="custom-app-file"
                  className="file-input"
                  type="file"
                  accept=".exe,.msi,.bat,.cmd,.com,.app,application/x-msdownload,application/x-msi"
                  aria-label="Application File"
                  aria-invalid={!!fileError}
                  aria-describedby={fileError ? "custom-app-file-error" : undefined}
                  onChange={(event) => {
                    const input = event.currentTarget;
                    const selected = input.files?.[0];
                    if (!selected) {
                      setFileName("");
                      setLocalPath("");
                      return;
                    }
                    setFileName(selected.name);
                    // Browsers may expose a privacy-safe fake path instead of the real folder.
                    setLocalPath(input.value || selected.name);
                    setName(selected.name.replace(/\.[^.]+$/, ""));
                    setTouched(false);
                  }}
                />
              )}
              <div className="file-picker-row">
                <button
                  type="button"
                  className="browse-button"
                  onClick={() =>
                    desktop.isDesktop ? void pickDesktopExe() : fileInput.current?.click()
                  }
                >
                  Browse
                </button>
                <span className={fileName ? "file-selection" : "muted"}>
                  {fileName || "No application selected"}
                </span>
              </div>
              {fileName && (
                <div className="selected-file" data-testid="selected-file-details">
                  <b>{fileName}</b>
                  <span>Selected local path: {localPath}</span>
                  {!desktop.isDesktop && (
                    <small>The browser may hide the real folder for privacy.</small>
                  )}
                </div>
              )}
              {fileError && (
                <p id="custom-app-file-error" className="field-error" role="alert">
                  {fileError}
                </p>
              )}
            </div>
            <div className="choice">
              <label htmlFor="custom-app-name">Application Name</label>
              <input
                id="custom-app-name"
                className="plan-name-field"
                placeholder="e.g. Kdenlive"
                value={name}
                aria-invalid={touched && !!error}
                aria-describedby={touched && error ? "custom-app-error" : undefined}
                onChange={(event) => setName(event.target.value)}
              />
              {touched && error && (
                <p id="custom-app-error" className="field-error" role="alert">
                  {error}
                </p>
              )}
            </div>
            <Choice
              label="Workload Category"
              value={profileName(category)}
              options={workloadProfiles.map((p) => p.name)}
              onChange={(label) =>
                setCategory(workloadProfiles.find((p) => p.name === label)?.id ?? category)
              }
            />
            {submitError && (
              <p className="field-error" role="alert">
                {submitError}
              </p>
            )}
          </div>
          <div className="modal-footer">
            <button type="button" onClick={() => change(false)} disabled={submitting}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={submitting}>
              {submitting ? "Adding…" : "Add Application"}
            </button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}

export function Workload() {
  const { state, update, jobs, dismiss, desktop } = useDemo();
  const [adding, setAdding] = useState(false);
  const [query, setQuery] = useState("");
  const [liveItems, setLiveItems] = useState<LiveWorkloadItem[] | null>(null);
  const [busyKey, setBusyKey] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);

  const discoverWorkloads = useCallback(async () => {
    if (!desktop.isDesktop) return;
    try {
      const items = await sendHostRequest<LiveWorkloadItem[]>("workload:discover");
      if (Array.isArray(items)) setLiveItems(items);
    } catch {
      setLiveItems((prev) => prev ?? []);
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    if (!desktop.isDesktop) return;
    void discoverWorkloads();
  }, [desktop.isDesktop, discoverWorkloads]);

  const profile = selectedProfile(state);
  const activeFilterId = profile?.id ?? "all";

  const liveMapped: Array<{
    key: string;
    id?: string;
    name: string;
    path?: string;
    profile: WorkloadId;
    running: boolean;
    optimized: boolean;
    custom: boolean;
    pid?: number;
  }> = (liveItems ?? []).map((item, idx) => {
    const name = String(item.displayName || item.name || item.exe || `App ${idx}`);
    return {
      key: String(item.id || item.path || name || idx),
      ...(item.id ? { id: item.id } : {}),
      name,
      ...(item.path ? { path: item.path } : {}),
      profile: mapCategoryToProfileId(item.category),
      running: !!(item.isRunning || item.running),
      optimized: !!(item.isOptimized || item.optimized),
      custom: !!(item.isCustom || item.custom),
      ...(typeof item.pid === "number" && item.pid > 0 ? { pid: item.pid } : {}),
    };
  });

  const filteredLive =
    activeFilterId === "all"
      ? liveMapped
      : liveMapped.filter((a) => a.profile === activeFilterId);

  const inventory = workloadInventory(state);
  const detected = desktop.isDesktop
    ? liveMapped.filter((a) => a.running)
    : detectedWorkloads(state);
  const auto = !!state.settings["workloadAuto"];
  const scan = jobs["workload-scan"];
  const scanning = scan?.status === "running";
  const isDetected = (app: WorkloadApp) => detected.some((a) => a.name === app.name);
  const statusOf = (app: WorkloadApp) =>
    state.optimizedApps.includes(app.name) ? "Optimized" : isDetected(app) ? "Detected" : "Idle";
  // The dialog starts on the filtered workload; under All it starts on the first one.
  const customProfile: WorkloadId = profile?.id ?? workloadProfiles[0]!.id;
  const choose = (id: string) => {
    update((s) => ({ ...s, workloadProfile: id }));
    if (!scanning) dismiss("workload-scan");
  };
  const search = query.trim().toLowerCase();
  const visibleDemo = inventory.filter((a) => a.name.toLowerCase().includes(search));
  const visibleLive = filteredLive.filter((a) => a.name.toLowerCase().includes(search));

  const runLiveAction = async (key: string, fn: () => Promise<void>) => {
    setActionError(null);
    setBusyKey(key);
    try {
      await fn();
      await discoverWorkloads();
    } catch (err) {
      setActionError(err instanceof Error ? err.message : "Workload operation failed.");
    } finally {
      setBusyKey(null);
    }
  };

  return (
    <>
      <Card
        title="Currently running workflows"
        extra={
          <span className="badge-row">
            <span className="label-pill" data-testid="active-count">
              {detected.length} ACTIVE
            </span>
            <span className="label-pill">{auto ? "AUTO-DETECT · ON" : "AUTO-DETECT · OFF"}</span>
          </span>
        }
      >
        {scanning ? (
          <div className="workflow-empty">
            <span className="spinner" />
            <div>
              <b>{desktop.isDesktop ? "Scanning Windows workloads" : "Scanning demo inventory"}</b>
              <div className="scan-track" aria-hidden="true">
                <i />
              </div>
            </div>
          </div>
        ) : detected.length ? (
          <ul className="workflow-list">
            {desktop.isDesktop
              ? liveMapped
                  .filter((a) => a.running)
                  .map((app) => (
                    <li key={app.key}>
                      <Play size={14} aria-hidden="true" />
                      <b>{app.name}</b>
                      <span>{profileName(app.profile)}</span>
                      <span className={`label-pill ${app.optimized ? "active-pill" : ""}`}>
                        {app.optimized ? "Optimized" : "Detected"}
                      </span>
                    </li>
                  ))
              : detectedWorkloads(state).map((app) => (
                  <li key={app.name}>
                    <Play size={14} aria-hidden="true" />
                    <b>{app.name}</b>
                    <span>{profileName(app.profile)}</span>
                    <span
                      className={`label-pill ${statusOf(app) === "Optimized" ? "active-pill" : ""}`}
                    >
                      {statusOf(app)}
                    </span>
                  </li>
                ))}
          </ul>
        ) : (
          <div className="workflow-empty">
            <Play size={16} aria-hidden="true" />
            <div>
              <b>No supported workload running</b>
              <p>
                Open an eligible app normally from Windows, or launch it below — it is detected and
                optimized automatically.
              </p>
            </div>
          </div>
        )}
      </Card>

      <Card
        title="Installed workload inventory"
        extra={
          <span className="badge-row">
            <span className="label-pill">DETECTED ON THIS PC</span>
            <span className="label-pill">
              {(desktop.isDesktop ? filteredLive.length : inventory.length)} ELIGIBLE
            </span>
          </span>
        }
      >
        <div className="filter-row">
          <div className="filter-pills" role="group" aria-label="Workload filter">
            {[{ id: "all", name: "All" }, ...workloadProfiles].map((p) => (
              <button
                key={p.id}
                aria-pressed={(profile?.id ?? "all") === p.id}
                onClick={() => choose(p.id)}
              >
                {p.name}
              </button>
            ))}
          </div>
          <button className="add-app" aria-haspopup="dialog" onClick={() => setAdding(true)}>
            <Plus size={14} aria-hidden="true" />
            Add custom app
          </button>
        </div>
        <div className="toolbar process-toolbar">
          <SearchField
            value={query}
            onChange={setQuery}
            placeholder="Search inventory applications..."
          />
          <span className="muted">
            {desktop.isDesktop ? visibleLive.length : visibleDemo.length} shown
          </span>
        </div>
        {actionError && (
          <p className="field-error" role="alert">
            {actionError}
          </p>
        )}
        <Inventory
          headers={["Application", "Workload", "Eligibility", "Status", "Action"]}
          rowKeys={
            desktop.isDesktop ? visibleLive.map((a) => a.key) : visibleDemo.map((a) => a.name)
          }
          rows={
            desktop.isDesktop
              ? visibleLive.map((app) => {
                  const status = app.optimized ? "Optimized" : app.running ? "Detected" : "Idle";
                  const isBusy = busyKey === app.key;
                  return [
                    app.name,
                    profileName(app.profile),
                    "Windows Eligible",
                    <span
                      key={app.key}
                      className={`label-pill ${app.optimized ? "active-pill" : ""}`}
                    >
                      {status}
                    </span>,
                    <span key={`actions-${app.key}`} className="decision">
                      {!app.running && app.path && (
                        <button
                          type="button"
                          disabled={scanning || isBusy}
                          onClick={() =>
                            void runLiveAction(app.key, async () => {
                              await sendHostRequest("workload:launch", { path: app.path });
                            })
                          }
                        >
                          {isBusy ? "Launching…" : "Open"}
                        </button>
                      )}
                      {app.running && app.pid && (
                        <button
                          type="button"
                          disabled={scanning || isBusy}
                          onClick={() =>
                            void runLiveAction(app.key, async () => {
                              if (app.optimized) {
                                await sendHostRequest("workload:revert", { pid: app.pid });
                              } else {
                                await sendHostRequest("workload:apply", {
                                  pid: app.pid,
                                  plan: mapProfileIdToBackendCategory(app.profile),
                                });
                              }
                            })
                          }
                        >
                          {isBusy ? "Working…" : app.optimized ? "Revert" : "Optimize"}
                        </button>
                      )}
                      {app.custom && (
                        <button
                          type="button"
                          aria-label={`Remove ${app.name}`}
                          disabled={scanning || isBusy}
                          onClick={() =>
                            void runLiveAction(app.key, async () => {
                              await sendHostRequest("workload:custom-remove", {
                                id: app.id,
                                path: app.path,
                                name: app.name,
                              });
                            })
                          }
                        >
                          <Trash2 size={12} aria-hidden="true" />
                        </button>
                      )}
                    </span>,
                  ];
                })
              : visibleDemo.map((app) => {
                  const running = state.runningApps.includes(app.name);
                  return [
                    app.name,
                    profileName(app.profile),
                    "Demo eligible",
                    <span
                      key={app.name}
                      className={`label-pill ${statusOf(app) === "Optimized" ? "active-pill" : ""}`}
                    >
                      {statusOf(app)}
                    </span>,
                    <button
                      key={`action-${app.name}`}
                      disabled={scanning}
                      onClick={() =>
                        update((s) => ({
                          ...s,
                          runningApps: running
                            ? s.runningApps.filter((n) => n !== app.name)
                            : [...new Set([...s.runningApps, app.name])],
                        }))
                      }
                    >
                      {running ? "Close" : "Open"}
                    </button>,
                  ];
                })
          }
        />
        <div className="module-footer own-status">
          <RunButton
            op={{
              ...metricOperation("workload-scan", "Force rescan inventory"),
              success: desktop.isDesktop
                ? "Workload inventory rescanned."
                : `Scan complete: ${detected.length} of ${inventory.length} demo apps running.`,
            }}
            label="Force rescan inventory"
            disabled={scanning}
            onResult={(res) => {
              if (desktop.isDesktop && Array.isArray(res)) {
                setLiveItems(res as LiveWorkloadItem[]);
              }
            }}
            done={() =>
              update((s) => ({
                ...s,
                lastWorkloadScan: new Date().toISOString(),
                ...(desktop.isDesktop
                  ? {}
                  : { scannedApps: [...new Set([...s.scannedApps, ...s.runningApps])] }),
              }))
            }
          />
          <JobStatus
            testId="scan-status"
            job={scan}
            idle={
              state.lastWorkloadScan
                ? `Last scan ${timeLabel(state.lastWorkloadScan)}`
                : "Not scanned yet."
            }
          />
        </div>
      </Card>

      <AddAppDialog
        open={adding}
        onOpenChange={setAdding}
        initialProfile={customProfile}
        onAdded={() => void discoverWorkloads()}
      />
    </>
  );
}
