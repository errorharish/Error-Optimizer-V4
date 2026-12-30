import { sendHostRequest } from "@/lib/eo/hostRpc";
import { isDesktopApp } from "@/lib/eo/nativeBridge";

/** Desktop integration contract. The host supplies these operations; no web demo grants licenses. */
export type LicenseStatus = "valid" | "not-found" | "invalid" | "expired" | "revoked";
export type LicenseResult = { status: LicenseStatus; expiresAt?: string };
export interface LicensingAdapter {
  check(signal: AbortSignal): Promise<LicenseResult>;
  activate(key: string, signal: AbortSignal): Promise<void>;
  validate(signal: AbortSignal): Promise<LicenseResult>;
}
declare global {
  interface Window {
    errorOptimizerLicensing?: LicensingAdapter;
  }
}

type BackendLicenseSnapshot = {
  isLicensed?: boolean;
  IsLicensed?: boolean;
  status?: string | number;
  Status?: string | number;
  expiresAtUtc?: string;
  ExpiresAtUtc?: string;
  failureReason?: string;
  FailureReason?: string;
};

function mapBackendStatus(raw: BackendLicenseSnapshot | null | undefined): LicenseResult {
  if (!raw || typeof raw !== "object") {
    throw new Error("Unsupported licensing response");
  }
  const isLicensed = raw.isLicensed ?? raw.IsLicensed ?? false;
  const rawStatus = raw.status ?? raw.Status ?? "";
  const statusStr = String(rawStatus).trim();
  const statusUpper = statusStr.toUpperCase();
  const expiresAt = raw.expiresAtUtc ?? raw.ExpiresAtUtc;

  if ((isLicensed && (statusUpper === "ACTIVE" || statusUpper === "2")) || statusUpper === "VALID") {
    return expiresAt ? { status: "valid", expiresAt } : { status: "valid" };
  }
  if (statusUpper === "UNACTIVATED" || statusUpper === "0" || statusUpper === "NOT-FOUND") {
    return { status: "not-found" };
  }
  if (statusUpper === "EXPIRED" || statusUpper === "4") {
    return { status: "expired" };
  }
  if (
    statusUpper === "BANNED" ||
    statusUpper === "5" ||
    statusUpper === "PAUSED" ||
    statusUpper === "6" ||
    statusUpper === "SESSIONTERMINATED" ||
    statusUpper === "13" ||
    statusUpper === "REVOKED"
  ) {
    return { status: "revoked" };
  }
  if (
    statusUpper === "NETWORKERROR" ||
    statusUpper === "12" ||
    statusUpper === "MAINTENANCE" ||
    statusUpper === "11"
  ) {
    throw new Error(raw.failureReason ?? raw.FailureReason ?? "Licensing service unreachable.");
  }
  if (
    statusUpper === "INVALIDKEY" ||
    statusUpper === "3" ||
    statusUpper === "HWIDMISMATCH" ||
    statusUpper === "7" ||
    statusUpper === "DEVICELIMITREACHED" ||
    statusUpper === "8" ||
    statusUpper === "RESETCOOLDOWN" ||
    statusUpper === "9" ||
    statusUpper === "SELFRESETDISABLED" ||
    statusUpper === "10" ||
    statusUpper === "INVALID"
  ) {
    return { status: "invalid" };
  }
  throw new Error("Unsupported licensing response");
}

function isValidatingStatus(raw: BackendLicenseSnapshot | null | undefined): boolean {
  if (!raw || typeof raw !== "object") return false;
  const s = String(raw.status ?? raw.Status ?? "").trim().toUpperCase();
  return s === "VALIDATING" || s === "1";
}

async function queryBackendLicenseStatus(signal: AbortSignal): Promise<LicenseResult> {
  const deadline = Date.now() + 18000;
  let snap = await sendHostRequest<BackendLicenseSnapshot>("license:status", undefined, 15000);
  while (isValidatingStatus(snap) && !signal.aborted && Date.now() < deadline) {
    await new Promise<void>((resolve) => {
      const t = setTimeout(resolve, 300);
      signal.addEventListener("abort", () => { clearTimeout(t); resolve(); }, { once: true });
    });
    if (signal.aborted) break;
    snap = await sendHostRequest<BackendLicenseSnapshot>("license:status", undefined, 15000);
  }
  if (signal.aborted) throw new Error("Cancelled");
  if (isValidatingStatus(snap)) {
    throw new Error("License validation timed out.");
  }
  return mapBackendStatus(snap);
}

const desktopHostAdapter: LicensingAdapter = {
  async check(signal: AbortSignal): Promise<LicenseResult> {
    return queryBackendLicenseStatus(signal);
  },
  async activate(key: string, _signal: AbortSignal): Promise<void> {
    await sendHostRequest<Record<string, unknown>>(
      "license:activate",
      { licenseKey: key, rememberKey: true },
      20000,
    );
  },
  async validate(signal: AbortSignal): Promise<LicenseResult> {
    return queryBackendLicenseStatus(signal);
  },
};

export function getLicensingAdapter(): LicensingAdapter | null {
  const adapter = window.errorOptimizerLicensing;
  if (
    adapter &&
    typeof adapter.check === "function" &&
    typeof adapter.activate === "function" &&
    typeof adapter.validate === "function"
  ) {
    return adapter;
  }
  return isDesktopApp() ? desktopHostAdapter : null;
}

export function parseLicenseResult(result: unknown): LicenseResult {
  if (
    !result ||
    typeof result !== "object" ||
    !("status" in result) ||
    !["valid", "not-found", "invalid", "expired", "revoked"].includes(String(result.status))
  ) {
    throw new Error("Unsupported licensing response");
  }
  return { status: result.status as LicenseStatus };
}

export function licenseKeyError(key: string): string | null {
  return key.trim() ? null : "Enter your license key to continue.";
}
