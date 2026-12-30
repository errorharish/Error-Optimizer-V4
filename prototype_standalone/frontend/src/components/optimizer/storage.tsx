import { useCallback, useEffect, useState } from "react";
import { HardDrive } from "lucide-react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { Card, PageHeader } from "./shared";
import { useDemo, RunButton } from "./engine";
import { FileExplorer } from "./file-explorer";
import {
  demoDrives,
  driveStats,
  cleanupCategories,
  categorySize,
  type DemoDrive,
  type Operation,
} from "@/lib/demo";

const capacity = (gb: number) => (gb >= 1000 ? `${(gb / 1000).toFixed(2)} TB` : `${gb.toFixed(1)} GB`);

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 MB";
  const gb = bytes / 1073741824;
  if (gb >= 1) return `${gb.toFixed(2)} GB`;
  const mb = bytes / 1048576;
  if (mb >= 1) return `${mb.toFixed(1)} MB`;
  return `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

interface LiveCleanupCategory {
  id: string;
  name: string;
  description: string;
  detectedBytes: number;
  fileCount: number;
  formattedSize: string;
  applicable: boolean;
}

function pickStr(obj: Record<string, unknown>, ...keys: string[]): string | undefined {
  for (const k of keys) {
    const v = obj[k];
    if (typeof v === "string" && v.trim()) return v;
  }
  return undefined;
}

function pickNum(obj: Record<string, unknown>, ...keys: string[]): number | undefined {
  for (const k of keys) {
    const v = obj[k];
    if (typeof v === "number" && Number.isFinite(v)) return v;
  }
  return undefined;
}

function normalizeDriveRow(r: Record<string, unknown>): DemoDrive & { freeGbExact?: number; usagePctExact?: number } {
  const rawName = pickStr(r, "letter", "Letter", "name", "Name") ?? "C:";
  const letter = rawName.replace(/\\+$/, "").slice(0, 2);
  const totalBytes = pickNum(r, "totalBytes", "TotalBytes");
  const freeBytes = pickNum(r, "freeBytes", "FreeBytes", "availableFreeBytes", "AvailableFreeBytes");
  const totalGbRaw = pickNum(r, "totalGb", "TotalGb");
  const usedGbRaw = pickNum(r, "usedGb", "UsedGb");
  const freeGbRaw = pickNum(r, "freeGb", "FreeGb");
  const total =
    totalGbRaw !== undefined && totalGbRaw > 0
      ? totalGbRaw
      : totalBytes !== undefined && totalBytes > 0
        ? Math.round((totalBytes / 1073741824) * 10) / 10
        : 0;
  const free =
    freeGbRaw !== undefined
      ? freeGbRaw
      : freeBytes !== undefined
        ? Math.round((freeBytes / 1073741824) * 10) / 10
        : 0;
  const used =
    usedGbRaw !== undefined
      ? usedGbRaw
      : totalBytes !== undefined && freeBytes !== undefined
        ? Math.round((Math.max(0, totalBytes - freeBytes) / 1073741824) * 10) / 10
        : Math.max(0, Math.round((total - free) * 10) / 10);
  const pctRaw = pickNum(r, "usagePercentage", "UsagePercentage");
  const pct = pctRaw !== undefined ? Math.round(pctRaw) : total > 0 ? Math.round((used / total) * 100) : 0;
  const healthRaw = pickStr(r, "healthStatus", "HealthStatus");
  const health: "Healthy" | "Check soon" = healthRaw
    ? healthRaw === "EXCELLENT" || healthRaw === "GOOD"
      ? "Healthy"
      : "Check soon"
    : pct >= 85
      ? "Check soon"
      : "Healthy";
  return {
    letter,
    label: pickStr(r, "volumeLabel", "VolumeLabel", "label", "Label") || "Local Disk",
    type: pickStr(r, "driveType", "DriveType") || "Fixed",
    totalGb: total,
    usedGb: used,
    freeGbExact: free,
    usagePctExact: pct,
    health,
    junk: [],
  };
}

const STORAGE_CATEGORY_ID_MAP: Record<string, string[]> = {
  "Temporary files": ["temp-files", "temp-appdata"],
  "Application cache": ["browser-cache", "thumbnail-cache", "shader-cache"],
  "Windows Update cache": ["windows-update-cache", "delivery-opt-cache"],
  "Browser cache": ["browser-cache"],
  "Thumbnail cache": ["thumbnail-cache"],
  "Crash dumps": ["crash-dumps"],
  "Log files": ["log-files"],
};

function mapStorageCategoryIds(labels: string[]): string[] {
  const ids = labels.flatMap((label) => {
    const mapped = STORAGE_CATEGORY_ID_MAP[label];
    if (mapped) return mapped;
    const lower = label.toLowerCase();
    if (lower.includes("update")) return ["windows-update-cache", "delivery-opt-cache"];
    if (lower.includes("temp")) return ["temp-files", "temp-appdata"];
    if (lower.includes("browser")) return ["browser-cache"];
    if (lower.includes("thumb")) return ["thumbnail-cache"];
    if (lower.includes("shader") || lower.includes("gpu")) return ["shader-cache"];
    if (lower.includes("crash") || lower.includes("dump")) return ["crash-dumps"];
    if (lower.includes("log")) return ["log-files"];
    if (lower.includes("cache")) return ["browser-cache", "thumbnail-cache"];
    return [label];
  });
  return Array.from(new Set(ids));
}

function DriveCard({
  drive,
  cleaned,
  deleted,
  isLive,
}: {
  drive: DemoDrive & { freeGbExact?: number; usagePctExact?: number };
  cleaned: string[] | undefined;
  deleted: string[];
  isLive?: boolean;
}) {
  const stats = isLive
    ? {
        total: drive.totalGb,
        used: drive.usedGb,
        free: drive.freeGbExact ?? Math.max(0, drive.totalGb - drive.usedGb),
        percent:
          drive.usagePctExact ??
          (drive.totalGb > 0 ? Math.round((drive.usedGb / drive.totalGb) * 100) : 0),
      }
    : driveStats(drive, cleaned, deleted);
  const { total, used, free, percent } = stats;
  return (
    <section className="drive-card" aria-label={`Drive ${drive.letter}`}>
      <header>
        <HardDrive size={18} aria-hidden="true" />
        <div>
          <h2>
            {drive.letter} {drive.label}
          </h2>
          <small>{drive.type}</small>
        </div>
        <span className={`risk ${drive.health === "Healthy" ? "risk-low" : "risk-medium"}`}>
          {drive.health}
        </span>
      </header>
      <div
        className={`drive-bar ${percent >= 85 ? "full" : ""}`}
        role="img"
        aria-label={`${percent}% used`}
      >
        <span style={{ width: `${percent}%` }} />
      </div>
      <dl>
        <div>
          <dt>Total</dt>
          <dd>{capacity(total)}</dd>
        </div>
        <div>
          <dt>Used</dt>
          <dd>{used.toFixed(1)} GB</dd>
        </div>
        <div>
          <dt>Free</dt>
          <dd>{free.toFixed(1)} GB</dd>
        </div>
        <div>
          <dt>Usage</dt>
          <dd>{percent}%</dd>
        </div>
      </dl>
    </section>
  );
}

export function Storage() {
  const { state, update, dismiss, jobs, desktop } = useDemo();
  const [categories, setCategories] = useState<string[]>(["Temporary files", "Application cache"]);
  const [liveDrives, setLiveDrives] = useState<Array<DemoDrive & { freeGbExact?: number; usagePctExact?: number }> | null>(null);
  const [liveCategories, setLiveCategories] = useState<LiveCleanupCategory[] | null>(null);
  const [scanning, setScanning] = useState(false);
  const [scanError, setScanError] = useState<string | null>(null);
  const [lastReclaimed, setLastReclaimed] = useState<string | null>(null);

  const refreshLiveStorage = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setScanning(true);
    setScanError(null);
    try {
      const [drivesRes, catsRes] = await Promise.allSettled([
        sendHostRequest<Array<Record<string, unknown>>>("storage:drives"),
        sendHostRequest<unknown>("storage:scan-cleanup", undefined, 30000),
      ]);

      if (drivesRes.status === "fulfilled" && Array.isArray(drivesRes.value)) {
        setLiveDrives(drivesRes.value.map(normalizeDriveRow));
      }

      if (catsRes.status === "fulfilled") {
        const raw = catsRes.value;
        const rawObj = raw && typeof raw === "object" && !Array.isArray(raw) ? (raw as Record<string, unknown>) : null;
        const rawList = Array.isArray(raw)
          ? raw
          : ((rawObj?.["categories"] ?? rawObj?.["Categories"] ?? []) as Array<Record<string, unknown>>);

        if (drivesRes.status !== "fulfilled" && rawObj) {
          const embeddedDrives = rawObj["drives"] ?? rawObj["Drives"];
          if (Array.isArray(embeddedDrives)) {
            setLiveDrives((embeddedDrives as Array<Record<string, unknown>>).map(normalizeDriveRow));
          }
        }

        const mapped: LiveCleanupCategory[] = rawList
          .filter((c): c is Record<string, unknown> => !!c && typeof c === "object")
          .map((c) => {
            const id = pickStr(c, "id", "Id") ?? "";
            const appRaw = c["applicability"] ?? c["Applicability"] ?? "0";
            const appStr = String(appRaw).toLowerCase();
            const applicable = appStr === "0" || appStr === "applicable" || appStr === "";
            const bytes = pickNum(c, "detectedBytes", "DetectedBytes") ?? 0;
            const fileCount = pickNum(c, "fileCount", "FileCount") ?? 0;
            return {
              id,
              name: pickStr(c, "name", "Name") ?? id,
              description: pickStr(c, "description", "Description") ?? "",
              detectedBytes: bytes,
              fileCount,
              formattedSize: pickStr(c, "formattedSize", "FormattedSize") ?? formatBytes(bytes),
              applicable,
            };
          })
          .filter((c) => c.id.length > 0);

        setLiveCategories(mapped);
        setCategories((prev) => {
          const valid = prev.filter((id) => mapped.some((m) => m.id === id && m.applicable));
          if (valid.length > 0) return valid;
          return mapped.filter((m) => m.applicable && m.detectedBytes > 0).map((m) => m.id);
        });
      } else if (catsRes.status === "rejected") {
        setScanError(catsRes.reason instanceof Error ? catsRes.reason.message : "Storage scan failed.");
      }
    } finally {
      setScanning(false);
    }
  }, [desktop.isDesktop]);

  useEffect(() => {
    void refreshLiveStorage();
  }, [refreshLiveStorage]);

  const usingLive = desktop.isDesktop;
  const drives = usingLive ? (liveDrives ?? []) : demoDrives;

  const job = jobs["storage-clean"];
  const busy = job?.status === "running";
  const wanted = busy ? (job.targets ?? []) : categories;

  const liveSelected = (liveCategories ?? []).filter((c) => wanted.includes(c.id));
  const liveRecoverableBytes = liveSelected.reduce((sum, c) => sum + c.detectedBytes, 0);
  const liveTargetIds = usingLive ? liveSelected.map((c) => c.id) : mapStorageCategoryIds(wanted);

  const pendingDemo = wanted.filter((c) => !state.cleanedCategories.includes(c));
  const demoRecoverable = wanted.reduce((sum, c) => sum + categorySize(c), 0);

  const select = (next: string[]) => {
    setCategories(next);
    setLastReclaimed(null);
    if (!busy) dismiss("storage-clean");
  };

  const op: Operation = usingLive
    ? {
        id: "storage-clean",
        name: "Storage cleanup",
        description: `Clean ${liveSelected.length} selected storage ${
          liveSelected.length === 1 ? "category" : "categories"
        } using Windows StorageCleanerEngine.`,
        risk: "Medium",
        group: "Storage",
        targets: liveTargetIds,
        confirmLabel: "Confirm cleanup",
        warning: "Cleaned temporary and cache files cannot be recovered.",
        success: "Cleanup complete. Rescanned remaining storage.",
        details: liveSelected.map((c): [string, string] => [c.name, c.formattedSize]),
      }
    : {
        id: "storage-clean",
        name: "Storage cleanup",
        description: `Clean ${wanted.length} selected ${
          wanted.length === 1 ? "category" : "categories"
        } from the demo inventory.`,
        risk: "Medium",
        group: "Storage",
        targets: wanted,
        confirmLabel: "Confirm cleanup",
        warning: "On a real PC, cleaned files cannot be recovered.",
        success: demoRecoverable
          ? `${demoRecoverable.toFixed(1)} GB freed (simulated). Your PC was not modified.`
          : "The selected categories were already clean.",
        details: wanted.map((c): [string, string] => [c, `${categorySize(c).toFixed(1)} GB`]),
      };

  return (
    <>
      <PageHeader
        title="Storage Optimizer"
        subtitle="Make room for what matters. Keep your storage in shape."
      >
        {usingLive && (
          <button onClick={() => void refreshLiveStorage()} disabled={scanning || busy}>
            {scanning ? "Scanning…" : "Rescan"}
          </button>
        )}
      </PageHeader>
      <div className="section-label">
        Local Storage Drives
        <span>
          {drives.length} {drives.length === 1 ? "drive" : "drives"}
        </span>
      </div>
      <div className="drive-grid">
        {drives.map((d) => (
          <DriveCard
            key={d.letter}
            drive={d}
            isLive={usingLive}
            cleaned={usingLive ? undefined : state.cleanedDrives[d.letter]}
            deleted={usingLive ? [] : state.deletedFiles}
          />
        ))}
        {usingLive && !drives.length && (
          <div className="empty-activity">
            {scanning ? "Detecting local Windows drives…" : "No local drives reported by backend."}
          </div>
        )}
      </div>
      <Card
        title="Storage optimizations"
        extra={
          <span className="label-pill" data-testid="cleanup-target">
            {usingLive ? liveSelected.length : categories.length}{" "}
            {(usingLive ? liveSelected.length : categories.length) === 1 ? "category" : "categories"} selected
          </span>
        }
      >
        <div className="cleanup-options" role="group" aria-label="Cleanup categories">
          {usingLive ? (
            (liveCategories ?? []).length > 0 ? (
              (liveCategories ?? []).map((c) => (
                <label className="check-label" key={c.id}>
                  <input
                    type="checkbox"
                    aria-label={c.name}
                    disabled={busy || !c.applicable}
                    checked={categories.includes(c.id)}
                    onChange={() =>
                      select(
                        categories.includes(c.id)
                          ? categories.filter((v) => v !== c.id)
                          : [...categories, c.id],
                      )
                    }
                  />
                  <span>{c.name}</span>
                  <small>
                    {!c.applicable
                      ? "Unavailable"
                      : `${c.formattedSize} · ${c.fileCount} ${c.fileCount === 1 ? "file" : "files"}`}
                  </small>
                </label>
              ))
            ) : (
              <p className="muted">
                {scanError ?? (scanning ? "Scanning Windows cleanup categories…" : "No cleanup categories returned.")}
              </p>
            )
          ) : (
            cleanupCategories.map((c) => {
              const cleaned = state.cleanedCategories.includes(c);
              return (
                <label className="check-label" key={c}>
                  <input
                    type="checkbox"
                    aria-label={c}
                    disabled={busy}
                    checked={categories.includes(c)}
                    onChange={() =>
                      select(
                        categories.includes(c)
                          ? categories.filter((v) => v !== c)
                          : [...categories, c],
                      )
                    }
                  />
                  <span>{c}</span>
                  <small>{cleaned ? "Cleaned" : `${categorySize(c).toFixed(1)} GB`}</small>
                </label>
              );
            })
          )}
        </div>
        <div className="toolbar bottom-toolbar">
          <div className="cleanup-status muted" data-testid="cleanup-status">
            {busy ? (
              <span role="status">
                {usingLive ? "Cleaning selected Windows categories…" : "Cleaning selected demo categories…"}
              </span>
            ) : job?.status === "failed" ? (
              <span className="warning">{job.detail}</span>
            ) : usingLive && lastReclaimed ? (
              <span className="green">{lastReclaimed}</span>
            ) : job?.status === "completed" ? (
              job.note
            ) : usingLive ? (
              scanError ? (
                <span className="warning">{scanError}</span>
              ) : scanning ? (
                "Scanning eligible cleanup items…"
              ) : liveSelected.length ? (
                `${formatBytes(liveRecoverableBytes)} recoverable`
              ) : (
                "Select at least one category to clean."
              )
            ) : pendingDemo.length ? (
              `${demoRecoverable.toFixed(1)} GB recoverable`
            ) : categories.length ? (
              "The selected categories are already clean."
            ) : (
              "Select at least one category to clean."
            )}
          </div>
          <RunButton
            op={op}
            label="Clean selected"
            payload={{
              categoryIds: liveTargetIds,
              categories: liveTargetIds,
            }}
            disabled={
              usingLive
                ? scanning || liveSelected.length === 0
                : !categories.length || !pendingDemo.length
            }
            onResult={(res) => {
              if (!usingLive) return;
              const rec = (res && typeof res === "object" ? res : {}) as Record<string, unknown>;
              const reclaimed =
                pickNum(rec, "bytesReclaimed", "BytesReclaimed", "reclaimedBytes", "ReclaimedBytes") ?? 0;
              const removed = pickNum(rec, "filesRemoved", "FilesRemoved") ?? 0;
              const msg = pickStr(rec, "summaryMessage", "SummaryMessage", "message", "Message") ?? "";
              setLastReclaimed(
                reclaimed > 0 || removed > 0
                  ? `Reclaimed ${formatBytes(reclaimed)} (${removed} ${removed === 1 ? "file" : "files"}). Rescanning…`
                  : msg || "Cleanup complete.",
              );
              void refreshLiveStorage();
            }}
            done={() => {
              if (usingLive) return;
              update((s) => ({
                ...s,
                cleanedCategories: [...new Set([...s.cleanedCategories, ...categories])],
              }));
            }}
          />
        </div>
      </Card>
      <FileExplorer />
    </>
  );
}
