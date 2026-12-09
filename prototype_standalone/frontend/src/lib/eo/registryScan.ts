import type { PageScanPhase } from "./pageScan";

export interface ScannedRegistryItem {
  id: string;
  name: string;
  category: string | null;
  applicable: boolean | null;
  canApply: boolean | null;
  alreadyOptimized: boolean | null;
  diagnosticOnly: boolean | null;
  status: string | null;
  hardwareGated: boolean | null;
  restartRequired: boolean | null;
  current: string | null;
  target: string | null;
  path: string | null;
  risk: string | null;
  verification: string | null;
  raw: Record<string, unknown>;
}

export interface RegistryScanResult {
  items: ScannedRegistryItem[];
  counts: { total: number | null; applicable: number | null; hardwareGated: number | null; restart: number | null };
  hardware: Record<string, unknown> | null;
}

const record = (value: unknown): Record<string, unknown> | null =>
  value !== null && typeof value === "object" && !Array.isArray(value) ? value as Record<string, unknown> : null;
const text = (...values: unknown[]): string | null => {
  const value = values.find((v) => typeof v === "string" && v.length > 0);
  return typeof value === "string" ? value : null;
};
const flag = (...values: unknown[]): boolean | null => {
  const value = values.find((v) => typeof v === "boolean");
  return typeof value === "boolean" ? value : null;
};
const count = (...values: unknown[]): number | null => {
  const value = values.find((v) => typeof v === "number" && Number.isSafeInteger(v) && v >= 0);
  return typeof value === "number" ? value : null;
};

/** Only a successful RPC containing a real inventory can populate the page. No catalog merge. */
export function parseRegistryScan(response: unknown): RegistryScanResult {
  const obj = record(response);
  if (obj?.["success"] === false || obj?.["Success"] === false) {
    throw new Error(text(obj["message"], obj["Message"]) ?? "Registry scan failed.");
  }
  const rows: unknown = Array.isArray(response) ? response : (obj?.["items"] ?? obj?.["Items"]);
  if (!Array.isArray(rows)) throw new Error("Registry scan did not return an inventory.");
  const items = rows.map((row): ScannedRegistryItem => {
    const item = record(row);
    const id = text(item?.["id"], item?.["Id"]);
    if (!item || !id) throw new Error("Registry scan returned an invalid entry.");
    const category = text(
      item["categoryDisplayName"], item["CategoryDisplayName"],
      item["category"], item["Category"],
      item["group"], item["Group"],
    );
    const risk = text(item["riskLevel"], item["RiskLevel"], item["risk"], item["Risk"]);
    const rawStatus = text(item["status"], item["Status"], item["eligibilityState"], item["EligibilityState"]);
    const statusUpper = rawStatus?.toUpperCase() ?? "";
    const applicable =
      flag(item["isApplicable"], item["IsApplicable"], item["applicable"], item["Applicable"]) ??
      (statusUpper === "NOTAPPLICABLE" || statusUpper === "NOT_APPLICABLE" || statusUpper === "UNSUPPORTED"
        ? false
        : statusUpper === "RECOMMENDED" ||
          statusUpper === "ALREADYCONFIGURED" ||
          statusUpper === "ALREADY_CONFIGURED" ||
          statusUpper === "ALREADY_OPTIMIZED" ||
          statusUpper === "ALREADY_OPTIMAL" ||
          statusUpper === "REQUIRESRESTART" ||
          statusUpper === "REQUIRES_RESTART" ||
          statusUpper === "VERIFIED" ||
          statusUpper === "ELIGIBLE" ||
          statusUpper === "PENDING"
          ? true
          : null);
    const rawCanApply = flag(item["canApply"], item["CanApply"], item["actionable"], item["Actionable"], item["isEligible"], item["IsEligible"]);
    const alreadyOptimized =
      flag(item["alreadyOptimized"], item["AlreadyOptimized"]) ??
      (statusUpper === "ALREADYCONFIGURED" ||
      statusUpper === "ALREADY_CONFIGURED" ||
      statusUpper === "ALREADY_OPTIMIZED" ||
      statusUpper === "ALREADY_OPTIMAL" ||
      statusUpper === "VERIFIED" ||
      statusUpper === "OPTIMIZED"
        ? true
        : rawStatus
          ? false
          : null);
    const diagnosticOnly =
      flag(item["diagnosticOnly"], item["DiagnosticOnly"]) ??
      (risk?.toUpperCase() === "DIAGNOSTICONLY" || category?.toUpperCase() === "DIAGNOSTIC" ? true : null);
    const canApply =
      rawCanApply ??
      (applicable === true && diagnosticOnly !== true && alreadyOptimized !== true && statusUpper !== ""
        ? statusUpper === "RECOMMENDED" || statusUpper === "FAILED" || statusUpper === "ELIGIBLE" || statusUpper === "PENDING"
        : null);
    const hardwareCompatible = flag(
      item["isHardwareCompatible"],
      item["IsHardwareCompatible"],
      item["hardwareCompatible"],
      item["HardwareCompatible"],
    );
    return {
      id,
      name: text(
        item["displayName"], item["DisplayName"],
        item["name"], item["Name"],
        item["title"], item["Title"],
        item["valueName"], item["ValueName"],
      ) ?? id,
      category,
      applicable,
      canApply,
      alreadyOptimized,
      diagnosticOnly,
      status: rawStatus,
      hardwareGated:
        flag(item["hardwareGated"], item["HardwareGated"], item["isHardwareGated"], item["IsHardwareGated"]) ??
        (hardwareCompatible === null ? null : !hardwareCompatible),
      restartRequired: flag(item["restartRequired"], item["RestartRequired"], item["requiresRestart"], item["RequiresRestart"], item["restart"], item["Restart"]),
      current: text(
        item["currentValueDisplay"], item["CurrentValueDisplay"],
        item["currentValue"], item["CurrentValue"],
        item["current"], item["Current"],
      ),
      target: text(
        item["candidateValueDisplay"], item["CandidateValueDisplay"],
        item["targetValueDisplay"], item["TargetValueDisplay"],
        item["targetValue"], item["TargetValue"],
        item["target"], item["Target"],
      ),
      path: text(item["registryPath"], item["RegistryPath"], item["path"], item["Path"]),
      risk,
      verification: text(item["verificationMethod"], item["VerificationMethod"]),
      raw: item,
    };
  });
  if (new Set(items.map((item) => item.id)).size !== items.length) throw new Error("Registry scan returned duplicate entries.");
  const counts = record(obj?.["counts"] ?? obj?.["Counts"]) ?? obj;
  const eligibilityReported = items.every((item) => item.applicable !== null);
  const hardwareReported = items.every((item) => item.hardwareGated !== null);
  const restartReported = eligibilityReported && items.every((item) => item.applicable === false || item.restartRequired !== null);
  return {
    items,
    counts: {
      total: count(counts?.["total"], counts?.["Total"], counts?.["totalCount"], counts?.["TotalCount"]) ?? items.length,
      applicable:
        count(counts?.["applicable"], counts?.["Applicable"], counts?.["applicableCount"], counts?.["ApplicableCount"]) ??
        (eligibilityReported
          ? items.filter(
              (item) =>
                item.applicable === true &&
                item.diagnosticOnly !== true &&
                item.alreadyOptimized !== true &&
                (item.canApply !== null ? item.canApply === true : true),
            ).length
          : null),
      hardwareGated: count(counts?.["hardwareGated"], counts?.["HardwareGated"], counts?.["hardwareGatedCount"], counts?.["HardwareGatedCount"]) ?? (hardwareReported ? items.filter((item) => item.hardwareGated === true).length : null),
      restart: count(counts?.["restart"], counts?.["Restart"], counts?.["restartRequiredCount"], counts?.["RestartRequiredCount"]) ?? (restartReported ? items.filter((item) => item.applicable === true && item.restartRequired === true).length : null),
    },
    hardware: record(obj?.["hardware"] ?? obj?.["Hardware"]),
  };
}

/** Old results are never current during a new scan, failure, or connection loss. */
export function currentRegistryScan(connected: boolean, phase: PageScanPhase, result: RegistryScanResult | null) {
  return connected && phase === "done" ? result : null;
}

export function registryScanLabel(connected: boolean, phase: PageScanPhase, available: boolean) {
  if (!connected) return "Not scanned";
  if (phase === "scanning") return "Scanning";
  if (phase === "error") return "Scan failed";
  return phase === "done" && available ? "Scanned" : "Not scanned";
}

export function combinedRegistryCount(a: number | null | undefined, b: number | null | undefined): number | "—" {
  return a !== null && a !== undefined && b !== null && b !== undefined ? a + b : "—";
}