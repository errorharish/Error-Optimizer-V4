// Pure rules & DTO normalizers for the Unified Debloat Center (/debloat).
// Combines eligible Debloat optimizations and Debloat Toolbox tasks into one canonical catalog
// without fabricating items, installed apps, counts or execution activity.
import type { Risk } from "./data";
import { normalizeOptimizationCatalog, type CanonicalOptimizationItem } from "./catalogContract";
import type { OptItemState } from "@/components/eo/kit";

export type DebloatCatalogScope = "ELIGIBLE" | "OPTIMIZED" | "PROTECTED" | "UNSUPPORTED" | "ALL";
export type InstalledAppFilter = "All" | "Eligible" | "Protected" | "Unsupported";
export type InstalledAppEligibility = "eligible" | "protected" | "unsupported";
export type ActivityKind = "scan" | "apps" | "eligibility" | "optimize" | "uninstall";
export type ActivityLevel = "info" | "success" | "warning" | "error";

export interface DebloatCatalogItem {
  id: string;
  name: string;
  description: string;
  cat: string;
  risk: Risk;
  scope: string;
  done: boolean;
  ineligible?: boolean | undefined;
  isApplied?: boolean | undefined;
  reason?: string | undefined;
  currentValue?: string | undefined;
  targetValue?: string | undefined;
  eligibilityState?: string | undefined;
  state: OptItemState;
}

export interface DebloatCatalogSummary {
  total: number;
  eligible: number;
  optimized: number;
  protectedCount: number;
  unsupportedCount: number;
  ineligibleCount: number;
  safe: number;
  medium: number;
  high: number;
}

export interface InstalledApp {
  id: string;
  name: string;
  publisher: string | null;
  version: string | null;
  installType: string | null;
  eligibility: InstalledAppEligibility;
  canUninstall: boolean;
  reason: string | null;
  iconUrl: string | null;
  isRunning?: boolean | undefined;
  runningProcessNames?: string[] | undefined;
  uninstallMechanism?: string | null | undefined;
  uninstallCommandDisplay?: string | null | undefined;
  installLocation?: string | null | undefined;
  installDate?: string | null | undefined;
  scope?: string | null | undefined;
  protectionRuleCode?: string | null | undefined;
  classification?: string | null | undefined;
  hasSafeguardWarning?: boolean | undefined;
  safeguardWarningMessage?: string | null | undefined;
  requiresElevation?: boolean | undefined;
  isProvisioned?: boolean | undefined;
  installedUsers?: string[] | undefined;
}

export interface InstalledAppStats {
  total: number;
  eligible: number;
  protectedCount: number;
  unsupportedCount: number;
  selected: number;
}

export interface UninstallOutcome {
  verified: string[];
  failed: Array<{ id: string; name: string; reason: string }>;
  skipped: Array<{ id: string; name: string; reason: string }>;
  message: string;
}

export interface DebloatActivityEntry {
  id: string;
  timestamp: string;
  kind: ActivityKind;
  level: ActivityLevel;
  title: string;
  detail?: string | undefined;
}

interface CatalogMetaEntry {
  title: string;
  desc: string;
  cat?: string | undefined;
}

/**
 * Human-readable metadata for canonical Debloat & Toolbox IDs.
 * Used only to replace raw/lowercase ID labels or generic boilerplate descriptions
 * ("Eligible in the system.") on items genuinely returned by the backend.
 */
export const DEBLOAT_ITEM_METADATA: Record<string, CatalogMetaEntry> = {
  "debloat.privacy.telemetry": {
    title: "Diagnostic telemetry policy",
    desc: "Limit Windows diagnostic data collection to the lowest level supported by your edition.",
    cat: "PRIVACY",
  },
  "debloat.privacy.advertising": {
    title: "Advertising ID",
    desc: "Disable personalized app advertising through the Windows Advertising ID.",
    cat: "PRIVACY",
  },
  "debloat.privacy.tailored": {
    title: "Tailored experiences",
    desc: "Stop Microsoft from using diagnostic data for personalized tips and ads.",
    cat: "PRIVACY",
  },
  "debloat.privacy.activityfeed": {
    title: "Activity history",
    desc: "Disable Timeline activity collection and cloud activity syncing.",
    cat: "PRIVACY",
  },
  "debloat.feature.widgets": {
    title: "Widgets & taskbar feed",
    desc: "Hide the Windows Widgets taskbar feed and stop its background host.",
    cat: "WINDOWS UI",
  },
  "debloat.feature.onedrive.startup": {
    title: "OneDrive startup sync",
    desc: "Stop OneDrive from launching automatically at Windows sign-in.",
    cat: "FEATURES",
  },
  "debloat.feature.cortana": {
    title: "Cortana background integration",
    desc: "Disable legacy Cortana background activation and startup hooks.",
    cat: "FEATURES",
  },
  "debloat.feature.teams": {
    title: "Teams consumer auto-start",
    desc: "Remove consumer Microsoft Teams chat from taskbar and sign-in startup.",
    cat: "FEATURES",
  },
  "debloat.registry.suggestions": {
    title: "Start menu suggestions",
    desc: "Remove promoted app suggestions and recommendations from the Start menu.",
    cat: "WINDOWS UI",
  },
  "debloat.registry.lockscreen": {
    title: "Lock screen ads & tips",
    desc: "Hide promotional tips and Spotlight ad overlays on the lock screen.",
    cat: "WINDOWS UI",
  },
  "debloat.registry.silentapps": {
    title: "Silent consumer app installs",
    desc: "Prevent Windows from silently installing promoted Store apps in the background.",
    cat: "WINDOWS UI",
  },
  "debloat.advanced.edge_background": {
    title: "Edge background tasks",
    desc: "Disable Microsoft Edge Startup Boost and persistent background extensions.",
    cat: "ADVANCED",
  },
  "debloat.appx.news": {
    title: "News & Weather packages",
    desc: "Remove pre-installed Bing News and Weather Appx packages.",
    cat: "APPS",
  },
  "debloat.appx.candycrush": {
    title: "Candy Crush package",
    desc: "Remove pre-installed Candy Crush promotional consumer package.",
    cat: "APPS",
  },
  "debloat.appx.tiktok": {
    title: "TikTok package",
    desc: "Remove pre-installed TikTok promotional consumer package.",
    cat: "APPS",
  },
  "debloat.appx.facebook": {
    title: "Facebook package",
    desc: "Remove pre-installed Facebook consumer Appx package.",
    cat: "APPS",
  },
  "debloat.appx.instagram": {
    title: "Instagram package",
    desc: "Remove pre-installed Instagram consumer Appx package.",
    cat: "APPS",
  },
  "debloat.appx.clipchamp": {
    title: "Clipchamp video editor",
    desc: "Remove pre-installed Clipchamp consumer video editor package.",
    cat: "APPS",
  },
  "debloat.appx.bingnews": {
    title: "Bing News package",
    desc: "Remove pre-installed Microsoft Bing News consumer package.",
    cat: "APPS",
  },
  "debloat.appx.xbox_gamebar": {
    title: "Xbox Game Bar overlay",
    desc: "Remove Xbox Game Bar overlay while preserving Game Pass services.",
    cat: "APPS",
  },
  "debloat.protected.store": {
    title: "Microsoft Store",
    desc: "Core Windows package required for app updates and reinstallation.",
    cat: "APPS",
  },
};

export const DEFAULT_DEBLOAT_BLOCKLIST = [
  "Microsoft.BingNews",
  "Microsoft.BingWeather",
  "Microsoft.GetHelp",
  "Microsoft.Getstarted",
  "Microsoft.MicrosoftSolitaireCollection",
  "Microsoft.People",
  "Microsoft.WindowsFeedbackHub",
  "Microsoft.ZuneMusic",
  "Microsoft.ZuneVideo",
  "Clipchamp.Clipchamp",
] as const;

const GENERIC_REASONS = new Set([
  "",
  "eligible",
  "eligible in the system",
  "eligible in the system.",
  "recommended",
  "actionable",
  "ready",
  "applicable",
]);

function asRec(v: unknown): Record<string, unknown> | null {
  return v && typeof v === "object" && !Array.isArray(v) ? (v as Record<string, unknown>) : null;
}

function pick(r: Record<string, unknown>, ...keys: string[]): unknown {
  for (const k of keys) {
    if (r[k] !== undefined && r[k] !== null) return r[k];
  }
  return undefined;
}

function str(v: unknown): string | null {
  if (typeof v !== "string") return null;
  const trimmed = v.trim();
  return trimmed.length > 0 ? trimmed : null;
}

function num(v: unknown): number | null {
  return typeof v === "number" && Number.isFinite(v) ? v : null;
}

function isRawTitle(name: string): boolean {
  const t = name.trim();
  if (!t) return true;
  if (/^[a-z]/.test(t)) return true;
  if (t.includes(".") || t.includes("_")) return true;
  return false;
}

function isGenericReason(text: string | undefined): boolean {
  if (!text) return true;
  const lower = text.trim().toLowerCase();
  if (GENERIC_REASONS.has(lower)) return true;
  return /configuration\.\s*changes can be restored from snapshots\.?$/i.test(lower);
}

/** Classify a normalized backend item into its exact UI eligibility state. */
export function classifyDebloatState(item: {
  done?: boolean | undefined;
  ineligible?: boolean | undefined;
  isApplied?: boolean | undefined;
  risk?: string | undefined;
  eligibilityState?: string | undefined;
  reason?: string | undefined;
}): OptItemState {
  if (item.done && !item.ineligible) return item.isApplied ? "applied" : "optimal";
  if (!item.ineligible && !item.done) return "eligible";

  const raw = String(item.eligibilityState ?? "").toUpperCase();
  const risk = String(item.risk ?? "").toUpperCase();
  const reason = String(item.reason ?? "").toLowerCase();

  if (
    raw === "REQUIRES_ADMIN" ||
    raw === "REQUIRES_ELEVATION" ||
    raw === "PERMISSION_REQUIRED"
  ) {
    return "requires_admin";
  }
  if (
    raw === "PENDING_REBOOT" ||
    raw === "RESTART_REQUIRED" ||
    raw === "REQUIRES_REBOOT"
  ) {
    return "pending_reboot";
  }
  if (raw === "FAILED" || raw === "FAILED_VALIDATION" || raw === "EXECUTION_FAILED") {
    return "failed";
  }
  if (
    risk === "PROTECTED" ||
    raw === "PROTECTED" ||
    raw === "PROTECTED_BY_POLICY" ||
    raw === "BLOCKED_BY_SAFETY" ||
    raw === "BLOCKED" ||
    reason.includes("protected")
  ) {
    return "protected";
  }
  if (
    raw === "UNSUPPORTED" ||
    raw === "UNSUPPORTED_HARDWARE" ||
    raw === "UNSUPPORTED_OS" ||
    raw === "NOT_INSTALLED" ||
    raw === "NOT_APPLICABLE" ||
    raw === "DEPENDENCY_MISSING" ||
    reason.includes("unsupported") ||
    reason.includes("not installed")
  ) {
    return "unsupported";
  }
  return "ineligible";
}

/**
 * Normalize and enrich the unified Debloat catalog from a real backend `tier:scan` response.
 * Combines `items`, `excludedItems`, `deferredItems`, and optional `toolboxTasks` / `toolboxItems`
 * without inventing entries.
 */
export function normalizeDebloatCatalog(raw: unknown): {
  items: DebloatCatalogItem[];
  summary: DebloatCatalogSummary;
  hardwareSummary: string | null;
  windowsVersion: string | null;
} {
  const obj = asRec(raw);
  const extraToolbox = obj
    ? [
        ...(Array.isArray(obj["toolboxTasks"]) ? obj["toolboxTasks"] : []),
        ...(Array.isArray(obj["toolboxItems"]) ? obj["toolboxItems"] : []),
      ]
    : [];

  const mergedInput =
    obj && extraToolbox.length > 0
      ? {
          ...obj,
          items: [...(Array.isArray(obj["items"]) ? obj["items"] : []), ...extraToolbox],
        }
      : raw;

  const norm = normalizeOptimizationCatalog(mergedInput, "debloat-center");

  const items: DebloatCatalogItem[] = norm.items.map((ni: CanonicalOptimizationItem) => {
    const meta = DEBLOAT_ITEM_METADATA[ni.id.toLowerCase()];
    const name = meta && isRawTitle(ni.name) ? meta.title : ni.name;
    const rawDesc = !isGenericReason(ni.description)
      ? ni.description
      : !isGenericReason(ni.applicabilityReason)
        ? (ni.applicabilityReason as string)
        : !isGenericReason(ni.reason)
          ? (ni.reason as string)
          : undefined;
    const description = rawDesc ?? meta?.desc ?? "Evaluated by the Windows Debloat engine.";
    const state = classifyDebloatState({
      done: ni.done,
      ineligible: ni.ineligible,
      isApplied: ni.isApplied,
      risk: ni.risk,
      eligibilityState: ni.eligibilityState,
      reason: ni.reason ?? ni.applicabilityReason,
    });
    const normalizedCat = (ni.category || meta?.cat || "GENERAL").toUpperCase();
    return {
      id: ni.id,
      name,
      description,
      cat: normalizedCat,
      risk: ni.risk as Risk,
      scope: ni.scope,
      done: ni.done,
      ineligible: ni.ineligible ? true : undefined,
      isApplied: ni.isApplied ? true : undefined,
      reason: ni.reason ?? ni.applicabilityReason,
      currentValue: ni.currentState,
      targetValue: ni.targetValue,
      eligibilityState: ni.eligibilityState,
      state,
    };
  });

  const eligibleItems = items.filter((i) => i.state === "eligible");
  const optimizedItems = items.filter((i) => i.state === "optimal" || i.state === "applied");
  const unsupportedItems = items.filter((i) => i.state === "unsupported");
  const protectedItems = items.filter((i) => i.state === "protected" || i.state === "ineligible");

  const eligibleCount = obj ? (num(pick(obj, "eligibleCount", "EligibleCount")) ?? eligibleItems.length) : eligibleItems.length;
  const optimizedCount = obj
    ? (num(pick(obj, "alreadyOptimizedCount", "AlreadyOptimizedCount")) ?? optimizedItems.length)
    : optimizedItems.length;
  const unsupportedCount = obj
    ? (num(pick(obj, "unsupportedCount", "UnsupportedCount")) ?? unsupportedItems.length)
    : unsupportedItems.length;
  const reportedIneligible = obj ? num(pick(obj, "ineligibleCount", "IneligibleCount")) : null;
  const protectedCount = obj
    ? (num(pick(obj, "protectedCount", "ProtectedCount")) ?? reportedIneligible ?? protectedItems.length)
    : protectedItems.length;
  const total = obj
    ? (num(pick(obj, "totalCatalogCount", "TotalCatalogCount")) ??
      eligibleCount + optimizedCount + protectedCount + unsupportedCount)
    : items.length;

  const summary: DebloatCatalogSummary = {
    total,
    eligible: eligibleCount,
    optimized: optimizedCount,
    protectedCount,
    unsupportedCount,
    ineligibleCount: protectedCount + unsupportedCount,
    safe: eligibleItems.filter((i) => i.risk === "SAFE" || i.risk === "LOW").length,
    medium: eligibleItems.filter((i) => i.risk === "MEDIUM").length,
    high: eligibleItems.filter((i) => i.risk === "HIGH").length,
  };

  return {
    items,
    summary,
    hardwareSummary: norm.hardwareSummary ?? (obj ? str(pick(obj, "summary")) : null),
    windowsVersion: formatWindowsVersion(raw),
  };
}

export function filterDebloatCatalog(
  items: DebloatCatalogItem[],
  scope: DebloatCatalogScope,
  category: string,
  query: string,
): DebloatCatalogItem[] {
  const q = query.trim().toLowerCase();
  return items.filter((item) => {
    if (scope === "ELIGIBLE" && item.state !== "eligible") return false;
    if (scope === "OPTIMIZED" && item.state !== "optimal" && item.state !== "applied") return false;
    if (scope === "PROTECTED" && item.state !== "protected" && item.state !== "ineligible") return false;
    if (scope === "UNSUPPORTED" && item.state !== "unsupported") return false;
    if (category !== "ALL" && item.cat !== category) return false;
    if (!q) return true;
    return [item.name, item.description, item.id, item.cat, item.reason]
      .filter(Boolean)
      .join(" ")
      .toLowerCase()
      .includes(q);
  });
}

/** Extract a clean Windows 10/11 version + build label from backend info payloads. */
export function formatWindowsVersion(raw: unknown): string | null {
  const r = asRec(raw);
  if (!r) return null;
  const hw = asRec(r["hardware"]) ?? r;
  const osName = str(pick(hw, "osName", "OsName", "windowsVersion", "WindowsVersion", "osVersion", "OsVersion"));
  const osBuild = str(pick(hw, "osBuild", "OsBuild", "buildNumber", "BuildNumber", "windowsBuild"));
  if (!osName && !osBuild) return null;
  if (osName && osBuild && !osName.includes(osBuild)) {
    return `${osName} · Build ${osBuild}`;
  }
  return osName ?? `Windows · Build ${osBuild}`;
}

/* ── Installed Applications (real backend inventory only) ── */

export function normalizeInstalledApp(raw: unknown): InstalledApp | null {
  const r = asRec(raw);
  if (!r) return null;
  const id = str(pick(r, "appKey", "AppKey", "id", "Id", "appId", "AppId", "packageId", "PackageId", "packageFamilyName", "packageFullName", "productCode", "name", "displayName"));
  if (!id) return null;
  const name = str(pick(r, "displayName", "DisplayName", "name", "Name")) ?? id;
  const publisher = str(pick(r, "publisher", "Publisher", "vendor", "Vendor", "author"));
  const version = str(pick(r, "version", "Version", "displayVersion", "DisplayVersion"));
  const installType = str(pick(r, "installSourceType", "InstallSourceType", "installType", "InstallType", "packageType", "PackageType", "category", "Category", "type", "Type", "source"));
  const reason = str(pick(r, "eligibilityReason", "EligibilityReason", "reason", "Reason", "protectionReason"));
  const iconUrl = str(pick(r, "iconUrl", "IconUrl", "iconDataUrl"));
  const isRunning = r["isRunning"] === true || r["IsRunning"] === true;
  const runningProcessNamesRaw = pick(r, "runningProcessNames", "RunningProcessNames");
  const runningProcessNames = Array.isArray(runningProcessNamesRaw)
    ? runningProcessNamesRaw.filter((x): x is string => typeof x === "string" && x.trim().length > 0)
    : undefined;

  const rawState = String(
    pick(r, "eligibilityState", "EligibilityState", "classification", "Classification", "status", "Status") ?? "",
  ).toUpperCase();
  const classification = str(pick(r, "classification", "Classification"));
  const isProtectedFlag =
    r["isProtected"] === true ||
    r["protected"] === true ||
    r["Protected"] === true ||
    rawState === "PROTECTED" ||
    rawState === "PROTECTED_BY_POLICY" ||
    rawState === "SYSTEM_PROTECTED";
  const isUnsupportedFlag =
    r["unsupported"] === true ||
    r["isUnsupported"] === true ||
    rawState === "UNSUPPORTED" ||
    rawState === "NOT_UNINSTALLABLE" ||
    rawState === "INELIGIBLE" ||
    rawState === "RESTART_REQUIRED" ||
    rawState === "UNINSTALL_IN_PROGRESS";
  const canUninstallExplicit =
    typeof r["canUninstall"] === "boolean"
      ? r["canUninstall"]
      : typeof r["CanUninstall"] === "boolean"
        ? (r["CanUninstall"] as boolean)
        : typeof r["eligible"] === "boolean"
          ? r["eligible"]
          : typeof r["isEligible"] === "boolean"
            ? (r["isEligible"] as boolean)
            : null;

  let eligibility: InstalledAppEligibility;
  if (isProtectedFlag) {
    eligibility = "protected";
  } else if (isUnsupportedFlag || canUninstallExplicit === false) {
    eligibility = "unsupported";
  } else if (
    canUninstallExplicit === true ||
    rawState === "ELIGIBLE" ||
    rawState === "UNINSTALLABLE" ||
    rawState === "UNINSTALL_FAILED" ||
    rawState === "SAFE" ||
    rawState === "REMOVABLE"
  ) {
    eligibility = "eligible";
  } else {
    // Unclassified entries default to unsupported so the UI never offers uninstall on unknown state.
    eligibility = "unsupported";
  }

  const installedUsersRaw = pick(r, "installedUsers", "InstalledUsers");
  const installedUsers = Array.isArray(installedUsersRaw)
    ? installedUsersRaw.filter((x): x is string => typeof x === "string" && x.trim().length > 0)
    : undefined;

  return {
    id,
    name,
    publisher,
    version,
    installType,
    eligibility,
    canUninstall: canUninstallExplicit ?? eligibility === "eligible",
    reason,
    iconUrl,
    isRunning,
    runningProcessNames,
    uninstallMechanism: str(pick(r, "uninstallMechanism", "UninstallMechanism")),
    uninstallCommandDisplay: str(pick(r, "uninstallCommandDisplay", "UninstallCommandDisplay")),
    installLocation: str(pick(r, "installLocation", "InstallLocation")),
    installDate: str(pick(r, "installDate", "InstallDate")),
    scope: str(pick(r, "scope", "Scope")),
    protectionRuleCode: str(pick(r, "protectionRuleCode", "ProtectionRuleCode")),
    classification: classification ?? rawState,
    hasSafeguardWarning: r["hasSafeguardWarning"] === true || r["HasSafeguardWarning"] === true,
    safeguardWarningMessage: str(pick(r, "safeguardWarningMessage", "SafeguardWarningMessage")),
    requiresElevation: r["requiresElevation"] === true || r["RequiresElevation"] === true,
    isProvisioned: r["isProvisioned"] === true || r["IsProvisioned"] === true,
    installedUsers,
  };
}

export function normalizeInstalledAppsResponse(raw: unknown): InstalledApp[] | null {
  if (Array.isArray(raw)) {
    const out: InstalledApp[] = [];
    const seen = new Set<string>();
    for (const row of raw) {
      const app = normalizeInstalledApp(row);
      if (app && !seen.has(app.id.toLowerCase())) {
        seen.add(app.id.toLowerCase());
        out.push(app);
      }
    }
    return out;
  }
  const obj = asRec(raw);
  if (!obj) return null;
  const list = pick(obj, "installedApps", "InstalledApps", "applications", "Applications", "apps", "Apps", "packages", "Packages");
  if (!Array.isArray(list)) return null;
  return normalizeInstalledAppsResponse(list);
}

export function filterInstalledApps(
  apps: InstalledApp[],
  filter: InstalledAppFilter,
  query: string,
): InstalledApp[] {
  const q = query.trim().toLowerCase();
  return apps.filter((app) => {
    if (filter === "Eligible" && app.eligibility !== "eligible") return false;
    if (filter === "Protected" && app.eligibility !== "protected") return false;
    if (filter === "Unsupported" && app.eligibility !== "unsupported") return false;
    if (!q) return true;
    return [app.name, app.publisher, app.id, app.installType]
      .filter(Boolean)
      .join(" ")
      .toLowerCase()
      .includes(q);
  });
}

export function computeInstalledAppStats(apps: InstalledApp[], selectedIds: Set<string>): InstalledAppStats {
  let eligible = 0;
  let protectedCount = 0;
  let unsupportedCount = 0;
  let selected = 0;
  for (const app of apps) {
    if (app.eligibility === "eligible") {
      eligible += 1;
      if (selectedIds.has(app.id)) selected += 1;
    } else if (app.eligibility === "protected") {
      protectedCount += 1;
    } else {
      unsupportedCount += 1;
    }
  }
  return { total: apps.length, eligible, protectedCount, unsupportedCount, selected };
}

export function appInitials(name: string): string {
  const parts = name.trim().split(/[\s._-]+/).filter(Boolean);
  if (parts.length === 0) return "?";
  const first = parts[0] ?? "";
  const second = parts[1];
  if (second) return `${first[0] ?? ""}${second[0] ?? ""}`.toUpperCase();
  return first.slice(0, 2).toUpperCase();
}

export function normalizeUninstallResult(
  raw: unknown,
  requested: InstalledApp[],
): UninstallOutcome {
  const byId = new Map(requested.map((a) => [a.id.toLowerCase(), a]));
  const r = asRec(raw);
  const rows = Array.isArray(raw)
    ? raw
    : r && Array.isArray(pick(r, "results", "Results", "operations", "Operations", "apps", "Apps"))
      ? (pick(r, "results", "Results", "operations", "Operations", "apps", "Apps") as unknown[])
      : [];

  const verified: string[] = [];
  const failed: Array<{ id: string; name: string; reason: string }> = [];
  const skipped: Array<{ id: string; name: string; reason: string }> = [];

  for (const row of rows) {
    const rec = asRec(row);
    if (!rec) continue;
    const id = str(pick(rec, "id", "Id", "appId", "AppId", "packageId", "PackageId")) ?? "";
    const match = byId.get(id.toLowerCase());
    const name = str(pick(rec, "name", "displayName")) ?? match?.name ?? id;
    const st = String(pick(rec, "status", "Status", "outcome", "Outcome") ?? "").toLowerCase();
    const isAlreadyUninst = st === "already_uninstalled";
    const isVerified =
      isAlreadyUninst ||
      rec["verified"] === true ||
      rec["Verified"] === true ||
      rec["removed"] === true ||
      st === "uninstall_success" ||
      st === "removed" ||
      st === "verified" ||
      st === "succeeded" ||
      st === "success";
    const isSkipped =
      st === "user_cancelled" ||
      st === "unsupported_uninstaller" ||
      st === "blocked_by_policy" ||
      st.includes("skip") ||
      st.includes("protect") ||
      st.includes("not_found");
    const reason = str(pick(rec, "reason", "Reason", "error", "Error", "message", "Message")) ?? "Removal failed";
    if (isVerified) {
      verified.push(name);
    } else if (isSkipped) {
      skipped.push({ id: id || name, name, reason });
    } else {
      failed.push({ id: id || name, name, reason });
    }
  }

  const msg = r ? str(pick(r, "message", "Message")) : null;
  if (rows.length === 0 && r) {
    if (r["success"] === false || r["ok"] === false) {
      const errMsg = str(pick(r, "error", "Error", "message", "Message")) ?? "Uninstall request failed.";
      for (const app of requested) failed.push({ id: app.id, name: app.name, reason: errMsg });
    } else if (r["verified"] === true || r["removedCount"] === requested.length) {
      for (const app of requested) verified.push(app.name);
    }
  }

  const summaryMsg =
    msg ??
    (failed.length > 0 && verified.length === 0
      ? `Failed to uninstall ${failed.length} application${failed.length === 1 ? "" : "s"}.`
      : failed.length > 0
        ? `${verified.length} removed, ${failed.length} failed.`
        : verified.length > 0
          ? `${verified.length} application${verified.length === 1 ? "" : "s"} removed and verified.`
          : "No applications were removed.");

  return { verified, failed, skipped, message: summaryMsg };
}

/* ── Live Activity (real backend events only) ── */

const MAX_ACTIVITY = 60;

export function inferActivityKind(eventCode: string | null, text: string): ActivityKind {
  const s = `${eventCode ?? ""} ${text}`.toLowerCase();
  if (/uninstall|removal|removed app/.test(s)) return "uninstall";
  if (/application|installed app|app inventory|detected \d+ app/.test(s)) return "apps";
  if (/eligib|protected|unsupported|policy|classif/.test(s)) return "eligibility";
  if (/optimiz|execut|verif|appli|skip|fail|current operation/.test(s)) return "optimize";
  return "scan";
}

export function normalizeDebloatActivityEvent(raw: unknown): DebloatActivityEntry | null {
  const r = asRec(raw);
  if (!r) return null;
  const title = str(pick(r, "title", "Title", "operation", "Operation", "currentOperation", "message", "Message"));
  if (!title) return null;
  const detail = str(pick(r, "detail", "Detail", "description", "Description", "reason", "Reason")) ??
    (str(pick(r, "title", "Title")) ? str(pick(r, "message", "Message")) : null);
  const eventCode = str(pick(r, "event", "Event", "type", "Type", "category", "Category"));
  const rawLevel = String(pick(r, "level", "Level", "severity", "Severity", "status", "Status") ?? "").toLowerCase();
  const level: ActivityLevel =
    rawLevel.includes("err") || rawLevel.includes("fail")
      ? "error"
      : rawLevel.includes("warn") || rawLevel.includes("skip")
        ? "warning"
        : rawLevel.includes("succ") || rawLevel.includes("verif") || rawLevel.includes("ok") || rawLevel.includes("complet")
          ? "success"
          : "info";

  const ts = str(pick(r, "timestamp", "Timestamp", "at")) ?? new Date().toISOString();
  const id = str(pick(r, "id", "Id")) ?? `${ts}-${title.slice(0, 24)}`;

  return {
    id,
    timestamp: ts,
    kind: inferActivityKind(eventCode, `${title} ${detail ?? ""}`),
    level,
    title,
    detail: detail ?? undefined,
  };
}

export function appendActivity(
  list: DebloatActivityEntry[],
  entry: DebloatActivityEntry,
): DebloatActivityEntry[] {
  if (list.some((e) => e.id === entry.id)) return list;
  return [entry, ...list].slice(0, MAX_ACTIVITY);
}

export function formatActivityClock(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "—";
  return d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
}