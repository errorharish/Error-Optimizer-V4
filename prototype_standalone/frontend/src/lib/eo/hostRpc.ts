// Shared WebView2 RPC transport & backend result normalizers (100% non-visual).
import { isDesktopApp } from "./nativeBridge";
import { ensureBackendHandshake, getConnectionSnapshot } from "./connectionStore";
import { parseHostResult, type ExecutionResult, type OperationResult } from "./executionResult";
import {
  normalizeOptimizationCatalog,
  type CatalogNormalizationResult,
  type CanonicalOptimizationItem,
} from "./catalogContract";

export { normalizeOptimizationCatalog, type CatalogNormalizationResult, type CanonicalOptimizationItem };

export function normalizeBackendScanResponse(
  raw: unknown,
  sourceContext = "backend",
): CatalogNormalizationResult {
  return normalizeOptimizationCatalog(raw, sourceContext);
}

interface WebViewPort {
  postMessage: (message: string) => void;
  addEventListener?: (type: "message", handler: (event: { data: unknown }) => void) => void;
  removeEventListener?: (type: "message", handler: (event: { data: unknown }) => void) => void;
}

let rpcSeq = 0;

function getWebView(): WebViewPort | null {
  if (typeof window === "undefined") return null;
  return (window.chrome?.webview as WebViewPort | undefined) ?? null;
}

export function parseHostMessageData(raw: unknown): Record<string, unknown> | null {
  let parsed = raw;
  if (typeof parsed === "string") {
    try {
      parsed = JSON.parse(parsed);
    } catch {
      return null;
    }
  }
  return parsed && typeof parsed === "object" ? (parsed as Record<string, unknown>) : null;
}

export function postHostFireAndForget(action: string, payload?: Record<string, unknown>): void {
  const wv = getWebView();
  if (!wv) return;
  try {
    wv.postMessage(JSON.stringify(payload ? { action, ...payload } : { action }));
  } catch {
    /* ignore WebView teardown races */
  }
}

export function assertHostActionSucceeded(res: unknown, fallbackError = "The Windows backend declined this operation."): void {
  if (!res || typeof res !== "object") return;
  const r = res as Record<string, unknown>;
  if (r["ok"] === false || r["success"] === false || r["Success"] === false) {
    const err =
      (typeof r["error"] === "string" && r["error"].trim()) ||
      (typeof r["Error"] === "string" && r["Error"].trim()) ||
      (typeof r["message"] === "string" && r["message"].trim()) ||
      (typeof r["Message"] === "string" && r["Message"].trim()) ||
      fallbackError;
    throw new Error(err);
  }
}

export async function sendHostRequest<T = unknown>(
  action: string,
  payload?: unknown,
  timeoutMs = 60000,
): Promise<T> {
  if (!isDesktopApp()) {
    throw new Error("Windows desktop host bridge is not connected.");
  }

  // Ensure initial handshake completed before dispatching feature RPCs.
  if (action !== "host:handshake" && action !== "service:health") {
    const snap = getConnectionSnapshot();
    if (snap.phase === "INITIALIZING" || snap.phase === "CONNECTING") {
      await ensureBackendHandshake();
    }
  }

  return new Promise<T>((resolve, reject) => {
    const wv = getWebView();
    if (!wv) {
      reject(new Error("Windows desktop host bridge is not connected."));
      return;
    }

    const id = `rpc-${++rpcSeq}-${Date.now()}`;
    let settled = false;

    const cleanup = () => {
      window.clearTimeout(timer);
      wv.removeEventListener?.("message", onMessage);
    };

    const onMessage = (event: { data: unknown }) => {
      if (settled) return;
      const msg = parseHostMessageData(event.data);
      if (!msg || msg["id"] !== id) return;

      settled = true;
      cleanup();

      if (msg["ok"] === false) {
        const rawErr = msg["error"];
        const errText =
          typeof rawErr === "string" && rawErr.trim()
            ? rawErr
            : `Backend action '${action}' failed.`;
        reject(new Error(errText));
        return;
      }

      resolve((msg["result"] !== undefined ? msg["result"] : msg) as T);
    };

    const timer = window.setTimeout(() => {
      if (settled) return;
      settled = true;
      cleanup();
      reject(new Error(`Timed out waiting for Windows backend response (${action}).`));
    }, timeoutMs);

    wv.addEventListener?.("message", onMessage);
    try {
      const frame: Record<string, unknown> = { id, action };
      if (payload !== undefined) frame["payload"] = payload;
      wv.postMessage(JSON.stringify(frame));
    } catch (err) {
      if (!settled) {
        settled = true;
        cleanup();
        reject(err instanceof Error ? err : new Error(String(err)));
      }
    }
  });
}

export function subscribeHostEvent<T = Record<string, unknown>>(
  eventType: string,
  handler: (msg: T) => void,
): () => void {
  const wv = getWebView();
  if (!wv) return () => undefined;

  const onMessage = (event: { data: unknown }) => {
    const msg = parseHostMessageData(event.data);
    if (!msg) return;
    if (msg["type"] !== eventType && !(msg["type"] === "event" && msg["event"] === eventType)) return;
    handler(msg as unknown as T);
  };

  wv.addEventListener?.("message", onMessage);
  return () => wv.removeEventListener?.("message", onMessage);
}

function asRec(v: unknown): Record<string, unknown> {
  return v && typeof v === "object" ? (v as Record<string, unknown>) : {};
}

function asStr(v: unknown): string | undefined {
  return typeof v === "string" && v.trim() ? v.trim() : undefined;
}

/**
 * Normalizes any C# service / host execution payload into `ExecutionResult`
 * for `ExecutionResultPanel` & `RunModal`. Never invents synthetic success.
 */
function formatOutcomeDetail(o: Record<string, unknown>): string | undefined {
  const prevState = asStr(o["previousState"]) ?? asStr(o["PreviousState"]);
  const nextState = asStr(o["resultingState"]) ?? asStr(o["ResultingState"]);
  const prevVal = asStr(o["previousValue"]) ?? asStr(o["PreviousValue"]);
  const verVal = asStr(o["verifiedValue"]) ?? asStr(o["VerifiedValue"]);
  const tgtVal = asStr(o["targetValue"]) ?? asStr(o["TargetValue"]);
  const base =
    asStr(o["verifyDetail"]) ??
    asStr(o["verification"]) ??
    asStr(o["detail"]) ??
    asStr(o["Detail"]) ??
    asStr(o["message"]) ??
    asStr(o["Message"]) ??
    asStr(o["reason"]) ??
    asStr(o["Reason"]) ??
    asStr(o["resultText"]) ??
    asStr(o["ResultText"]);
  if (prevState && nextState) {
    return `${prevState} -> ${nextState}${base ? ` · ${base}` : ""}`;
  }
  if (verVal && tgtVal) {
    return `${prevVal ? `${prevVal} -> ` : ""}${verVal}${base ? ` · ${base}` : ""}`;
  }
  const bytes = typeof o["reclaimedBytes"] === "number" ? o["reclaimedBytes"] : undefined;
  const files = typeof o["filesDeleted"] === "number" ? o["filesDeleted"] : undefined;
  if (base) return base;
  if (bytes !== undefined && bytes > 0) {
    const mb = bytes >= 1024 * 1024 ? `${(bytes / (1024 * 1024)).toFixed(1)} MB` : `${Math.round(bytes / 1024)} KB`;
    return files !== undefined ? `Reclaimed ${mb} (${files} files)` : `Reclaimed ${mb}`;
  }
  return undefined;
}

const KNOWN_OP_TITLES: Record<string, string> = {
  "temp-windows": "Windows Temp Files",
  "temp-user": "User Temp Files",
  "temp-prefetch": "Prefetch Cache",
  "browser-chrome": "Chrome Cache",
  "browser-edge": "Edge Cache",
  "browser-firefox": "Firefox Cache",
  "mem-standby": "Clear Standby Memory",
  "sys-shader": "Clear Shader Cache",
  "sys-dns": "Flush DNS Cache",
  "recycle-bin": "Empty Recycle Bin",
};

export function normalizeBackendExecutionResult(
  raw: unknown,
  module: string,
  title: string,
  requestedTitles: readonly { id: string; title: string }[] = [],
  durationMs?: number,
): ExecutionResult {
  const direct = parseHostResult(raw, module, title);
  if (direct) return direct;

  const outerRec = asRec(raw);
  const rec =
    outerRec["entry"] && typeof outerRec["entry"] === "object" && !Array.isArray(outerRec["entry"])
      ? asRec(outerRec["entry"])
      : outerRec;

  const getArrayProp = (r: Record<string, unknown>, keys: string[]): unknown[] | null => {
    for (const k of keys) {
      if (Array.isArray(r[k])) return r[k] as unknown[];
    }
    return null;
  };

  const opsRaw = Array.isArray(raw)
    ? raw
    : getArrayProp(rec, [
        "operations", "Operations",
        "results", "Results",
        "tasks", "Tasks",
        "completedActions", "CompletedActions",
        "items", "Items",
        "outcomes", "Outcomes",
        "actions", "Actions",
      ]);

  let operations: OperationResult[] = [];

  if (opsRaw && opsRaw.length > 0) {
    operations = opsRaw.map((entry, idx) => {
      const o = asRec(entry);
      const id =
        asStr(o["appKey"]) ??
        asStr(o["AppKey"]) ??
        asStr(o["tweakId"]) ??
        asStr(o["TweakId"]) ??
        asStr(o["packageId"]) ??
        asStr(o["PackageId"]) ??
        asStr(o["id"]) ??
        asStr(o["Id"]) ??
        asStr(o["itemId"]) ??
        asStr(o["ItemId"]) ??
        asStr(o["canonicalId"]) ??
        asStr(o["CanonicalId"]) ??
        asStr(o["optimizationId"]) ??
        asStr(o["OptimizationId"]) ??
        asStr(o["key"]) ??
        asStr(o["Key"]) ??
        requestedTitles[idx]?.id ??
        `op-${idx + 1}`;
      const matchedReq = requestedTitles.find((r) => r.id.toLowerCase() === id.toLowerCase());
      const opTitle =
        asStr(o["applicationName"]) ??
        asStr(o["ApplicationName"]) ??
        asStr(o["title"]) ??
        asStr(o["Title"]) ??
        asStr(o["displayName"]) ??
        asStr(o["DisplayName"]) ??
        asStr(o["name"]) ??
        asStr(o["Name"]) ??
        asStr(o["actionName"]) ??
        asStr(o["ActionName"]) ??
        matchedReq?.title ??
        KNOWN_OP_TITLES[id.toLowerCase()] ??
        asStr(o["packageId"]) ??
        asStr(o["PackageId"]) ??
        asStr(o["key"]) ??
        asStr(o["Key"]) ??
        requestedTitles[idx]?.title ??
        id;

      const outcomeRaw =
        asStr(o["outcome"]) ??
        asStr(o["Outcome"]) ??
        asStr(o["status"]) ??
        asStr(o["Status"]) ??
        asStr(o["canonicalStatus"]) ??
        asStr(o["CanonicalStatus"]);
      const outcomeLower = outcomeRaw?.toLowerCase();
      const statusUpper = (asStr(o["canonicalStatus"]) ?? asStr(o["CanonicalStatus"]) ?? asStr(o["status"]) ?? asStr(o["Status"]) ?? "").toUpperCase();

      const isAlready =
        o["alreadyOptimized"] === true ||
        o["AlreadyOptimized"] === true ||
        o["alreadyDesired"] === true ||
        o["AlreadyDesired"] === true ||
        o["isAlreadyOptimized"] === true ||
        o["IsAlreadyOptimized"] === true ||
        statusUpper === "ALREADY_OPTIMIZED" ||
        statusUpper === "ALREADY_OPTIMAL" ||
        statusUpper === "ALREADY_APPLIED" ||
        asStr(o["finalResult"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        asStr(o["FinalResult"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        asStr(o["eligibilityState"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        asStr(o["EligibilityState"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        outcomeLower === "alreadyoptimized" ||
        outcomeLower === "alreadycompleted" ||
        outcomeLower === "alreadyoptimal" ||
        outcomeLower === "alreadydesired" ||
        outcomeLower === "already_optimized" ||
        asStr(o["detail"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        asStr(o["Detail"])?.toUpperCase() === "ALREADY_OPTIMIZED" ||
        asStr(o["detail"])?.toUpperCase() === "ALREADY_OPTIMAL" ||
        asStr(o["Detail"])?.toUpperCase() === "ALREADY_OPTIMAL" ||
        asStr(o["reason"])?.toLowerCase().startsWith("already optimized") ||
        asStr(o["Reason"])?.toLowerCase().startsWith("already optimized") ||
        asStr(o["reason"])?.toLowerCase().startsWith("already optimal") ||
        asStr(o["Reason"])?.toLowerCase().startsWith("already optimal") ||
        asStr(o["skippedReason"])?.toLowerCase().startsWith("already optimized") ||
        asStr(o["SkippedReason"])?.toLowerCase().startsWith("already optimized") ||
        asStr(o["skippedReason"])?.toLowerCase().startsWith("already optimal") ||
        asStr(o["SkippedReason"])?.toLowerCase().startsWith("already optimal") ||
        asStr(o["message"])?.toLowerCase().startsWith("already optimal") ||
        asStr(o["Message"])?.toLowerCase().startsWith("already optimal");

      if (isAlready) {
        return {
          id,
          title: opTitle,
          status: "succeeded",
          isAlreadyOptimized: true,
          canonicalStatus: "ALREADY_OPTIMIZED",
          detail: formatOutcomeDetail(o) ?? "ALREADY_OPTIMIZED",
          verification: formatOutcomeDetail(o) || "Current configuration matches target optimal state",
          reason: asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["skippedReason"]) ?? asStr(o["SkippedReason"]) ?? asStr(o["resultText"]) ?? asStr(o["ResultText"]) ?? "Already in desired optimal state",
          retryable: false,
        };
      }

      if (outcomeLower === "requiresadmin" || statusUpper === "REQUIRES_ADMIN" || statusUpper === "REQUIRESADMIN") {
        const admReason =
          asStr(o["failureReason"]) ?? asStr(o["FailureReason"]) ??
          asStr(o["reason"]) ?? asStr(o["Reason"]) ??
          asStr(o["resultText"]) ?? asStr(o["ResultText"]) ??
          "Administrator privileges required";
        return {
          id,
          title: opTitle,
          status: "skipped",
          reason: admReason,
          detail: "REQUIRES_ADMIN",
          canonicalStatus: "REQUIRES_ADMIN",
          retryable: false,
        };
      }

      const isProtectedRejection =
        o["safetyTier"] === 2 ||
        asStr(o["safetyTier"])?.toUpperCase() === "PROTECTED" ||
        ((o["success"] === false || o["Success"] === false) &&
          (asStr(o["message"]) ?? asStr(o["Message"]) ?? "").toLowerCase().includes("protected"));
      const isUnsupported =
        o["unsupported"] === true ||
        o["Unsupported"] === true ||
        statusUpper === "UNSUPPORTED" ||
        o["status"] === 2 ||
        o["Status"] === 2;

      const skippedReason =
        asStr(o["skippedReason"]) ??
        asStr(o["SkippedReason"]) ??
        (o["skipped"] === true ||
        o["Skipped"] === true ||
        isUnsupported ||
        isProtectedRejection ||
        outcomeLower === "skipped" ||
        outcomeLower === "cancelled" ||
        outcomeLower === "user_cancelled" ||
        outcomeLower === "notavailable" ||
        outcomeLower === "notapplicable" ||
        outcomeLower === "protected" ||
        outcomeLower === "blocked_by_policy" ||
        outcomeLower === "unsupported" ||
        outcomeLower === "unsupported_uninstaller" ||
        outcomeLower === "requires_elevation" ||
        statusUpper === "NOT_INSTALLED" ||
        statusUpper === "SKIPPED_BUSY" ||
        statusUpper === "RUNNING_BLOCKED" ||
        statusUpper === "RESTART_REQUIRED" ||
        outcomeLower === "restart_required" ||
        statusUpper === "PROTECTED" ||
        statusUpper === "UNSUPPORTED" ||
        statusUpper === "REQUIRES_ELEVATION" ||
        statusUpper === "READ_ONLY_AUDIT"
          ? asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["message"]) ?? asStr(o["Message"]) ?? (isUnsupported ? "Unsupported on current guest" : isProtectedRejection ? "Protected package excluded" : "Skipped by backend rule")
          : undefined);
      if (skippedReason) {
        let detail = asStr(o["detail"]) ?? asStr(o["Detail"]) ?? (isUnsupported ? "UNSUPPORTED" : isProtectedRejection ? "PROTECTED" : statusUpper);
        if (!detail || detail === "SKIPPED") {
          if (statusUpper === "NOT_INSTALLED" || skippedReason.toLowerCase().includes("not installed")) detail = "NOT_INSTALLED";
          else if (statusUpper === "SKIPPED_BUSY" || skippedReason.toLowerCase().includes("running") || skippedReason.toLowerCase().includes("contention")) detail = "SKIPPED_BUSY";
          else if (isProtectedRejection || statusUpper === "PROTECTED" || skippedReason.toLowerCase().includes("protected")) detail = "PROTECTED";
          else if (statusUpper === "REQUIRES_ELEVATION" || skippedReason.toLowerCase().includes("elevation") || skippedReason.toLowerCase().includes("administrator")) detail = "REQUIRES_ELEVATION";
          else if (isUnsupported || statusUpper === "UNSUPPORTED" || skippedReason.toLowerCase().includes("unsupported") || skippedReason.toLowerCase().includes("read-only")) detail = "UNSUPPORTED";
          else if (statusUpper === "READ_ONLY_AUDIT" || statusUpper === "AUDIT") detail = "READ_ONLY_AUDIT";
        }
        const diagParts = [
          asStr(o["targetPath"]) ?? asStr(o["TargetPath"]) ? `Target: ${asStr(o["targetPath"]) ?? asStr(o["TargetPath"])}` : undefined,
          asStr(o["nativeErrorCode"]) ?? asStr(o["NativeErrorCode"]) ? `Code: ${asStr(o["nativeErrorCode"]) ?? asStr(o["NativeErrorCode"])}` : undefined,
          asStr(o["targetSid"]) ?? asStr(o["TargetSid"]) ? `SID: ${asStr(o["targetSid"]) ?? asStr(o["TargetSid"])}` : undefined,
          asStr(o["executionIdentity"]) ?? asStr(o["ExecutionIdentity"]) ? `Identity: ${asStr(o["executionIdentity"]) ?? asStr(o["ExecutionIdentity"])}` : undefined,
          asStr(o["afterState"]) ?? asStr(o["AfterState"]) ? `Readback: ${asStr(o["afterState"]) ?? asStr(o["AfterState"])}` : undefined,
        ].filter(Boolean);
        return {
          id,
          title: opTitle,
          status: "skipped",
          reason: skippedReason,
          detail: diagParts.length > 0 ? `${detail || statusUpper || "SKIPPED"} · ${diagParts.join(" · ")}` : detail,
          canonicalStatus: detail || statusUpper || "SKIPPED",
          retryable: false,
        };
      }

      if (
        outcomeLower === "partially_verified" ||
        statusUpper === "PARTIALLY_VERIFIED" ||
        asStr(o["verificationOutcome"])?.toUpperCase() === "PARTIALLY_VERIFIED"
      ) {
        const missingArr = Array.isArray(o["missingVerificationChecks"])
          ? (o["missingVerificationChecks"] as unknown[]).map((x) => String(x)).filter(Boolean)
          : [];
        const missingNote = missingArr.length > 0 ? ` Missing checks: ${missingArr.join(", ")}.` : "";
        const partialReason =
          asStr(o["failureReason"]) ??
          asStr(o["FailureReason"]) ??
          asStr(o["reason"]) ??
          asStr(o["Reason"]) ??
          "Applied, but one or more independent verification checks remain unavailable.";
        return {
          id,
          title: opTitle,
          status: "unverified",
          canonicalStatus: "PARTIALLY_VERIFIED",
          verification: `${formatOutcomeDetail(o) ?? partialReason}${missingNote}`.trim(),
          reason: `${partialReason}${missingNote}`.trim(),
          retryable: true,
        };
      }

      if (outcomeLower === "unverified" || statusUpper === "UNVERIFIED") {
        return {
          id,
          title: opTitle,
          status: "unverified",
          canonicalStatus: "UNVERIFIED",
          verification: formatOutcomeDetail(o) ?? "Read-back could not confirm expected Windows state",
          reason: asStr(o["reason"]) ?? asStr(o["Reason"]) ?? "Applied without confirmed Windows state read-back",
          retryable: true,
        };
      }

      const failFlag =
        o["failed"] === true ||
        o["Failed"] === true ||
        o["verified"] === false ||
        o["Verified"] === false ||
        o["readbackVerified"] === false ||
        o["ReadbackVerified"] === false ||
        o["success"] === false ||
        o["Success"] === false ||
        o["succeeded"] === false ||
        o["Succeeded"] === false ||
        o["ok"] === false ||
        o["Ok"] === false ||
        statusUpper === "VERIFICATION_FAILED" ||
        outcomeLower === "verification_failed" ||
        outcomeLower === "failed" ||
        outcomeLower === "uninstall_failed" ||
        outcomeLower === "error" ||
        outcomeLower === "blocked" ||
        outcomeLower === "timeout" ||
        outcomeLower === "blockedthermal";
      if (failFlag) {
        const errReason =
          (o["verified"] === false || o["Verified"] === false || o["readbackVerified"] === false || o["ReadbackVerified"] === false
            ? (asStr(o["failureReason"]) ?? asStr(o["FailureReason"]) ?? asStr(o["verifyDetail"]) ?? asStr(o["VerifyDetail"]))
            : undefined) ??
          asStr(o["failureReason"]) ?? asStr(o["FailureReason"]) ??
          asStr(o["error"]) ?? asStr(o["Error"]) ?? asStr(o["message"]) ?? asStr(o["Message"]) ?? asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["resultText"]) ?? asStr(o["ResultText"]) ?? "Backend operation failed";
        const isPerm =
          errReason.toLowerCase().includes("access denied") ||
          errReason.toLowerCase().includes("administrator") ||
          errReason.toLowerCase().includes("privilege") ||
          errReason.toLowerCase().includes("not found") ||
          errReason.toLowerCase().includes("unsupported") ||
          errReason.toLowerCase().includes("policy");
        const retryable = o["retryable"] !== undefined ? Boolean(o["retryable"]) : (o["Retryable"] !== undefined ? Boolean(o["Retryable"]) : !isPerm);
        const failDiagParts = [
          asStr(o["targetPath"]) ?? asStr(o["TargetPath"]) ? `Target: ${asStr(o["targetPath"]) ?? asStr(o["TargetPath"])}` : undefined,
          asStr(o["nativeErrorCode"]) ?? asStr(o["NativeErrorCode"]) ? `Code: ${asStr(o["nativeErrorCode"]) ?? asStr(o["NativeErrorCode"])}` : undefined,
          asStr(o["targetSid"]) ?? asStr(o["TargetSid"]) ? `SID: ${asStr(o["targetSid"]) ?? asStr(o["TargetSid"])}` : undefined,
          asStr(o["executionIdentity"]) ?? asStr(o["ExecutionIdentity"]) ? `Identity: ${asStr(o["executionIdentity"]) ?? asStr(o["ExecutionIdentity"])}` : undefined,
          asStr(o["beforeState"]) ?? asStr(o["BeforeState"]) ? `Pre: ${asStr(o["beforeState"]) ?? asStr(o["BeforeState"])}` : undefined,
          asStr(o["afterState"]) ?? asStr(o["AfterState"]) ? `Readback: ${asStr(o["afterState"]) ?? asStr(o["AfterState"])}` : undefined,
        ].filter(Boolean);
        return {
          id,
          title: opTitle,
          status: "failed",
          reason: errReason,
          verification: asStr(o["verifyDetail"]) ?? asStr(o["verification"]) ?? asStr(o["eligibilityReason"]) ?? asStr(o["EligibilityReason"]),
          detail: failDiagParts.length > 0 ? failDiagParts.join(" · ") : (asStr(o["detail"]) ?? asStr(o["Detail"])),
          retryable,
          canonicalStatus: statusUpper === "VERIFICATION_FAILED" || outcomeLower === "verification_failed"
            ? "VERIFICATION_FAILED"
            : outcomeLower === "blocked" ? "BLOCKED" : "FAILED",
        };
      }

      const okFlag =
        o["succeeded"] === true ||
        o["Succeeded"] === true ||
        o["success"] === true ||
        o["Success"] === true ||
        o["ok"] === true ||
        o["Ok"] === true ||
        o["verified"] === true ||
        o["Verified"] === true ||
        outcomeLower === "completed" ||
        outcomeLower === "succeeded" ||
        outcomeLower === "success" ||
        outcomeLower === "verified" ||
        outcomeLower === "verifiedsuccess" ||
        outcomeLower === "applied" ||
        outcomeLower === "applied_and_verified" ||
        outcomeLower === "uninstall_success" ||
        outcomeLower === "already_uninstalled" ||
        outcomeLower === "requires_restart" ||
        outcomeLower === "requiresreboot" ||
        outcomeLower === "alreadyoptimized" ||
        outcomeLower === "alreadycompleted" ||
        outcomeLower === "restored";
      if (okFlag) {
        const isAlreadyOptimal = isAlready || o["alreadyOptimized"] === true || o["AlreadyOptimized"] === true;
        const mandatoryExplicitFalse = o["mandatoryVerificationPassed"] === false || o["MandatoryVerificationPassed"] === false;
        const verified = !isAlreadyOptimal && !mandatoryExplicitFalse && (o["verified"] === true || o["Verified"] === true || o["readbackVerified"] === true || o["ReadbackVerified"] === true || o["mandatoryVerificationPassed"] === true || outcomeLower === "verified" || outcomeLower === "verifiedsuccess");
        const canonicalOk = isAlreadyOptimal
          ? "ALREADY_OPTIMIZED"
          : (statusUpper === "PENDING_REBOOT" || o["requiresRestart"] === true ? "PENDING_REBOOT" : (verified ? "VERIFIED" : "UNVERIFIED"));
        return {
          id,
          title: opTitle,
          status: isAlreadyOptimal ? "succeeded" : (verified ? "succeeded" : "unverified"),
          isAlreadyOptimized: isAlreadyOptimal,
          canonicalStatus: canonicalOk,
          verification: formatOutcomeDetail(o),
          reason: isAlreadyOptimal
            ? (asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["resultText"]) ?? asStr(o["ResultText"]) ?? "Already in desired optimal state")
            : (verified ? undefined : (asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["resultText"]) ?? asStr(o["ResultText"]) ?? "Applied, but readback state unconfirmed")),
          detail: isAlreadyOptimal ? "ALREADY_OPTIMIZED" : (asStr(o["detail"]) ?? asStr(o["Detail"])),
          retryable: false,
        };
      }

      return {
        id,
        title: opTitle,
        status: "unverified",
        reason: asStr(o["message"]) ?? asStr(o["Message"]) ?? asStr(o["detail"]) ?? asStr(o["Detail"]) ?? asStr(o["reason"]) ?? asStr(o["Reason"]) ?? asStr(o["resultText"]) ?? asStr(o["ResultText"]) ?? "Executed without verification flag",
      };
    });
  } else {
    const topStatus = (asStr(rec["status"]) ?? asStr(rec["Status"]) ?? asStr(rec["verificationResult"]) ?? asStr(rec["VerificationResult"]) ?? "").toLowerCase();
    const topMsg = (asStr(rec["message"]) ?? asStr(rec["Message"]) ?? asStr(rec["summaryMessage"]) ?? asStr(rec["SummaryMessage"]) ?? asStr(rec["summary"]) ?? asStr(rec["Summary"]) ?? "").toLowerCase();

    const appliedCountNum = typeof rec["appliedCount"] === "number" ? (rec["appliedCount"] as number) : (typeof rec["AppliedCount"] === "number" ? (rec["AppliedCount"] as number) : 0);
    const restoredCountNum = typeof rec["restoredCount"] === "number" ? (rec["restoredCount"] as number) : (typeof rec["RestoredCount"] === "number" ? (rec["RestoredCount"] as number) : 0);
    const verifiedCountNum = typeof rec["verifiedCount"] === "number" ? (rec["verifiedCount"] as number) : (typeof rec["VerifiedCount"] === "number" ? (rec["VerifiedCount"] as number) : 0);
    const alreadyOptCountNum = Number(rec["alreadyOptimizedCount"]) || Number(rec["AlreadyOptimizedCount"]) || Number(rec["alreadyOptimalCount"]) || Number(rec["AlreadyOptimalCount"]) || 0;
    const failedCountNum = typeof rec["failedCount"] === "number" ? (rec["failedCount"] as number) : (typeof rec["FailedCount"] === "number" ? (rec["FailedCount"] as number) : 0);
    const eligibleCountNum = typeof rec["eligibleCount"] === "number" ? (rec["eligibleCount"] as number) : (typeof rec["EligibleCount"] === "number" ? (rec["EligibleCount"] as number) : undefined);

    const hasAppliedCount = appliedCountNum > 0;
    const hasRestoredCount = restoredCountNum > 0;
    const hasVerifiedCount = verifiedCountNum > 0;
    const hasAlreadyCount = alreadyOptCountNum > 0;
    const hasRealOperations = hasAppliedCount || hasRestoredCount || hasVerifiedCount || hasAlreadyCount;

    const isExplicitSuccess =
      rec["success"] === true ||
      rec["Success"] === true ||
      rec["ok"] === true ||
      rec["Ok"] === true ||
      rec["overallSuccess"] === true ||
      rec["OverallSuccess"] === true;

    const isNoEligible =
      topStatus.includes("no_eligible") ||
      topStatus.includes("not_applicable") ||
      topMsg.includes("no eligible") ||
      rec["status"] === "NO_ELIGIBLE_OPERATIONS" ||
      rec["Status"] === "NO_ELIGIBLE_OPERATIONS" ||
      eligibleCountNum === 0 ||
      (appliedCountNum === 0 && alreadyOptCountNum === 0 && verifiedCountNum === 0 && failedCountNum === 0 && !hasRealOperations && (topStatus.includes("complete") || topStatus.includes("optimal")));

    const topOk =
      !isNoEligible &&
      (hasRealOperations || isExplicitSuccess) &&
      (isExplicitSuccess ||
      topStatus === "completed" ||
      topStatus === "verifiedsuccess" ||
      topStatus === "succeeded" ||
      topStatus === "ok" ||
      (topStatus === "partial" && (appliedCountNum > 0 || verifiedCountNum > 0)));

    const extractedErr =
      asStr(rec["abortReason"]) ??
      asStr(rec["AbortReason"]) ??
      asStr(rec["error"]) ??
      asStr(rec["Error"]) ??
      asStr(rec["errorMessage"]) ??
      asStr(rec["ErrorMessage"]) ??
      (topOk ? undefined : (asStr(rec["reason"]) ?? asStr(rec["Reason"]) ?? asStr(rec["summaryMessage"]) ?? asStr(rec["SummaryMessage"]) ?? asStr(rec["message"]) ?? asStr(rec["Message"])));

    const errText = isNoEligible
      ? "No eligible optimizations to apply."
      : (extractedErr ?? "Backend operation failed");

    const verifyMsg =
      asStr(rec["summaryMessage"]) ??
      asStr(rec["SummaryMessage"]) ??
      asStr(rec["summary"]) ??
      asStr(rec["Summary"]) ??
      asStr(rec["message"]) ??
      asStr(rec["Message"]) ??
      asStr(rec["detail"]) ??
      asStr(rec["Detail"]) ??
      "Confirmed by Windows backend";

    const rawRej = rec["rejectionReasons"] ?? rec["RejectionReasons"];
    const rejReasonsObj: Record<string, unknown> =
      rawRej && typeof rawRej === "object" ? (rawRej as Record<string, unknown>) : {};
    if (requestedTitles.length > 0) {
      const explicitCountsPresent = alreadyOptCountNum > 0 || verifiedCountNum > 0 || failedCountNum > 0;
      const allAlready = hasAlreadyCount && !hasAppliedCount && !hasVerifiedCount && failedCountNum === 0;
      operations = requestedTitles.map((item, idx) => {
        const isThisAlready = allAlready || (idx < alreadyOptCountNum);
        const isThisSucceeded = explicitCountsPresent
          ? idx < (alreadyOptCountNum + verifiedCountNum)
          : topOk;
        const isThisFailed = explicitCountsPresent
          ? (!isThisSucceeded && idx < (alreadyOptCountNum + verifiedCountNum + failedCountNum)) || (!isThisSucceeded && failedCountNum > 0)
          : !isThisSucceeded;
        const itemRejReason = asStr(rejReasonsObj[item.id]);
        const status: OperationResult["status"] = isNoEligible
          ? "skipped"
          : isThisSucceeded
            ? "succeeded"
            : isThisFailed
              ? "failed"
              : "unverified";
        return {
          id: item.id,
          title: item.title,
          status,
          isAlreadyOptimized: isThisAlready,
          canonicalStatus: isThisAlready
            ? "ALREADY_OPTIMIZED"
            : isNoEligible
              ? "INELIGIBLE"
              : status === "succeeded"
                ? "VERIFIED"
                : status === "unverified"
                  ? "UNVERIFIED"
                  : "FAILED",
          detail: isThisAlready ? "ALREADY_OPTIMIZED" : undefined,
          reason: itemRejReason ?? (isNoEligible
            ? (errText ?? "Pre-execution eligibility check rejected this item")
            : isThisAlready
              ? "Already in desired optimal state"
              : status === "succeeded"
                ? undefined
                : status === "unverified"
                  ? "Executed without explicit confirmation for this item"
                  : errText ?? "Operation did not succeed"),
          verification: status === "succeeded" ? verifyMsg : undefined,
          retryable: status === "failed",
        };
      });
    } else if (Object.keys(rec).length > 0) {
      operations = [
        {
          id: "exec-1",
          title,
          status: isNoEligible ? "skipped" : (topOk ? "succeeded" : "failed"),
          reason: topOk ? undefined : errText ?? "Backend execution failed",
          verification: topOk ? verifyMsg : undefined,
          retryable: !topOk && !isNoEligible,
        },
      ];
    }
  }

  const rawExcluded = rec["excludedOperations"] ?? rec["ExcludedOperations"];
  if (Array.isArray(rawExcluded)) {
    for (const rawEx of rawExcluded as unknown[]) {
      const ex = asRec(rawEx);
      const exId = asStr(ex["id"]) ?? `ex-${operations.length + 1}`;
      if (!operations.some((o) => o.id.toLowerCase() === exId.toLowerCase())) {
        operations.push({
          id: exId,
          title: asStr(ex["name"]) ?? asStr(ex["title"]) ?? exId,
          status: "skipped",
          reason: asStr(ex["reason"]) ?? "Ineligible for this machine configuration",
        });
      }
    }
  }

  const backupId =
    asStr(rec["backupBatchId"]) ??
    asStr(rec["BackupBatchId"]) ??
    asStr(rec["transactionId"]) ??
    asStr(rec["backupId"]) ??
    asStr(rec["snapshotId"]) ??
    asStr(rec["restorePoint"]);

  return {
    module,
    title,
    simulated: false,
    error: asStr(rec["error"]) ?? asStr(rec["errorMessage"]) ?? asStr(rec["ErrorMessage"]),
    durationMs: typeof rec["durationMs"] === "number" ? rec["durationMs"] : durationMs,
    recovery: backupId
      ? { available: true, label: backupId }
      : { available: false, label: "Manage snapshots in Backup & Restore" },
    operations,
  };
}
