export type Risk = "Low" | "Medium" | "High";
export interface Operation {
  id: string;
  name: string;
  description: string;
  risk: Risk;
  group: string;
  dependencies?: string[];
  eligible?: boolean;
  /** Shown instead of the generic message when `eligible` is false. */
  ineligibleReason?: string;
  /** Short result shown after a successful run. */
  success?: string;
  /** Label/value rows listed in the confirmation dialog. */
  details?: [string, string][];
  confirmLabel?: string;
  /** Replaces the generic risk warning in the confirmation dialog. */
  warning?: string;
  /** Names the run acts on, checked again by the safety rules. */
  targets?: string[];
  /** Styles the confirmation button as destructive. */
  danger?: boolean;
}
export interface Activity {
  id: string;
  name: string;
  time: string;
  status: "Completed" | "Failed" | "Running";
  detail: string;
}
export interface BackupRecord {
  id: string;
  name: string;
  time: string;
  type: string;
  snapshot: Record<string, boolean>;
  configuration?: ReturnType<typeof configurationSnapshot>;
}
export interface DemoState {
  settings: Record<string, boolean>;
  startup: Record<string, boolean>;
  registry: Record<string, string>;
  packages: Record<string, string>;
  backups: BackupRecord[];
  activity: Activity[];
  auto: {
    enabled: boolean;
    paused: boolean;
    interval: number;
    profile: string;
    tasks: string[];
    last: string;
    next: string;
  };
  power: string;
  score: number;
  /** Latest simulated system health report. */
  health: HealthReport;
  /** Cleanup categories already applied, per drive letter. */
  cleanedDrives: Record<string, string[]>;
  removedApps: string[];
  /** IDs of demo files the user has deleted. */
  deletedFiles: string[];
  /** Seconds between scheduled process scans. */
  scanInterval: number;
  lastProcessScan: string;
  monitorMode: MonitorMode;
  /** Eligible applications the user has excluded from process monitoring. */
  unmonitoredApps: string[];
  /** Demo processes closed by a simulated cleanup. */
  closedProcesses: string[];
  /** Workload filter on AI Optimization: a profile id or "all". */
  workloadProfile: string;
  customApps: WorkloadApp[];
  optimizedApps: string[];
  lastWorkloadScan: string;
  /** Demo apps launched from the workload inventory. */
  runningApps: string[];
  /** Apps that were running at the last scan, used while auto detection is off. */
  scannedApps: string[];
  /** Demo power plans the user created. */
  customPlans: CustomPlan[];
  /** Cleanup categories already applied, independent of any drive. */
  cleanedCategories: string[];
  /** Emulator the demo ADB connection points to. */
  connectedEmulator: string;
}
export interface HealthCategory {
  id: string;
  name: string;
  score: number;
}
export interface HealthReport {
  revision: number;
  overall: number;
  categories: HealthCategory[];
  lastScan: string;
}
const healthBases = [
  { id: "os", name: "Operating System Health", base: 96, spread: 5 },
  { id: "storage", name: "Storage Health", base: 91, spread: 7 },
  { id: "memory", name: "Memory Stability", base: 89, spread: 6 },
  { id: "security", name: "Security Status", base: 94, spread: 4 },
  { id: "drivers", name: "Driver Compatibility", base: 88, spread: 8 },
];
function healthNoise(revision: number, index: number): number {
  const value = Math.sin((revision + 1) * 12.9898 + index * 78.233) * 43758.5453;
  return value - Math.floor(value);
}
/** Creates bounded, repeatable demo scores; the overall score is the category average. */
export function createHealthReport(revision = 0, lastScan = ""): HealthReport {
  const categories = healthBases.map((category, index) => ({
    id: category.id,
    name: category.name,
    score: Math.max(
      68,
      Math.min(
        99,
        category.base + Math.round((healthNoise(revision, index) - 0.5) * category.spread),
      ),
    ),
  }));
  const overall = Math.round(
    categories.reduce((total, category) => total + category.score, 0) / categories.length,
  );
  return { revision, overall, categories, lastScan };
}

export interface TelemetrySeries {
  value: number;
  history: number[];
}
export type TelemetryMetric =
  "cpu" | "memory" | "gpu" | "storage" | "cpuTemperature" | "gpuTemperature" | "storageTemperature";
export type TelemetryState = Record<TelemetryMetric, TelemetrySeries>;
function telemetrySeries(value: number, spread: number, min: number, max: number): TelemetrySeries {
  const history = Array.from({ length: 24 }, (_, index) =>
    Math.max(min, Math.min(max, Math.round((value + Math.sin(index * 0.65) * spread) * 10) / 10)),
  );
  history[history.length - 1] = value;
  return { value, history };
}
/** Initial values are deterministic; later samples are produced by one shared client timer. */
export function createTelemetry(): TelemetryState {
  return {
    cpu: telemetrySeries(24, 7, 8, 88),
    memory: telemetrySeries(10.2, 1, 7, 25),
    gpu: telemetrySeries(18, 6, 4, 92),
    storage: telemetrySeries(14, 5, 2, 75),
    cpuTemperature: telemetrySeries(48, 3, 38, 72),
    gpuTemperature: telemetrySeries(42, 2, 35, 68),
    storageTemperature: telemetrySeries(36, 2, 30, 55),
  };
}
function advanceTelemetrySeries(
  series: TelemetrySeries,
  baseline: number,
  min: number,
  max: number,
  step: number,
): TelemetrySeries {
  const drift = (Math.random() - 0.5) * step;
  const pull = (baseline - series.value) * 0.08;
  const value = Math.round(Math.max(min, Math.min(max, series.value + drift + pull)) * 10) / 10;
  return { value, history: [...series.history.slice(1), value] };
}
/** A smooth bounded random walk keeps every graph and its current label on the same sample. */
export function advanceTelemetry(state: TelemetryState): TelemetryState {
  return {
    cpu: advanceTelemetrySeries(state.cpu, 28, 8, 88, 5),
    memory: advanceTelemetrySeries(state.memory, 10.5, 7, 25, 0.6),
    gpu: advanceTelemetrySeries(state.gpu, 22, 4, 92, 5),
    storage: advanceTelemetrySeries(state.storage, 16, 2, 75, 4),
    cpuTemperature: advanceTelemetrySeries(state.cpuTemperature, 48, 38, 72, 1.2),
    gpuTemperature: advanceTelemetrySeries(state.gpuTemperature, 42, 35, 68, 1),
    storageTemperature: advanceTelemetrySeries(state.storageTemperature, 36, 30, 55, 0.8),
  };
}

export const initialState: DemoState = {
  settings: {
    "Animations & Motions": true,
    "Confirm Medium Risk": true,
    "Confirm High Risk": true,
    "Automatic Transactional Backup": true,
    "Emulator Debloater Safe Mode Only": true,
    "Allow Emulator Advanced Uninstall": false,
    workloadAuto: true,
    aiPowerEngine: true,
    aiProcessEngine: true,
    startupScan: true,
  },
  startup: {
    Discord: true,
    Spotify: true,
    "Microsoft OneDrive": true,
    Steam: false,
    "Windows Security": true,
    "Realtek Audio Service": true,
  },
  registry: {},
  packages: {},
  backups: [],
  activity: [],
  auto: {
    enabled: false,
    paused: false,
    interval: 60,
    profile: "Balanced",
    tasks: ["Memory Cleanup", "Temporary File Cleanup", "Cache Cleanup"],
    last: "",
    next: "",
  },
  power: "Balanced",
  score: 86,
  health: createHealthReport(0),
  cleanedDrives: {},
  removedApps: [],
  deletedFiles: [],
  scanInterval: 60,
  lastProcessScan: "",
  monitorMode: "standard",
  unmonitoredApps: [],
  closedProcesses: [],
  workloadProfile: "all",
  customApps: [],
  optimizedApps: [],
  lastWorkloadScan: "",
  runningApps: [],
  scannedApps: [],
  customPlans: [],
  cleanedCategories: [],
  connectedEmulator: "",
};
export function validateOperation(op: Operation, state: DemoState): string | null {
  if (op.eligible === false)
    return (
      op.ineligibleReason ?? "This operation is not eligible in the current demo configuration."
    );
  if (op.dependencies?.includes("device") && !state.settings["deviceConnected"])
    return "Connect a demo emulator before running this operation.";
  if (
    op.id === "bulk-uninstall" &&
    (state.settings["Emulator Debloater Safe Mode Only"] ||
      !state.settings["Allow Emulator Advanced Uninstall"])
  )
    return "Advanced uninstall is locked. Change Safety & Recovery settings to allow it.";
  if (op.id === "app-uninstall") {
    if (!op.targets?.length) return "Select at least one user application.";
    if (!op.targets.every((name) => canUninstall(name, state.removedApps)))
      return "Protected or missing applications cannot be uninstalled.";
  }
  if (op.id === "storage-clean") {
    if (!op.targets?.length) return "Select at least one cleanup category.";
    if (!op.targets.every((name) => cleanupCategories.includes(name)))
      return "That cleanup category is not available.";
  }
  if (op.id === "file-delete") {
    if (!op.targets?.length) return "Select at least one file to delete.";
    const present = availableFiles(state.deletedFiles).filter((f) => op.targets?.includes(f.id));
    if (present.length !== op.targets.length) return "Some selected files no longer exist.";
    if (present.every((f) => f.inUse))
      return "Nothing was deleted. The selected files are in use (simulated).";
  }
  if (op.id === "process-clean") {
    const candidates = cleanupCandidates(state);
    if (!op.targets?.length) return "No applications are eligible for cleanup.";
    if (!op.targets.every((name) => candidates.includes(name)))
      return "Nothing was closed. A selected app is now protected or no longer eligible.";
  }
  if (op.id === "workload-optimize" || op.id.startsWith("workload-optimize:")) {
    const targets = op.targets ?? [];
    if (!targets.length) return "No running workload detected.";
    const missing = targets.find((t) => !detectedWorkloads(state).some((a) => a.name === t));
    if (missing) return `${missing} is not detected as running. Launch it or rescan.`;
  }
  if (op.id === "verify-plan" && state.power !== op.targets?.[0])
    return "The active plan changed. Verify it again.";
  if (op.id === "create-plan") {
    const name = op.targets?.[0]?.trim();
    if (!name) return "Enter a plan name.";
    if (planList(state).some((p) => p.name.toLowerCase() === name.toLowerCase()))
      return `A plan called ${name} already exists.`;
  }
  if (op.id === "fps-boost") {
    const target = op.targets?.[0];
    if (!target) return "Select an emulator before optimizing.";
    if (connectedEmulator(state) !== target)
      return `${target} is not connected. Choose it in Device console, then press Connect Default.`;
  }
  return null;
}
export function requiresConfirmation(risk: Risk): boolean {
  return risk !== "Low";
}
export const FIXED_PROCESS_SCAN_INTERVAL_SECONDS = 60;
export function intervalText(seconds: number): string {
  return `${seconds / 60} ${seconds === 60 ? "minute" : "minutes"}`;
}
/** Automatic process monitoring always uses the backend-enforced 60-second interval. */
export function scanSchedule(state: DemoState): { enabled: boolean; interval: number } {
  return {
    enabled: !!state.settings["aiProcessEngine"],
    interval: FIXED_PROCESS_SCAN_INTERVAL_SECONDS,
  };
}
/** A copy of everything a backup can restore, apart from startup entries. */
export function configurationSnapshot(s: DemoState) {
  return {
    settings: { ...s.settings },
    registry: { ...s.registry },
    packages: { ...s.packages },
    power: s.power,
    cleanedDrives: { ...s.cleanedDrives },
    auto: { ...s.auto },
    removedApps: [...s.removedApps],
    connectedEmulator: s.connectedEmulator,
    deletedFiles: [...s.deletedFiles],
    scanInterval: s.scanInterval,
    monitorMode: s.monitorMode,
    unmonitoredApps: [...s.unmonitoredApps],
    workloadProfile: s.workloadProfile,
    customApps: [...s.customApps],
    customPlans: [...s.customPlans],
    cleanedCategories: [...s.cleanedCategories],
  };
}
export function canRunAuto(state: DemoState, busy: boolean): boolean {
  return state.auto.enabled && !state.auto.paused && !busy && state.auto.tasks.length > 0;
}
export function isProtected(name: string): boolean {
  return (
    ["Windows Security", "Realtek Audio Service"].includes(name) ||
    // A component is recognised by its display name and by its executable or service identifier.
    demoProcesses.some((p) => p.system && (p.name === name || p.component === name))
  );
}
export const nexusNames = [
  "1-Click Optimization",
  "Input Optimization",
  "Registry Intelligence",
  "Apex Optimization",
  "Core Optimization",
  "GPU Registry Intelligence",
  "BIOS Safe",
  "Debloat",
  "Network Boost",
  "Memory Cleanup",
  "Temporary File Cleanup",
  "Cache Cleanup",
  "Permanent Windows Update Disable",
  "Permanent Windows Security Disable",
];
const descriptions: Record<string, string> = {
  "1-Click Optimization": "A coordinated tune-up for a smoother, more responsive system.",
  "Input Optimization": "Fine-tune keyboard and mouse response for precise control.",
  "Registry Intelligence": "Analyze eligible registry values with verified recommendations.",
  "Apex Optimization": "Prioritize performance for demanding games and applications.",
  "Core Optimization": "Balance processor scheduling and system resource allocation.",
  "GPU Registry Intelligence": "Review display and graphics scheduling recommendations.",
  "BIOS Safe": "Read-only firmware health and compatibility recommendations.",
  Debloat: "Reduce optional application overhead while protecting essentials.",
  "Network Boost": "Tune eligible networking parameters for consistent connectivity.",
  "Memory Cleanup": "Reclaim unused standby memory without affecting active applications.",
  "Temporary File Cleanup": "Remove eligible temporary files from the simulated inventory.",
  "Cache Cleanup": "Clear application caches to recover useful storage space.",
  "Permanent Windows Update Disable":
    "Simulate disabling updates. Security patches would be unavailable.",
  "Permanent Windows Security Disable":
    "Simulate disabling protection. This is unsafe on a real computer.",
};
export const nexus: Operation[] = nexusNames.map((name, i) => ({
  id: `nexus-${i}`,
  name,
  description: descriptions[name] ?? "",
  risk: i > 11 ? "High" : [2, 3, 5, 7, 8].includes(i) ? "Medium" : "Low",
  group: i > 11 ? "Advanced controls" : i < 6 ? "Performance" : "System maintenance",
}));
export const toolGroups: Record<string, string[]> = {
  Cleanup: ["Temporary File Cleanup", "Cache Cleanup", "Component Store Cleanup"],
  Memory: ["Memory Diagnostics Scheduler", "Clean Standby Memory"],
  "Windows OS": ["Reset Windows Update Cache", "Rebuild Icon Cache", "Rebuild Thumbnail Cache"],
  Network: ["Reset Network Stack (Winsock)", "Flush DNS Resolver Cache"],
  "Repair & Integrity": ["System File Checker (SFC)", "DISM Component Store Repair"],
  "GPU & Display": ["Restart Graphics Driver", "Clear DirectX Shader Cache"],
  "Hardware & BIOS": ["Check Disk (Read-Only Scan)", "Battery & Energy Report"],
  Advanced: ["Re-register Microsoft Store Apps", "Reboot to UEFI Firmware"],
};
const toolExplanations: Record<string, string> = {
  "Temporary File Cleanup": "Remove eligible temporary files from the simulated inventory.",
  "Cache Cleanup": "Clear rebuildable application caches to reclaim storage space.",
  "Component Store Cleanup": "Remove outdated system components to reduce storage use.",
  "Memory Diagnostics Scheduler":
    "Schedule a simulated memory check to identify stability concerns.",
  "Clean Standby Memory": "Release unused standby memory while preserving active applications.",
  "Reset Windows Update Cache": "Clear cached update files to help resolve update problems.",
  "Rebuild Icon Cache": "Refresh cached icons for consistent application and file displays.",
  "Rebuild Thumbnail Cache": "Refresh cached thumbnails for consistent file previews.",
  "Reset Network Stack (Winsock)": "Reset networking configuration to help restore connectivity.",
  "Flush DNS Resolver Cache": "Clear saved address lookups to resolve connection issues.",
  "System File Checker (SFC)": "Check protected system files for integrity problems.",
  "DISM Component Store Repair": "Check system image health and simulate component repairs.",
  "Restart Graphics Driver": "Refresh the display driver to help resolve visual glitches.",
  "Clear DirectX Shader Cache":
    "Clear cached shaders so applications can rebuild fresh graphics data.",
  "Check Disk (Read-Only Scan)": "Inspect storage for errors without changing files.",
  "Battery & Energy Report": "Review simulated battery health and energy-use insights.",
  "Re-register Microsoft Store Apps":
    "Refresh application registration to help resolve launch issues.",
  "Reboot to UEFI Firmware": "Simulate a restart request for manual firmware access.",
};
export const tools: Operation[] = Object.entries(toolGroups).flatMap(([group, names]) =>
  names.map((name, i) => ({
    id: `tool-${group}-${i}`,
    name,
    description: toolExplanations[name] ?? "Run a simulated system maintenance operation.",
    risk:
      group === "Advanced"
        ? "High"
        : i === 0 && !["Cleanup", "Hardware & BIOS"].includes(group)
          ? "Medium"
          : "Low",
    group,
  })),
);
export const packages = [
  "com.bluestacks.appmart",
  "com.android.printspooler",
  "com.android.calendar",
  "com.google.android.feedback",
  "com.android.wallpaper",
  "com.bluestacks.settings",
  "com.android.systemui",
  "com.android.providers.media",
];
export function isSystemPackage(name: string): boolean {
  return name.includes("systemui") || name.includes("providers");
}
export function removablePackages(status: Record<string, string>): string[] {
  return packages.filter((p) => !isSystemPackage(p) && status[p] !== "Uninstalled");
}
export const emulators = ["MSI App Player 5", "BlueStacks 5"];
export function connectedEmulator(state: DemoState): string {
  return state.settings["deviceConnected"] ? state.connectedEmulator || "BlueStacks 5" : "";
}
export const cleanupCategories = [
  "Temporary files",
  "Application cache",
  "Recycle bin",
  "Windows update cache",
  "Setup cache",
];
export interface DemoDrive {
  letter: string;
  label: string;
  type: string;
  totalGb: number;
  usedGb: number;
  health: "Healthy" | "Check soon";
  /** Recoverable GB, in the order of `cleanupCategories`. */
  junk: number[];
}
export const demoDrives: DemoDrive[] = [
  {
    letter: "C:",
    label: "Windows",
    type: "NVMe SSD",
    totalGb: 1000,
    usedGb: 752,
    health: "Healthy",
    junk: [2.4, 1.8, 0.9, 3.2, 0.7],
  },
  {
    letter: "D:",
    label: "Data",
    type: "NVMe SSD",
    totalGb: 1000,
    usedGb: 488,
    health: "Healthy",
    junk: [0.6, 1.1, 4.2, 0, 0],
  },
  {
    letter: "E:",
    label: "Games",
    type: "SATA SSD",
    totalGb: 2000,
    usedGb: 1340,
    health: "Healthy",
    junk: [1.2, 2.6, 0.4, 0, 5.8],
  },
  {
    letter: "F:",
    label: "Media",
    type: "HDD",
    totalGb: 4000,
    usedGb: 3610,
    health: "Check soon",
    junk: [0.3, 0.2, 12.5, 0, 0],
  },
  {
    letter: "G:",
    label: "Backups",
    type: "External HDD",
    totalGb: 2000,
    usedGb: 620,
    health: "Healthy",
    junk: [0.1, 0, 2.2, 0, 0],
  },
  {
    letter: "H:",
    label: "Transfer",
    type: "USB drive",
    totalGb: 128,
    usedGb: 41,
    health: "Healthy",
    junk: [0.4, 0, 0.3, 0, 0],
  },
];
const tenth = (value: number) => Math.round(value * 10) / 10;
/** A missing or invalid capacity counts as nothing, so totals never show NaN. */
const amount = (value: number | undefined) =>
  typeof value === "number" && Number.isFinite(value) && value > 0 ? value : 0;
const usagePercent = (used: number, total: number) =>
  total ? Math.round((used / total) * 100) : 0;
export function recoverableGb(drive: DemoDrive, categories: string[], cleaned: string[]): number {
  return tenth(
    cleanupCategories.reduce(
      (sum, name, i) =>
        categories.includes(name) && !cleaned.includes(name) ? sum + amount(drive.junk[i]) : sum,
      0,
    ),
  );
}
/** Simulated GB a cleanup category can recover across the whole demo inventory. */
export function categorySize(name: string): number {
  const index = cleanupCategories.indexOf(name);
  if (index < 0) return 0;
  return tenth(demoDrives.reduce((sum, drive) => sum + amount(drive.junk[index]), 0));
}
export function driveStats(drive: DemoDrive, cleaned: string[] = [], deleted: string[] = []) {
  const total = amount(drive.totalGb);
  const freed =
    recoverableGb(drive, cleaned, []) +
    totalSizeMb(demoFiles.filter((f) => f.drive === drive.letter && deleted.includes(f.id))) / 1024;
  const used = tenth(Math.min(total, Math.max(0, amount(drive.usedGb) - freed)));
  return { total, used, free: tenth(total - used), percent: usagePercent(used, total) };
}
export function combinedDriveStats(
  drives: DemoDrive[],
  cleaned: Record<string, string[]>,
  deleted: string[] = [],
) {
  const stats = drives.map((d) => driveStats(d, cleaned[d.letter], deleted));
  const total = tenth(stats.reduce((sum, d) => sum + d.total, 0));
  const used = tenth(stats.reduce((sum, d) => sum + d.used, 0));
  return { total, used, free: tenth(total - used), percent: usagePercent(used, total) };
}
export interface InstalledApp {
  name: string;
  publisher: string;
  version: string;
  size: string;
  type: "User" | "System";
}
export const installedApps: InstalledApp[] = [
  {
    name: "Google Chrome",
    publisher: "Google LLC",
    version: "131.0",
    size: "620 MB",
    type: "User",
  },
  { name: "Steam", publisher: "Valve Corporation", version: "2.10", size: "1.4 GB", type: "User" },
  {
    name: "Microsoft Visual C++",
    publisher: "Microsoft Corporation",
    version: "14.42",
    size: "38 MB",
    type: "System",
  },
  {
    name: "NVIDIA Driver",
    publisher: "NVIDIA Corporation",
    version: "566.36",
    size: "1.1 GB",
    type: "System",
  },
  { name: "Discord", publisher: "Discord Inc.", version: "1.0.9", size: "410 MB", type: "User" },
  {
    name: "Adobe Photoshop",
    publisher: "Adobe Inc.",
    version: "26.2",
    size: "4.8 GB",
    type: "User",
  },
];
export function canUninstall(name: string, removed: string[]): boolean {
  return installedApps.some((a) => a.name === name && a.type === "User") && !removed.includes(name);
}
export function intervalLabel(seconds: number): string {
  const [amount, unit] = seconds < 60 ? [seconds, "second"] : [seconds / 60, "minute"];
  return `Every ${amount} ${unit}${amount === 1 ? "" : "s"}`;
}
export function ramThreshold(gb: number): { kb: number; hex: string } {
  if (!Number.isInteger(gb) || gb <= 0 || gb > 2048)
    throw new Error("Unsupported simulated RAM tier");
  const kb = gb * 1024 * 1024;
  return { kb, hex: `0x${kb.toString(16).padStart(8, "0").toUpperCase()}` };
}
export function countdownParts(seconds: number): number[] {
  const s = Math.max(0, Math.floor(seconds));
  return [Math.floor(s / 86400), Math.floor(s / 3600) % 24, Math.floor(s / 60) % 60, s % 60];
}

export const fileTypes = [
  { id: "executable", label: "Executable", filter: "Executables — .exe", extensions: ["exe"] },
  {
    id: "library",
    label: "Dynamic library",
    filter: "Dynamic Libraries — .dll",
    extensions: ["dll"],
  },
  {
    id: "video",
    label: "Video",
    filter: "Videos — .mp4, .mkv, .mov, .avi",
    extensions: ["mp4", "mkv", "mov", "avi"],
  },
  {
    id: "image",
    label: "Image",
    filter: "Images — .png, .jpg, .jpeg, .webp",
    extensions: ["png", "jpg", "jpeg", "webp"],
  },
  {
    id: "audio",
    label: "Audio",
    filter: "Audio — .mp3, .wav, .flac",
    extensions: ["mp3", "wav", "flac"],
  },
  {
    id: "document",
    label: "Document",
    filter: "Documents — .pdf, .docx, .txt, .xlsx",
    extensions: ["pdf", "docx", "txt", "xlsx"],
  },
  {
    id: "archive",
    label: "Archive",
    filter: "Archives — .zip, .7z, .rar",
    extensions: ["zip", "7z", "rar"],
  },
  { id: "other", label: "Other", filter: "Other Files", extensions: [] },
] as const;
export type FileCategory = (typeof fileTypes)[number]["id"];
export interface DemoFile {
  /** Full path, unique and stable. */
  id: string;
  name: string;
  extension: string;
  category: FileCategory;
  drive: string;
  folder: string;
  sizeMb: number;
  /** ISO date. */
  modified: string;
  /** Held open by the simulated system, so deleting it fails. */
  inUse: boolean;
}
export function fileCategory(extension: string): FileCategory {
  const ext = extension.toLowerCase();
  return fileTypes.find((t) => (t.extensions as readonly string[]).includes(ext))?.id ?? "other";
}
/** Drive, folder, name, size in MB, modified date, in use. */
type FileRow = [string, string, string, number, string, boolean?];
const fileRows: FileRow[] = [
  ["C:", "", "pagefile.sys", 8192, "2026-12-28", true],
  ["C:", "Windows/System32", "ntdll.dll", 2.1, "2026-11-12", true],
  ["C:", "Windows/System32", "kernel32.dll", 0.8, "2026-11-12", true],
  ["C:", "Windows", "explorer.exe", 5.2, "2026-11-12", true],
  ["C:", "Users/Demo/Downloads", "linux-mint.iso", 2764.8, "2026-12-21"],
  ["C:", "Users/Demo/Documents", "shortcuts.md", 0.03, "2026-12-24"],
  ["C:", "Users/Demo/Downloads", "vcredist_setup.exe", 24.6, "2026-10-03"],
  ["C:", "Users/Demo/Downloads", "driver-package.zip", 820, "2026-09-18"],
  ["C:", "Users/Demo/Downloads", "holiday.jpg", 4.2, "2026-07-30"],
  ["C:", "Users/Demo/Documents", "budget-2026.xlsx", 0.2, "2026-12-15"],
  ["C:", "Users/Demo/Documents", "resume.docx", 0.08, "2026-08-02"],
  ["D:", "Projects/Renderer", "renderer.exe", 86, "2026-12-19"],
  ["D:", "Projects/Renderer", "physics.dll", 12.4, "2026-12-19"],
  ["D:", "Projects/Renderer", "build-notes.txt", 0.02, "2026-12-20"],
  ["D:", "Projects", "annual-report.pdf", 3.4, "2026-12-02"],
  ["D:", "Projects", "training-data.7z", 2457.6, "2026-10-27"],
  ["D:", "Tools", "backup-utility-setup.exe", 154, "2026-06-14"],
  ["D:", "Music", "focus-mix.flac", 312, "2026-05-09"],
  ["D:", "Music", "intro-theme.wav", 44, "2026-04-22"],
  ["D:", "Photos", "team-photo.png", 8.6, "2026-11-05"],
  ["E:", "SteamLibrary/Skyline Rush", "SkylineRush.exe", 142, "2026-12-10"],
  ["E:", "SteamLibrary/Skyline Rush", "d3dcompiler_47.dll", 4.5, "2026-12-10"],
  ["E:", "SteamLibrary/Skyline Rush", "opening-cinematic.mp4", 680, "2026-03-17"],
  ["E:", "SteamLibrary/Skyline Rush", "save-slot-1.dat", 2.1, "2026-12-27"],
  ["E:", "SteamLibrary/Arena Nova", "ArenaNova.exe", 96, "2026-12-08"],
  ["E:", "SteamLibrary/Arena Nova", "anticheat.dll", 7.8, "2026-12-08"],
  ["E:", "Installers", "game-setup.exe", 1945.6, "2026-09-01"],
  ["E:", "Installers", "setup-redist.zip", 540, "2026-09-01"],
  ["F:", "Videos", "stream-recording.mkv", 18841.6, "2026-11-29"],
  ["F:", "Videos", "gameplay-4k.mp4", 12288, "2026-12-13"],
  ["F:", "Videos", "product-trailer.mov", 2867.2, "2026-08-25"],
  ["F:", "Videos", "old-capture.avi", 3174.4, "2024-02-11"],
  ["F:", "Pictures", "wallpaper.jpeg", 6.1, "2026-01-08"],
  ["F:", "Pictures", "album-cover.webp", 1.2, "2026-06-30"],
  ["F:", "Audio", "podcast-ep12.mp3", 96, "2026-10-16"],
  ["F:", "Codecs", "ffmpeg.dll", 68, "2026-07-07"],
  ["G:", "System Images", "system-image-december.7z", 43008, "2026-12-01"],
  ["G:", "System Images", "full-backup.bak", 98304, "2026-11-01"],
  ["G:", "Archives", "photos-2025.zip", 8601.6, "2026-01-02"],
  ["G:", "Archives", "old-documents.rar", 1126.4, "2025-03-19"],
  ["G:", "Logs", "backup-log.txt", 0.4, "2026-12-27"],
  ["H:", "", "presentation.pdf", 14, "2026-12-18"],
  ["H:", "", "demo-reel.mp4", 1433.6, "2026-12-05"],
  ["H:", "", "portable-setup.exe", 210, "2026-11-22"],
  ["H:", "Shared", "plugin-library.dll", 3.2, "2026-11-22"],
  ["H:", "Shared", "invoices.zip", 22, "2026-12-09"],
  ["H:", "Shared", "playlist.m3u", 0.01, "2026-05-31"],
];
export const demoFiles: DemoFile[] = fileRows.map(
  ([drive, path, name, sizeMb, modified, inUse = false]) => {
    const folder = `${drive}\\${path.replaceAll("/", "\\")}`;
    const extension = name.slice(name.lastIndexOf(".") + 1).toLowerCase();
    return {
      id: path ? `${folder}\\${name}` : `${folder}${name}`,
      name,
      extension,
      category: fileCategory(extension),
      drive,
      folder,
      sizeMb,
      modified,
      inUse,
    };
  },
);
export function availableFiles(deleted: string[]): DemoFile[] {
  return demoFiles.filter((f) => !deleted.includes(f.id));
}
export function totalSizeMb(files: DemoFile[]): number {
  return files.reduce((sum, f) => sum + f.sizeMb, 0);
}
export function formatSize(mb: number): string {
  if (mb >= 1024) return `${(mb / 1024).toFixed(1)} GB`;
  if (mb >= 1) return `${mb.toFixed(1)} MB`;
  return `${Math.round(mb * 1024)} KB`;
}
export const fileSortKeys = ["name", "type", "size", "modified"] as const;
export type FileSortKey = (typeof fileSortKeys)[number];
export interface FileQuery {
  /** Drive letter, or "" for all drives. */
  drive: string;
  /** Category, or "" for all files. */
  category: FileCategory | "";
  search: string;
  sort: FileSortKey;
  descending: boolean;
}
/** The one place the explorer's filters, search and sorting are applied. */
export function queryFiles(files: DemoFile[], query: FileQuery): DemoFile[] {
  const search = query.search.trim().toLowerCase();
  const label = (f: DemoFile) => fileTypes.find((t) => t.id === f.category)?.label ?? "Other";
  const compare: Record<FileSortKey, (a: DemoFile, b: DemoFile) => number> = {
    name: (a, b) => a.name.localeCompare(b.name),
    type: (a, b) => label(a).localeCompare(label(b)),
    size: (a, b) => a.sizeMb - b.sizeMb,
    modified: (a, b) => a.modified.localeCompare(b.modified),
  };
  const direction = query.descending ? -1 : 1;
  return files
    .filter(
      (f) =>
        (!query.drive || f.drive === query.drive) &&
        (!query.category || f.category === query.category) &&
        f.name.toLowerCase().includes(search),
    )
    .sort((a, b) => direction * compare[query.sort](a, b) || a.name.localeCompare(b.name));
}
export const systemPowerPlan = "Balanced";
export type PlanBase = "balanced" | "ultimate" | "battery" | "max";
export interface PowerPlan {
  key: string;
  name: string;
  tag: "Windows Standard" | "Windows Ultimate" | "AI Custom";
  description: string;
  /** Decides which settings the plan is made of. */
  base: PlanBase;
}
export interface CustomPlan {
  name: string;
  base: "battery" | "max";
}
export const simulatedDevice = "Intel Core i7-13700K (16 cores, 32 GB RAM)";
export const powerPlans: PowerPlan[] = [
  {
    key: "balanced",
    name: systemPowerPlan,
    tag: "Windows Standard",
    description: "Automatically balances performance with energy consumption on capable hardware.",
    base: "balanced",
  },
  {
    key: "ultimate",
    name: "Ultimate Performance",
    tag: "Windows Ultimate",
    description: "Provides ultimate performance on higher end PCs.",
    base: "ultimate",
  },
  {
    key: "battery",
    name: "Error Optimizer AI — Battery Efficiency",
    tag: "AI Custom",
    description: `Calibrated battery efficiency policy for the simulated ${simulatedDevice}.`,
    base: "battery",
  },
  {
    key: "max",
    name: "ERROR AI MAX PERFORMANCE",
    tag: "AI Custom",
    description: `Dedicated maximum responsiveness policy cloned from Windows Ultimate Performance for the simulated ${simulatedDevice}.`,
    base: "max",
  },
];
export const recommendedPlan = powerPlans[3]!;
/** Plan names saved by earlier versions. */
export const renamedPlans: Record<string, string> = {
  "AI Max Performance": "ERROR AI MAX PERFORMANCE",
  "AI Battery Efficiency": "Error Optimizer AI — Battery Efficiency",
};
export function planList(state: DemoState): PowerPlan[] {
  return [
    ...powerPlans,
    ...state.customPlans.map((p) => ({
      key: `custom-${p.name}`,
      name: p.name,
      tag: "AI Custom" as const,
      description: `Your demo plan, based on ${p.base === "max" ? "maximum performance" : "battery efficiency"}.`,
      base: p.base,
    })),
  ];
}
export function activePlan(state: DemoState): PowerPlan {
  return planList(state).find((p) => p.name === state.power) ?? powerPlans[0]!;
}
/** Setting name, then its value for balanced, ultimate, battery and max. */
const settingRows: [string, string, string, string, string][] = [
  ["Minimum processor state", "5%", "100%", "5%", "100%"],
  ["Maximum processor state", "100%", "100%", "70%", "100%"],
  ["Processor boost mode", "Enabled", "Aggressive", "Disabled", "Aggressive"],
  ["Core parking minimum", "10%", "100%", "5%", "100%"],
  ["System cooling policy", "Active", "Active", "Passive", "Active"],
  ["PCI Express link state", "Moderate", "Off", "Maximum savings", "Off"],
  ["USB selective suspend", "Enabled", "Disabled", "Enabled", "Disabled"],
  ["Hard disk timeout", "20 minutes", "Never", "5 minutes", "Never"],
  ["Display timeout", "10 minutes", "15 minutes", "3 minutes", "15 minutes"],
  ["Sleep timeout", "30 minutes", "Never", "10 minutes", "Never"],
  ["Wireless adapter power", "Medium saving", "Maximum", "Maximum saving", "Maximum"],
  ["Adaptive brightness", "On", "Off", "On", "Off"],
];
export interface PlanSetting {
  name: string;
  value: string;
  status: "Confirmed" | "Unsupported";
}
export function planSettings(base: PlanBase): PlanSetting[] {
  const column = { balanced: 1, ultimate: 2, battery: 3, max: 4 } as const;
  return settingRows.map((row) => ({
    name: row[0],
    value: row[column[base]],
    // The simulated desktop has no ambient light sensor.
    status: row[0] === "Adaptive brightness" ? "Unsupported" : "Confirmed",
  }));
}
export function verificationSummary(settings: PlanSetting[]): string {
  const confirmed = settings.filter((s) => s.status === "Confirmed").length;
  const unsupported = settings.length - confirmed;
  return `${confirmed} / ${confirmed} confirmed · ${unsupported} unsupported · 0 failed`;
}

export type WorkloadId = "gaming" | "creative" | "video" | "emulator" | "ai";
export interface WorkloadProfile {
  id: WorkloadId;
  /** Label on the inventory filter. */
  name: string;
  recommendation: string;
  resources: string[];
}
export const workloadProfiles: WorkloadProfile[] = [
  {
    id: "gaming",
    name: "Games",
    recommendation: "Favor steady frame pacing and pause background updaters while playing.",
    resources: ["CPU priority: High", "GPU: Performance", "Updaters: Paused"],
  },
  {
    id: "creative",
    name: "Creative",
    recommendation: "Keep memory free for timelines and previews.",
    resources: ["CPU: All cores", "Memory: Priority", "Disk cache: Fast drive"],
  },
  {
    id: "video",
    name: "Video AI",
    recommendation: "Give the GPU sustained headroom for long renders.",
    resources: ["GPU: Sustained", "Video memory: Reserved", "Sleep: Deferred"],
  },
  {
    id: "emulator",
    name: "Emulators",
    recommendation: "Prioritize the emulator process and input response.",
    resources: ["CPU priority: High", "Virtualization: Required", "Input: Low latency"],
  },
  {
    id: "ai",
    name: "AI Workload",
    recommendation: "Keep accelerator resources available for local AI inference and model tools.",
    resources: ["GPU: Sustained", "Memory: Priority", "Background tasks: Paused"],
  },
];
export interface WorkloadApp {
  name: string;
  profile: WorkloadId;
  custom?: boolean;
  /** Browser-provided file metadata only; no file contents or device access. */
  fileName?: string;
  localPath?: string;
}
export const workloadApps: WorkloadApp[] = [
  { name: "Steam", profile: "gaming" },
  { name: "Epic Games Launcher", profile: "gaming" },
  { name: "Adobe After Effects", profile: "creative" },
  { name: "Blender", profile: "creative" },
  { name: "Topaz Video AI", profile: "video" },
  { name: "Flowframes", profile: "video" },
  { name: "BlueStacks 5", profile: "emulator" },
  { name: "MSI App Player 5", profile: "emulator" },
];
export function selectedProfile(state: DemoState): WorkloadProfile | undefined {
  return workloadProfiles.find((p) => p.id === state.workloadProfile);
}
export function allWorkloadApps(state: DemoState): WorkloadApp[] {
  return [...workloadApps, ...state.customApps];
}
/** Installed and custom apps that match the workload filter. */
export function workloadInventory(state: DemoState): WorkloadApp[] {
  const profile = selectedProfile(state);
  return allWorkloadApps(state).filter((a) => !profile || a.profile === profile.id);
}
/** With auto detection off, a running app is only known once a scan has seen it. */
export function detectedWorkloads(state: DemoState): WorkloadApp[] {
  const auto = !!state.settings["workloadAuto"];
  return allWorkloadApps(state).filter(
    (a) => state.runningApps.includes(a.name) && (auto || state.scannedApps.includes(a.name)),
  );
}

export type MonitorMode = "standard" | "conservative";
export const monitorModes: { id: MonitorMode; name: string; help: string }[] = [
  {
    id: "standard",
    name: "Standard",
    help: "Every monitored user application can be cleaned up.",
  },
  {
    id: "conservative",
    name: "Conservative",
    help: "Only background updaters and helpers can be cleaned up.",
  },
];
export interface DemoProcess {
  name: string;
  /** Executable or service identifier. */
  component: string;
  publisher: string;
  type: "Process" | "Service" | "Driver" | "Application";
  startup: "Automatic" | "Manual";
  /** Windows, security, driver or hardware component: never eligible for cleanup. */
  system?: "Windows component" | "Security software" | "Device driver";
  /** A background updater or helper. */
  helper?: boolean;
}
const windows = "Microsoft Corporation";
export const demoProcesses: DemoProcess[] = [
  {
    name: "A-Volute Audio Service",
    component: "A-Volute NS",
    publisher: "A-Volute",
    type: "Process",
    startup: "Automatic",
    system: "Device driver",
  },
  {
    name: "Adobe Updater",
    component: "AdobeARMservice",
    publisher: "Adobe Inc.",
    type: "Service",
    startup: "Automatic",
    helper: true,
  },
  {
    name: "Antivirus Microsoft Defender Service",
    component: "MsMpEng.exe",
    publisher: windows,
    type: "Service",
    startup: "Automatic",
    system: "Security software",
  },
  {
    name: "AppActions",
    component: "AppActions.exe",
    publisher: windows,
    type: "Process",
    startup: "Automatic",
    system: "Windows component",
  },
  {
    name: "Application Frame Host",
    component: "ApplicationFrameHost.exe",
    publisher: windows,
    type: "Process",
    startup: "Automatic",
    system: "Windows component",
  },
  {
    name: "Application Information",
    component: "Appinfo",
    publisher: windows,
    type: "Service",
    startup: "Manual",
    system: "Windows component",
  },
  {
    name: "Background Intelligent Transfer Service",
    component: "BITS",
    publisher: windows,
    type: "Service",
    startup: "Manual",
    system: "Windows component",
  },
  {
    name: "Discord Updater",
    component: "Update.exe",
    publisher: "Discord Inc.",
    type: "Process",
    startup: "Automatic",
    helper: true,
  },
  {
    name: "Google Chrome",
    component: "chrome.exe",
    publisher: "Google LLC",
    type: "Application",
    startup: "Manual",
  },
  {
    name: "NVIDIA Container",
    component: "nvcontainer.exe",
    publisher: "NVIDIA Corporation",
    type: "Driver",
    startup: "Automatic",
    system: "Device driver",
  },
  {
    name: "Steam WebHelper",
    component: "steamwebhelper.exe",
    publisher: "Valve Corporation",
    type: "Process",
    startup: "Manual",
    helper: true,
  },
  {
    name: "svchost.exe",
    component: "Service Host",
    publisher: windows,
    type: "Service",
    startup: "Automatic",
    system: "Windows component",
  },
  {
    name: "System",
    component: "ntoskrnl.exe",
    publisher: windows,
    type: "Process",
    startup: "Automatic",
    system: "Windows component",
  },
  {
    name: "Windows Driver Foundation",
    component: "WUDFHost.exe",
    publisher: windows,
    type: "Driver",
    startup: "Manual",
    system: "Device driver",
  },
];
export function isKeptRunning(state: DemoState, name: string): boolean {
  return !!state.settings[`protected:${name}`];
}
export type ProcessStatus =
  "Protected" | "Kept running" | "Not monitored" | "Cleanup eligible" | "Not eligible";
export function processStatus(state: DemoState, process: DemoProcess): ProcessStatus {
  if (isProtected(process.name)) return "Protected";
  if (isKeptRunning(state, process.name)) return "Kept running";
  if (state.unmonitoredApps.includes(process.name)) return "Not monitored";
  if (state.monitorMode === "conservative" && !process.helper) return "Not eligible";
  return "Cleanup eligible";
}
/** The only processes a simulated cleanup may close. */
export function cleanupCandidates(state: DemoState): string[] {
  return demoProcesses
    .filter(
      (p) =>
        processStatus(state, p) === "Cleanup eligible" && !state.closedProcesses.includes(p.name),
    )
    .map((p) => p.name);
}
