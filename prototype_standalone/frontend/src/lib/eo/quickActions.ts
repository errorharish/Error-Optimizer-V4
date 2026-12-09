// Dashboard actions, in two separate groups (user-directed):
// • Navigation Shortcuts open an existing page and never run anything.
// • Quick Optimize runs one single action in place on the Dashboard and never navigates.
// Steps name the operations each request covers (Auto Optimize tasks, Network). Outcomes come only
// from the desktop service reply; these definitions never pre-decide a result.
import { MAINT_TASKS } from "./autoOptimize";

export interface QuickStep {
  t: string;
}

export interface QuickAction {
  id: string;
  cat: string;
  title: string;
  desc: string;
  /** "navigate" opens `to`; "run" executes in place. */
  kind: "navigate" | "run";
  /** Page slug for navigation shortcuts. */
  to?: string;
  /** Where the underlying operation lives in the app. */
  source: string;
  steps: QuickStep[];
  /** Runs a dedicated workflow instead of the step list. */
  flow?: "restore-point" | "wu-disable" | "security-disable";
}

const task = (id: string): QuickStep => {
  const t = MAINT_TASKS.find((x) => x.id === id);
  if (!t) throw new Error(`Unknown maintenance task ${id}`);
  return { t: t.name };
};

/** Group 1 — navigation shortcuts: open an existing page, never execute anything. */
export const NAV_SHORTCUTS: QuickAction[] = [
  {
    id: "one-click",
    cat: "FULL TUNE",
    title: "One-Click Optimize",
    desc: "Analyze, review and confirm recommended changes",
    kind: "navigate",
    to: "one-click",
    source: "1-Click Optimization",
    steps: [],
  },
  {
    id: "boost",
    cat: "PERFORMANCE",
    title: "Core Optimization",
    desc: "Host latency reduction and core footprint convergence",
    kind: "navigate",
    to: "core-optimization",
    source: "Core Optimization",
    steps: [],
  },
  {
    id: "startup",
    cat: "BOOT",
    title: "Startup Manager",
    desc: "Review apps that launch with Windows",
    kind: "navigate",
    to: "startup-manager",
    source: "Startup Manager",
    steps: [],
  },
  {
    id: "telemetry",
    cat: "DIAGNOSTICS",
    title: "View Telemetry",
    desc: "Live charts, hardware and the System Health Check",
    kind: "navigate",
    to: "system-info",
    source: "System Telemetry",
    steps: [],
  },
];

/** Group 2 — Quick Optimize: one action each, executed in place on the Dashboard. */
export const QUICK_OPTIMIZE: QuickAction[] = [
  {
    id: "ram",
    cat: "MEMORY",
    title: "Memory Cleanup",
    desc: "Empty the standby list and refresh idle working sets",
    kind: "run",
    source: "Auto Optimize · Free Standby Memory",
    steps: [
      task("mem-standby"),
    ],
  },
  {
    id: "temp",
    cat: "STORAGE",
    title: "Temporary File Cleanup",
    desc: "Windows and user temp folders and old crash reports",
    kind: "run",
    source: "Auto Optimize · Clean Temp Files / Storage",
    steps: [
      task("temp-windows"),
      task("temp-user"),
      task("temp-crash"),
    ],
  },
  {
    id: "cache",
    cat: "CACHE",
    title: "Cache Cleanup",
    desc: "Shader cache and closed browsers' cache — cache only",
    kind: "run",
    source: "Auto Optimize · Browser cache / System caches",
    steps: [
      task("sys-shader"),
      task("browser-chrome"),
      task("browser-edge"),
      task("browser-firefox"),
    ],
  },
  {
    id: "network",
    cat: "NETWORK",
    title: "Network Boost",
    desc: "Remove multimedia throttling and calibrate TCP auto-tuning",
    kind: "run",
    source: "Network / Optimization catalog",
    steps: [
      { t: "Disable Multimedia Network Throttling Index" },
      { t: "TCP Window Auto-Tuning Calibration (Normal)" },
      task("sys-dns"),
    ],
  },
  {
    id: "wu-disable",
    cat: "WINDOWS UPDATE",
    title: "Permanent Windows Update Disable",
    desc: "Disable automatic Windows updates with persistent configuration",
    kind: "run",
    source: "WindowsUpdateControlCoordinator · Persistent Policy & SCM",
    flow: "wu-disable",
    steps: [
      { t: "Configure NoAutoUpdate, AUOptions, and Delivery Optimization policies" },
      { t: "Disable BITS, wuauserv, and UsoSvc update services" },
      { t: "Disable update scheduled tasks across 6 folders" },
    ],
  },
  {
    id: "security-disable",
    cat: "WINDOWS SECURITY",
    title: "Permanent Windows Security Disable",
    desc: "Disable Windows Security protections and related security components",
    kind: "run",
    source: "WindowsSecurityControlCoordinator · Defender, Firewall & SmartScreen",
    flow: "security-disable",
    steps: [
      { t: "Configure Microsoft Defender real-time, cloud, sample, behavior & scheduled scans" },
      { t: "Disable Windows Firewall Domain, Private & Public profiles" },
      { t: "Disable SmartScreen, AppHost, PUA, Network & Controlled Folder protections" },
    ],
  },
];

export const QUICK_ACTIONS: QuickAction[] = [...NAV_SHORTCUTS, ...QUICK_OPTIMIZE];

/** Navigation shortcuts leave the Dashboard; Quick Optimize actions never do. */
export const navigatesAway = (a: QuickAction) => a.kind === "navigate";

/** A new quick action may start only when none is running (no duplicate or parallel runs). */
export const canStartQuick = (runningId: string | null) => runningId === null;

