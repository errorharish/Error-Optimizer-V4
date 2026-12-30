import { useCallback, useEffect, useState } from "react";
import { AppWindow, Lock } from "lucide-react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { Card, Choice, SearchField, Inventory, metricOperation } from "./shared";
import { useDemo, RunButton } from "./engine";
import { installedApps, canUninstall, type Operation } from "@/lib/demo";

type LiveApp = {
  key?: string;
  appKey?: string;
  name?: string;
  displayName?: string;
  publisher?: string;
  version?: string;
  size?: string;
  sizeFormatted?: string;
  estimatedSizeKb?: number;
  installDate?: string;
  installLocation?: string;
  scope?: string;
  uninstallMechanism?: string;
  uninstallCommandDisplay?: string;
  isProtected?: boolean;
  isSystemComponent?: boolean;
  hasValidUninstallMechanism?: boolean;
  canUninstall?: boolean;
  eligibilityState?: string;
  iconBase64?: string | null;
};

type NormalizedApp = {
  name: string;
  publisher: string;
  version: string;
  size: string;
  type: "System" | "User";
  appKey: string;
  installDate: string;
  installLocation: string;
  scope: string;
  uninstallMechanism: string;
  iconBase64: string | null;
};

function formatAppSize(a: LiveApp): string {
  if (a.sizeFormatted) return a.sizeFormatted;
  if (a.size) return a.size;
  if (typeof a.estimatedSizeKb === "number" && a.estimatedSizeKb > 0) {
    return a.estimatedSizeKb >= 1024
      ? `${(a.estimatedSizeKb / 1024).toFixed(1)} MB`
      : `${a.estimatedSizeKb} KB`;
  }
  return "Unavailable";
}

export function InstalledApplications() {
  const { state, update, jobs, dismiss, desktop } = useDemo();
  const [q, setQ] = useState("");
  const [filter, setFilter] = useState("All");
  const [details, setDetails] = useState("");
  const [picked, setPicked] = useState<string[]>([]);
  const [liveApps, setLiveApps] = useState<LiveApp[] | null>(null);
  const [loadingApps, setLoadingApps] = useState(false);
  const [appsError, setAppsError] = useState<string | null>(null);

  const applyAppsResponse = useCallback((res: unknown) => {
    const rec = res && typeof res === "object" && !Array.isArray(res) ? (res as Record<string, unknown>) : null;
    const list = Array.isArray(res)
      ? (res as LiveApp[])
      : ((rec?.["applications"] ?? rec?.["apps"]) as LiveApp[] | undefined);
    if (Array.isArray(list)) {
      setLiveApps(list);
      setAppsError(null);
    }
  }, []);

  const refreshApps = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setLoadingApps(true);
    try {
      const res = await sendHostRequest<unknown>("debloat:apps-scan");
      applyAppsResponse(res);
    } catch (err) {
      setAppsError(err instanceof Error ? err.message : "Failed to scan installed Windows applications.");
    } finally {
      setLoadingApps(false);
    }
  }, [desktop.isDesktop, applyAppsResponse]);

  useEffect(() => {
    void refreshApps();
  }, [refreshApps]);

  const job = jobs["app-uninstall"];
  const busy = job?.status === "running";
  const usingLive = desktop.isDesktop;

  const sourceApps: NormalizedApp[] = usingLive
    ? (liveApps ?? []).map((a, idx) => {
        const name = String(a.name || a.displayName || a.appKey || a.key || `Application ${idx + 1}`);
        const locked =
          typeof a.canUninstall === "boolean"
            ? !a.canUninstall
            : !!(a.isSystemComponent || a.hasValidUninstallMechanism === false);
        const iconBase64 =
          typeof a.iconBase64 === "string" && a.iconBase64.startsWith("data:image/") ? a.iconBase64 : null;
        return {
          name,
          publisher: a.publisher?.trim() || "Unavailable",
          version: a.version?.trim() || "Unavailable",
          size: formatAppSize(a),
          type: locked ? "System" : "User",
          appKey: a.appKey || a.key || `${name}-${idx}`,
          installDate: a.installDate?.trim() || "Unavailable",
          installLocation: a.installLocation?.trim() || "Unavailable",
          scope: a.scope?.trim() || "Unavailable",
          uninstallMechanism: a.uninstallMechanism?.trim() || "Unavailable",
          iconBase64,
        };
      })
    : installedApps.map((a) => ({
        ...a,
        appKey: a.name,
        installDate: "20 Dec 2026",
        installLocation: `C:\\Program Files\\${a.name}`,
        scope: "Demo",
        uninstallMechanism: "Simulated",
        iconBase64: null,
      }));

  const eligible = (name: string) => {
    if (usingLive) {
      const app = sourceApps.find((a) => a.name === name);
      return !!app && app.type !== "System";
    }
    return canUninstall(name, state.removedApps);
  };
  // A running job keeps its own list, so the selection survives leaving the page.
  const selected = (busy ? (job.targets ?? []) : picked).filter(eligible);
  const count = selected.length;
  const countLabel = `${count} ${count === 1 ? "application" : "applications"}`;
  const installed = usingLive ? sourceApps : sourceApps.filter((a) => !state.removedApps.includes(a.name));
  const visible = installed.filter(
    (a) =>
      (a.name.toLowerCase().includes(q.toLowerCase()) ||
        a.publisher.toLowerCase().includes(q.toLowerCase())) &&
      (filter === "All" || a.type === filter),
  );
  const selectable = visible.map((a) => a.name).filter(eligible);
  const hidden = selected.filter((name) => !visible.some((a) => a.name === name)).length;
  const info = visible.find((a) => a.name === details);
  const select = (next: string[]) => {
    setPicked(next);
    if (!busy) dismiss("app-uninstall");
  };
  const uninstall: Operation = usingLive
    ? {
        id: "app-uninstall",
        name: count === 1 ? `Uninstall ${selected[0]}` : `Uninstall ${countLabel}`,
        description: "Runs the registered Windows uninstaller for each selected application.",
        risk: "High",
        group: "Applications",
        targets: selected,
        confirmLabel: "Confirm uninstall",
        warning: "Uninstalling removes the selected Windows application(s) using their registered uninstaller.",
        success: `Completed uninstall request for ${countLabel}.`,
        details: [
          ["Applications selected", String(count)],
          ...installed
            .filter((a) => selected.includes(a.name))
            .map((a): [string, string] => [a.name, a.size]),
        ],
      }
    : {
        id: "app-uninstall",
        name: count === 1 ? `Uninstall ${selected[0]}` : `Uninstall ${countLabel}`,
        description: "Removes the selected applications from the demo list only.",
        risk: "High",
        group: "Applications",
        targets: selected,
        confirmLabel: "Confirm uninstall",
        success: `${countLabel} removed from the demo list.`,
        details: [
          ["Applications selected", String(count)],
          ...installed
            .filter((a) => selected.includes(a.name))
            .map((a): [string, string] => [a.name, a.size]),
        ],
      };
  return (
    <Card
      title="Installed applications"
      extra={
        <span className="label-pill">
          {usingLive
            ? `${installed.length} ${installed.length === 1 ? "application" : "applications"}`
            : `${installed.length} demo applications`}
        </span>
      }
    >
      <div className="toolbar apps-toolbar">
        <SearchField value={q} onChange={setQ} placeholder="Search installed applications..." />
        <Choice
          label="Application type"
          value={filter}
          options={["All", "User", "System"]}
          onChange={setFilter}
        />
        <button
          disabled={busy || selectable.length === 0 || selectable.every((name) => selected.includes(name))}
          onClick={() => select([...new Set([...selected, ...selectable])])}
        >
          Select all
        </button>
        <button disabled={busy || !count} onClick={() => select([])}>
          Clear selection
        </button>
        <RunButton
          op={metricOperation("apps-refresh", "Refresh installed applications")}
          label="Refresh"
          onResult={(res) => {
            if (usingLive) applyAppsResponse(res);
          }}
        />
      </div>
      {appsError && (
        <p className="warning" role="status">
          {appsError}
        </p>
      )}
      <Inventory
        headers={["Select", "Application", "Publisher", "Version", "Size", "Type", "Details"]}
        rowKeys={visible.map((a, idx) => a.appKey || `${a.name}-${idx}`)}
        rows={visible.map((a) => {
          const locked = a.type === "System";
          return [
            <input
              key={a.name}
              type="checkbox"
              aria-label={`Select ${a.name}`}
              title={locked ? "Protected system component" : undefined}
              data-protected={locked || undefined}
              disabled={busy || locked}
              checked={selected.includes(a.name)}
              onChange={() =>
                select(
                  selected.includes(a.name)
                    ? selected.filter((name) => name !== a.name)
                    : [...selected, a.name],
                )
              }
            />,
            <span className="app-cell" key={a.name}>
              {usingLive && (
                <span className="app-avatar">
                  {a.iconBase64 ? (
                    <img src={a.iconBase64} alt="" className="app-icon-img" />
                  ) : (
                    <AppWindow size={15} aria-hidden="true" />
                  )}
                </span>
              )}
              {locked && <Lock size={12} aria-hidden="true" />}
              {a.name}
            </span>,
            a.publisher,
            a.version,
            a.size,
            locked ? (
              <span className="label-pill" key={a.name}>
                Protected system
              </span>
            ) : (
              a.type
            ),
            <button key={a.name} onClick={() => setDetails(details === a.name ? "" : a.name)}>
              View details
            </button>,
          ];
        })}
      />
      {usingLive && visible.length === 0 && !appsError && (
        <p className="empty-activity" role="status">
          {loadingApps ? "Scanning Windows Programs & Features…" : "No matching installed applications found."}
        </p>
      )}
      {info && (
        <div className="inline-config">
          <b>{info.name}</b>
          <p>
            {usingLive
              ? `${info.publisher} · Version ${info.version} · Installed ${info.installDate} · Scope: ${info.scope} · Mechanism: ${info.uninstallMechanism} · Path: ${info.installLocation}`
              : `Demo application · Installed 20 Dec 2026 · C:\\Program Files\\${info.name}`}
          </p>
          <button onClick={() => setDetails("")}>Close details</button>
        </div>
      )}
      <div className="selection-bar">
        <div className="selection-summary">
          <b data-testid="selected-count">
            {count ? `${countLabel} selected` : "No applications selected"}
          </b>
          <span>
            {count
              ? `${selected.join(", ")}${hidden ? ` · ${hidden} hidden by filter` : ""}`
              : usingLive
                ? "Select user applications to uninstall them via Windows."
                : "Select user applications to uninstall them from the demo list."}
          </span>
          {busy && count > 0 && (
            <span role="status">
              {usingLive ? "Uninstalling selected Windows applications…" : "Removing selected demo applications…"}
            </span>
          )}
        </div>
        <RunButton
          op={uninstall}
          label="Uninstall"
          payload={{
            appKeys: installed
              .filter((a) => selected.includes(a.name))
              .map((a) => a.appKey || a.name),
            confirmed: true,
          }}
          disabled={!count}
          showResult
          onResult={(res) => {
            if (!usingLive) return;
            const rec = res && typeof res === "object" ? (res as Record<string, unknown>) : null;
            const updatedScan = rec?.["updatedAppsScan"] ?? rec?.["UpdatedAppsScan"];
            if (updatedScan) {
              applyAppsResponse(updatedScan);
            } else {
              void refreshApps();
            }
          }}
          done={() => {
            const names = selected;
            if (!usingLive) {
              update((s) => ({ ...s, removedApps: [...s.removedApps, ...names] }));
            }
            setPicked((current) => current.filter((name) => !names.includes(name)));
            setDetails((current) => (names.includes(current) ? "" : current));
          }}
        />
      </div>
    </Card>
  );
}
