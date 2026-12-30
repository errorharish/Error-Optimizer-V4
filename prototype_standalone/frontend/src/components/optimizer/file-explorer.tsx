import { useCallback, useEffect, useState } from "react";
import { getRouteApi } from "@tanstack/react-router";
import { ArrowDown, ArrowUp, ArrowUpDown, File, Folder } from "lucide-react";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { Card, Choice, SearchField } from "./shared";
import { useDemo, RunButton } from "./engine";
import {
  demoDrives,
  fileTypes,
  fileSortKeys,
  availableFiles,
  queryFiles,
  totalSizeMb,
  formatSize,
  type DemoFile,
  type FileSortKey,
  type Operation,
} from "@/lib/demo";

const allDrives = "All Drives";
const allFiles = "All Files";
const columns: { key: FileSortKey | null; label: string }[] = [
  { key: "name", label: "File Name" },
  { key: "type", label: "Type" },
  { key: null, label: "Drive" },
  { key: null, label: "Folder Path" },
  { key: "size", label: "Size" },
  { key: "modified", label: "Modified Date" },
];
const dateFormat = new Intl.DateTimeFormat("en-GB", {
  day: "2-digit",
  month: "short",
  year: "numeric",
  timeZone: "UTC",
});
const plural = (n: number) => `${n} ${n === 1 ? "file" : "files"}`;

function formatModified(raw: string): string {
  const d = new Date(raw);
  return Number.isNaN(d.getTime()) ? "—" : dateFormat.format(d);
}

export function FileExplorer() {
  const { state, update, dismiss, jobs, desktop } = useDemo();
  const route = getRouteApi("/storage");
  const search = route.useSearch();
  const navigate = route.useNavigate();
  const [picked, setPicked] = useState<string[]>([]);
  const [liveFiles, setLiveFiles] = useState<DemoFile[] | null>(null);
  const [liveDrives, setLiveDrives] = useState<Array<{ letter: string; label: string }> | null>(null);
  const [scanning, setScanning] = useState(false);

  const driveList =
    desktop.isDesktop && liveDrives && liveDrives.length > 0
      ? liveDrives
      : demoDrives.map((d) => ({ letter: d.letter, label: d.label }));
  const driveName = (letter: string) => {
    const d = driveList.find((item) => item.letter === letter);
    return d ? `${d.letter} ${d.label}` : allDrives;
  };
  const drive = driveList.find((d) => d.letter === search.drive)?.letter ?? "";

  useEffect(() => {
    if (!desktop.isDesktop) return;
    let cancelled = false;
    sendHostRequest<Array<{ letter?: string; name?: string; volumeLabel?: string; label?: string }>>(
      "storage:drives",
    )
      .then((rows) => {
        if (cancelled || !Array.isArray(rows) || rows.length === 0) return;
        setLiveDrives(
          rows.map((r) => ({
            letter: (r.letter ?? r.name ?? "C:").replace(/\\+$/, "").slice(0, 2),
            label: r.volumeLabel || r.label || "Local Disk",
          })),
        );
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [desktop.isDesktop]);

  const scanFiles = useCallback(async () => {
    if (!desktop.isDesktop) return;
    setScanning(true);
    try {
      const targetDrive = drive ? `${drive}\\` : "C:\\";
      const rows = await sendHostRequest<Array<Record<string, unknown>>>(
        "storage:scan-large",
        {
          drive: targetDrive,
          driveLetter: targetDrive.replace(/[:\\]+$/, ""),
          minSizeMb: 10,
        },
        45000,
      );
      if (!Array.isArray(rows)) {
        setLiveFiles([]);
        return;
      }
      setLiveFiles(
        rows.map((r) => {
          const fullPath = String(
            r["fullPath"] ?? r["FullPath"] ?? r["path"] ?? r["fileName"] ?? r["FileName"] ?? r["name"] ?? "",
          );
          const parts = fullPath.split("\\");
          const fileName = String(
            r["fileName"] ?? r["FileName"] ?? r["name"] ?? parts[parts.length - 1] ?? fullPath,
          );
          const rawExt = String(
            r["extension"] ?? r["Extension"] ?? (fileName.includes(".") ? fileName.split(".").pop() ?? "" : ""),
          ).toLowerCase();
          const ext = rawExt && !rawExt.startsWith(".") ? `.${rawExt}` : rawExt;
          const category: DemoFile["category"] = [".mp4", ".mkv", ".mov", ".avi"].includes(ext)
            ? "video"
            : [".mp3", ".wav", ".flac"].includes(ext)
              ? "audio"
              : [".png", ".jpg", ".jpeg", ".webp"].includes(ext)
                ? "image"
                : [".zip", ".rar", ".7z", ".iso"].includes(ext)
                  ? "archive"
                  : [".exe", ".msi"].includes(ext)
                    ? "executable"
                    : ext === ".dll"
                      ? "library"
                      : [".pdf", ".txt", ".log", ".docx"].includes(ext)
                        ? "document"
                        : "other";
          const folderPath = parts.length > 1 ? parts.slice(0, -1).join("\\") : `${fullPath.slice(0, 2) || "C:"}\\`;
          const sizeBytes = Number(r["sizeBytes"] ?? r["SizeBytes"] ?? 0);
          const sizeMbRaw = Number(r["sizeMb"] ?? r["SizeMb"] ?? 0);
          return {
            id: fullPath,
            name: fileName,
            extension: ext,
            category,
            drive: String(r["driveLetter"] ?? r["DriveLetter"] ?? fullPath.slice(0, 2) ?? "C:").replace(/\\+$/, ""),
            folder: folderPath,
            sizeMb: sizeMbRaw > 0 ? Math.round(sizeMbRaw) : Math.max(1, Math.round(sizeBytes / 1048576)),
            modified: String(r["lastModified"] ?? r["LastModified"] ?? ""),
            inUse: !!(r["inUse"] ?? r["InUse"]),
          };
        }),
      );
    } catch {
      setLiveFiles([]);
    } finally {
      setScanning(false);
    }
  }, [desktop.isDesktop, drive]);

  useEffect(() => {
    void scanFiles();
  }, [scanFiles]);
  const type = fileTypes.find((t) => t.id === search.type);
  const sort = fileSortKeys.find((key) => key === search.sort) ?? "name";
  const descending = search.dir === "desc";
  const q = search.q ?? "";
  // Empty values are left out of the address.
  const setSearch = (changes: Record<string, string>) =>
    navigate({
      search: (prev) =>
        Object.fromEntries(Object.entries({ ...prev, ...changes }).filter(([, value]) => value)),
      replace: true,
    });

  const inventory = desktop.isDesktop
    ? (liveFiles ?? []).filter((f) => !state.deletedFiles.includes(f.id))
    : availableFiles(state.deletedFiles);
  const visible = queryFiles(inventory, {
    drive,
    category: type?.id ?? "",
    search: q,
    sort,
    descending,
  });

  const job = jobs["file-delete"];
  const busy = job?.status === "running";
  // A running deletion keeps its own targets, so they survive leaving the page.
  const wanted = busy ? (job.targets ?? []) : picked;
  const selected = inventory.filter((f) => wanted.includes(f.id));
  const selectedIds = selected.map((f) => f.id);
  const count = selected.length;
  const size = formatSize(totalSizeMb(selected));
  const hidden = selected.filter((f) => !visible.some((v) => v.id === f.id)).length;
  const deletable = selected.filter((f) => !f.inUse);
  const skipped = selected.filter((f) => f.inUse);

  const select = (next: string[]) => {
    setPicked(next);
    if (!busy) dismiss("file-delete");
  };
  const toggle = (file: DemoFile) =>
    select(
      selectedIds.includes(file.id)
        ? selectedIds.filter((id) => id !== file.id)
        : [...selectedIds, file.id],
    );

  const remove: Operation = desktop.isDesktop
    ? {
        id: "file-delete",
        name: `Delete ${plural(count)}`,
        description: "Move selected files to the Windows Recycle Bin via StorageCleanerEngine.",
        risk: "High",
        group: "Storage",
        targets: selectedIds,
        danger: true,
        confirmLabel: "Confirm Delete",
        warning: "Selected files will be moved to the Windows Recycle Bin if eligible.",
        success: `Deleted ${plural(deletable.length)}.`,
        details: [
          ["Files selected", String(count)],
          ["Total size", size],
          ...selected.map((f): [string, string] => [
            `${f.drive} ${f.name}`,
            f.inUse ? "In use" : formatSize(f.sizeMb),
          ]),
        ],
      }
    : {
        id: "file-delete",
        name: `Delete ${plural(count)}`,
        description: "Removes the selected records from the demo file list only.",
        risk: "High",
        group: "Storage",
        targets: selectedIds,
        danger: true,
        confirmLabel: "Confirm Delete",
        warning:
          "Simulated deletion: no files on your PC are touched. On a real PC, deleted files may not be recoverable.",
        success: skipped.length
          ? `Deleted ${plural(deletable.length)} (${formatSize(totalSizeMb(deletable))}). Skipped ${plural(skipped.length)} in use.`
          : `Deleted ${plural(count)} (${size}). Demo only, PC unchanged.`,
        details: [
          ["Files selected", String(count)],
          ["Total size", size],
          ...(skipped.length
            ? [["In use, will be skipped", String(skipped.length)] as [string, string]]
            : []),
          ...selected.map((f): [string, string] => [
            `${f.drive} ${f.name}`,
            f.inUse ? "In use" : formatSize(f.sizeMb),
          ]),
        ],
      };

  return (
    <Card
      title="Full File Explorer"
      className="file-explorer"
      icon={<Folder size={18} />}
      extra={
        <span className="label-pill">
          {desktop.isDesktop ? (scanning ? "Scanning…" : "Live Windows files") : "Simulated files"}
        </span>
      }
    >
      <div className="toolbar file-toolbar">
        <Choice
          label="Drive filter"
          value={drive ? driveName(drive) : allDrives}
          options={[allDrives, ...driveList.map((d) => driveName(d.letter))]}
          onChange={(value) =>
            setSearch({
              drive: driveList.find((d) => driveName(d.letter) === value)?.letter ?? "",
            })
          }
        />
        <Choice
          label="File type filter"
          value={type?.filter ?? allFiles}
          options={[allFiles, ...fileTypes.map((t) => t.filter)]}
          onChange={(value) =>
            setSearch({ type: fileTypes.find((t) => t.filter === value)?.id ?? "" })
          }
        />
        <SearchField
          value={q}
          onChange={(value) => setSearch({ q: value })}
          placeholder="Search Files..."
        />
        <button
          disabled={busy || visible.every((f) => selectedIds.includes(f.id))}
          onClick={() => select([...new Set([...selectedIds, ...visible.map((f) => f.id)])])}
        >
          Select All Visible
        </button>
        <button disabled={busy || !count} onClick={() => select([])}>
          Clear Selection
        </button>
      </div>
      <p className="file-count" data-testid="file-count">
        {plural(visible.length)} matching · {formatSize(totalSizeMb(visible))}
      </p>
      <div className="file-table">
        <table>
          <thead>
            <tr>
              <th>
                <span className="sr-only">Select</span>
              </th>
              {columns.map(({ key, label }) => (
                <th
                  key={label}
                  {...(key === sort
                    ? { "aria-sort": descending ? "descending" : "ascending" }
                    : {})}
                >
                  {key ? (
                    <button
                      className="sort-button"
                      onClick={() =>
                        setSearch({
                          sort: key,
                          dir: key === sort && !descending ? "desc" : "",
                        })
                      }
                    >
                      {label}
                      {key !== sort ? (
                        <ArrowUpDown size={11} aria-hidden="true" />
                      ) : descending ? (
                        <ArrowDown size={11} aria-hidden="true" />
                      ) : (
                        <ArrowUp size={11} aria-hidden="true" />
                      )}
                    </button>
                  ) : (
                    label
                  )}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {visible.map((f) => {
              const checked = selectedIds.includes(f.id);
              return (
                <tr key={f.id} className={checked ? "selected" : ""}>
                  <td>
                    <input
                      type="checkbox"
                      aria-label={`Select file ${f.name}`}
                      disabled={busy}
                      checked={checked}
                      onChange={() => toggle(f)}
                    />
                  </td>
                  <td title={f.name}>
                    <span className="file-cell">
                      <File size={14} aria-hidden="true" />
                      <span>{f.name}</span>
                      {f.inUse && <small>In use</small>}
                    </span>
                  </td>
                  <td>{fileTypes.find((t) => t.id === f.category)?.label}</td>
                  <td>{f.drive}</td>
                  <td title={f.folder}>{f.folder}</td>
                  <td>{formatSize(f.sizeMb)}</td>
                  <td>{formatModified(f.modified)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
        {!visible.length && <div className="empty-activity">No files match these filters.</div>}
      </div>
      <div className="selection-bar file-actions">
        <div className="selection-summary">
          <b data-testid="file-selection">
            {count ? `${plural(count)} selected · ${size}` : "No files selected"}
          </b>
          <div className="file-status" data-testid="file-status">
            {busy && count > 0 ? (
              <span>{desktop.isDesktop ? "Deleting selected files…" : "Deleting selected demo files…"}</span>
            ) : job?.status === "completed" ? (
              <span className="green">{job.note}</span>
            ) : job?.status === "failed" ? (
              <span className="warning">{job.detail}</span>
            ) : (
              <span>
                {!count
                  ? desktop.isDesktop
                    ? "Select files above to move them to the Recycle Bin."
                    : "Tick files to delete them from the demo list."
                  : hidden
                    ? `${hidden} selected ${hidden === 1 ? "file is" : "files are"} hidden by the filters.`
                    : "All selected files are shown above."}
              </span>
            )}
          </div>
        </div>
        <div className="danger-action">
          <RunButton
            op={remove}
            label="Delete Selected"
            payload={{ paths: deletable.map((f) => f.id) }}
            disabled={!count}
            done={() => {
              const ids = deletable.map((f) => f.id);
              update((s) => ({ ...s, deletedFiles: [...s.deletedFiles, ...ids] }));
              setPicked([]);
              if (desktop.isDesktop) void scanFiles();
            }}
          />
        </div>
      </div>
    </Card>
  );
}
