// Central, explicit routing from an optimization category to its progress presentation.
// Keys are route slugs / engine identifiers, never display labels. Unknown keys fall back
// to the category-specific presentation so no category is ever left without a progress UI.

export type ProgressKind = "universal" | "category";
/** Presentation pattern for category-specific progress, chosen from what each workflow really reports. */
export type ProgressPattern =
  | "multi-stage"      // workflow reports stage transitions plus per-operation results
  | "sequential"       // ordered list of targets answered one by one
  | "resource-cleanup" // cleanup actions with per-action results
  | "tuning"           // one hardware/power profile request
  | "batch";           // one request covering a selection, results at the end

export type UniversalKey =
  | "input-optimizer" | "registry-intelligence" | "apex" | "registry-values"
  | "storage" | "debloat" | "bios" | "one-click";
export type CategoryKey =
  | "core-optimization" | "network" | "quick-optimize"
  | "cpu" | "ram" | "services" | "gaming" | "power" | "cleanup" | "other";
export type ProgressKey = UniversalKey | CategoryKey;

export interface ProgressRoute { key: ProgressKey; kind: ProgressKind; label: string; pattern?: ProgressPattern }

/** Exactly eight engines share confirmation, progress AND result presentation. */
export const UNIVERSAL_OPTIMIZATION_KEYS: readonly UniversalKey[] = [
  "one-click", "input-optimizer", "registry-intelligence", "apex",
  "registry-values", "storage", "debloat", "bios",
];

export const PROGRESS_ROUTES: Record<ProgressKey, ProgressRoute> = {
  "input-optimizer": { key: "input-optimizer", kind: "universal", label: "Input Optimizer" },
  "registry-intelligence": { key: "registry-intelligence", kind: "universal", label: "Registry Intelligence" },
  apex: { key: "apex", kind: "universal", label: "Apex Optimization" },
  "registry-values": { key: "registry-values", kind: "universal", label: "Registry Values" },
  storage: { key: "storage", kind: "universal", label: "Storage Optimization" },
  debloat: { key: "debloat", kind: "universal", label: "Debloat Optimization" },
  bios: { key: "bios", kind: "universal", label: "BIOS Optimization" },
  "core-optimization": { key: "core-optimization", kind: "category", label: "Core Optimization", pattern: "multi-stage" },
  network: { key: "network", kind: "category", label: "Network Optimization", pattern: "sequential" },
  "one-click": { key: "one-click", kind: "universal", label: "1-Click Optimization" },
  "quick-optimize": { key: "quick-optimize", kind: "category", label: "Quick Optimization", pattern: "resource-cleanup" },
  cpu: { key: "cpu", kind: "category", label: "CPU Optimization", pattern: "sequential" },
  ram: { key: "ram", kind: "category", label: "RAM Optimization", pattern: "resource-cleanup" },
  services: { key: "services", kind: "category", label: "Windows Services", pattern: "sequential" },
  gaming: { key: "gaming", kind: "category", label: "Gaming Optimization", pattern: "tuning" },
  power: { key: "power", kind: "category", label: "Power Optimization", pattern: "tuning" },
  cleanup: { key: "cleanup", kind: "category", label: "System Cleanup", pattern: "resource-cleanup" },
  other: { key: "other", kind: "category", label: "Optimization", pattern: "batch" },
};

/**
 * Aliases from route slugs and engine/profile identifiers. Only registry-value writes map to
 * "registry-values"; plain GPU or RAM ids are deliberately absent so they never land there.
 */
const ALIASES: Record<string, ProgressKey> = {
  "input-optimizer": "input-optimizer", "input-latency": "input-optimizer", input: "input-optimizer",
  "registry-intelligence": "registry-intelligence", "registry-tweak": "registry-intelligence",
  apex: "apex", "apex-optimization": "apex",
  "registry-values": "registry-values", "gpu-registry-values": "registry-values", "gpu-registry": "registry-values",
  "registry-values-ram": "registry-values", "ram-registry": "registry-values",
  storage: "storage", "storage-optimization": "storage",
  debloat: "debloat", "debloat-optimization": "debloat",
  bios: "bios", "bios-safe": "bios", "bios-optimization": "bios",
  "core-optimization": "core-optimization", "v4-max-performance": "core-optimization",
  network: "network", "network-optimization": "network",
  "one-click": "one-click", "1-click": "one-click",
  "quick-optimize": "quick-optimize", dashboard: "quick-optimize",
  cpu: "cpu", "cpu-optimization": "cpu",
  ram: "ram", "ram-optimization": "ram", "memory-optimization": "ram",
  services: "services", "windows-services": "services", "services-optimization": "services",
  gaming: "gaming", "gaming-optimization": "gaming",
  power: "power", "power-optimization": "power",
  cleanup: "cleanup", "system-cleanup": "cleanup",
};

export function normalizeProgressId(id: string): string {
  return id.trim().toLowerCase().replace(/[\s_]+/g, "-");
}

export function resolveProgressRoute(id: string | null | undefined): ProgressRoute {
  const key = id ? ALIASES[normalizeProgressId(id)] : undefined;
  return PROGRESS_ROUTES[key ?? "other"];
}

export type ExecutionSurfaceMode = "universal-modal" | "inline-card";

/** Exact eight-category allowlist check: only these keys may open the shared optimization modals. */
export function isUniversalOptimization(id: string | null | undefined): boolean {
  return resolveProgressRoute(id).kind === "universal";
}

/** Global routing rule: eight universal categories use modals; every other optimization runs inline inside its card. */
export function resolveExecutionMode(id: string | null | undefined): ExecutionSurfaceMode {
  return isUniversalOptimization(id) ? "universal-modal" : "inline-card";
}
