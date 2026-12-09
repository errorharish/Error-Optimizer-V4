import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import {
  Cpu,
  Download,
  Gauge,
  Network,
  Pause,
  Play,
  PlugZap,
  Radar,
  RefreshCw,
  RotateCcw,
  ShieldCheck,
  Smartphone,
  Terminal,
  Trash2,
  Upload,
  Zap,
} from "lucide-react";
import { toast } from "sonner";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import {
  Btn,
  KV,
  Label,
  PageHeader,
  notifyBackendRequired,
} from "../kit";
import { PremiumSelect } from "../dropdown";
import { StatusIndicator, type StatusTone } from "../StatusIndicator";
import { usePageScan } from "../usePageScan";
import { RunModal, type EmulatorRunRequest, type RunItem } from "../RunModal";

/* ── DTO Interfaces matching BiosOptimizer.IPC.Contracts (camelCase IPC/Host JSON) ── */

interface EmulatorInstanceDto {
  emulatorKind: string;
  instanceId: string;
  displayName: string;
  installDir: string;
  userDataDir: string;
  adbExecutablePath: string;
  adbEndpoint: string;
  adbEnabledInConfig: boolean;
  isRunning: boolean;
  processId: number;
  connectionState: number | string;
  deviceSerial: string;
  deviceModel: string;
  deviceManufacturer: string;
  androidVersion: string;
  identityVerified: boolean;
  statusMessage: string;
}

interface EmulatorConnectedDeviceDto {
  serial: string;
  state: string;
  product: string;
  model: string;
  deviceName: string;
  transportId: string;
  isOnline: boolean;
  rawLine: string;
}

interface EmulatorPackageDto {
  packageId: string;
  applicationName: string;
  safetyTier: number | string; // 0 = SafeToDisable, 1 = ReviewRequired, 2 = Protected
  safetyTierLabel: string;
  classificationReason: string;
  category: string;
  isEnabled: boolean;
  isSystemApp: boolean;
  isInstalledForUser0: boolean;
  originalState: string;
  currentState: string;
  restorationSupported: boolean;
  restorationNote: string;
  lastVerifiedUtc: string;
}

interface EmulatorDebloatScanResponse {
  success: boolean;
  connectionState: number | string;
  connectionStateName?: string;
  connectionMessage: string;
  emulatorInstalled: boolean;
  emulatorRunning: boolean;
  adbServerRunning: boolean;
  deviceConnected: boolean;
  androidGuestReady: boolean;
  adbResolvedPath: string;
  adbResolutionSource: string;
  detectedEmulators: EmulatorInstanceDto[];
  activeInstance: EmulatorInstanceDto | null;
  connectedDevices: EmulatorConnectedDeviceDto[];
  packages: EmulatorPackageDto[];
  totalCount: number;
  safeToDisableCount: number;
  reviewRequiredCount: number;
  protectedCount: number;
  disabledCount: number;
  uninstalledCount: number;
  userInstalledCount: number;
  systemAppsCount: number;
  guestCapability?: EmulatorGuestCapabilityDto;
  lastScannedUtc: string;
}

interface EmulatorGuestCapabilityDto {
  probed: boolean;
  shellIdentity: string;
  isShellRoot: boolean;
  adbRootSupported: boolean;
  adbRootResponse: string;
  suAvailable: boolean;
  suRootGranted: boolean;
  suResponse: string;
  rootAvailable: boolean;
  rootMethod: string;
  rootStatusLabel: string;
  buildType: string;
  isDebuggable: boolean;
  androidVersion: string;
  androidSdkLevel: number;
  deviceManufacturer: string;
  deviceModel: string;
  emulatorRootConfigSupported: boolean;
  emulatorRootConfigEnabled: boolean;
  optionalRootExplanation: string;
}

interface EmulatorPerformanceTweakDto {
  tweakId: string;
  originalOrder: number;
  key: string;
  recommendedValue: string;
  mechanism: number | string;
  namespace: string;
  category: string;
  description: string;
  requiresRestart: boolean;
  reversible: boolean;
  compatibleWithGuest: boolean;
  compatibilityNote: string;
  requiredPermission?: string;
  operationCommand?: string;
  rollbackCommand?: string;
  currentValue: string;
  isUnset: boolean;
  minAndroidSdk?: number;
  status: number | string; // 0 NotApplied, 1 Applied, 2 Unsupported, 3 Failed, 4 RolledBack, 5 AlreadyOptimal, 6 RequiresPermission
  eligibilityCategory?: number | string;
  eligibilityCategoryName?: string;
  classificationLabel?: string;
  statusMessage: string;
}

interface EmulatorPerformanceScanResponse {
  success: boolean;
  instanceId: string;
  deviceSerial: string;
  adbExecutablePath: string;
  message: string;
  hasRootForProperties?: boolean;
  guestCapability?: EmulatorGuestCapabilityDto;
  totalCount: number;
  appliedCount: number;
  alreadyOptimalCount?: number;
  notAppliedCount: number;
  eligibleCount?: number;
  ineligibleCount?: number;
  remainingCount?: number;
  unsupportedCount: number;
  requiresPermissionCount?: number;
  unsupportedVersionCount?: number;
  settingMissingCount?: number;
  permissionDeniedCount?: number;
  deviceUnsupportedCount?: number;
  compatibleCount: number;
  tweaks: EmulatorPerformanceTweakDto[];
  scannedAtUtc: string;
}

interface EmulatorConfigExportResponse {
  success: boolean;
  cancelled: boolean;
  isCompleteBackup: boolean;
  instanceId: string;
  emulatorKind: string;
  outputZipPath: string;
  fileName: string;
  zipSizeBytes: number;
  exportedFilesCount: number;
  skippedFilesCount: number;
  redactedSecretsCount: number;
  message: string;
}

interface LiveActivityEntry {
  id: string;
  timestamp: string;
  source: string;
  title: string;
  message: string;
  level: "info" | "success" | "warning" | "error";
  category: "detection" | "adb" | "debloat" | "tweaks";
}

const USER_PROTECTED_STORAGE_KEY = "eo.v4.emulator.userProtectedPackages";

function tierKind(pkg: EmulatorPackageDto): "safe" | "review" | "protected" {
  const s = String(pkg.safetyTier).toLowerCase();
  if (pkg.safetyTier === 0 || s === "safetodisable") return "safe";
  if (pkg.safetyTier === 2 || s === "protected") return "protected";
  return "review";
}

type TweakStatusKind =
  | "applied"
  | "already_optimal"
  | "not_applied"
  | "unsupported"
  | "requires_permission"
  | "failed";

function tweakStatusKind(t: EmulatorPerformanceTweakDto): TweakStatusKind {
  const s = String(t.status).toLowerCase();
  if (t.status === 1 || s === "applied") return "applied";
  if (t.status === 5 || s === "alreadyoptimal") return "already_optimal";
  if (t.status === 6 || s === "requirespermission") return "requires_permission";
  if (t.status === 2 || s === "unsupported" || !t.compatibleWithGuest) return "unsupported";
  if (t.status === 3 || s === "failed") return "failed";
  return "not_applied";
}

function loadUserProtected(): string[] {
  try {
    const raw = window.localStorage.getItem(USER_PROTECTED_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed.filter((x): x is string => typeof x === "string") : [];
  } catch {
    return [];
  }
}

function formatClock(iso: string): string {
  try {
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return "--:--:--";
    return d.toLocaleTimeString([], { hour12: false, hour: "2-digit", minute: "2-digit", second: "2-digit" });
  } catch {
    return "--:--:--";
  }
}

function terminalLevelTag(level: LiveActivityEntry["level"]): string {
  switch (level) {
    case "success":
      return "[SUCCESS]";
    case "warning":
      return "[WARNING]";
    case "error":
      return "[ERROR]  ";
    default:
      return "[INFO]   ";
  }
}

const MAX_TERMINAL_LOG_ENTRIES = 200;

export function EmulatorDebloaterPage() {
  const backendConnected = useIsBackendConnected();

  const [scanData, setScanData] = useState<EmulatorDebloatScanResponse | null>(null);
  const [perfData, setPerfData] = useState<EmulatorPerformanceScanResponse | null>(null);
  const [activityFeed, setActivityFeed] = useState<LiveActivityEntry[]>([]);
  const [autoScrollPaused, setAutoScrollPaused] = useState(false);
  const [unreadWhilePaused, setUnreadWhilePaused] = useState(0);
  const autoScrollPausedRef = useRef(false);
  const termViewportRef = useRef<HTMLDivElement | null>(null);
  const logSeqRef = useRef(0);

  const [selectedInstanceId, setSelectedInstanceId] = useState<string>("");
  const [customOpen, setCustomOpen] = useState(false);
  const [customEndpoint, setCustomEndpoint] = useState<string>("127.0.0.1:5555");
  const [busyAction, setBusyAction] = useState<string | null>(null);

  const [userProtected] = useState<string[]>(() => loadUserProtected());

  // Shared RunModal execution state
  const [runOpen, setRunOpen] = useState(false);
  const [runTitle, setRunTitle] = useState("Emulator Debloater");
  const [runItems, setRunItems] = useState<RunItem[]>([]);
  const [runEmulatorReq, setRunEmulatorReq] = useState<EmulatorRunRequest | undefined>(undefined);

  const pushActivity = useCallback(
    (
      level: LiveActivityEntry["level"],
      category: LiveActivityEntry["category"],
      source: string,
      title: string,
      message: string,
    ) => {
      logSeqRef.current += 1;
      const entry: LiveActivityEntry = {
        id: `emd-${logSeqRef.current}`,
        timestamp: new Date().toISOString(),
        source,
        title,
        message,
        level,
        category,
      };
      setActivityFeed((prev) => [...prev, entry].slice(-MAX_TERMINAL_LOG_ENTRIES));
      if (autoScrollPausedRef.current) {
        setUnreadWhilePaused((c) => c + 1);
      }
    },
    [],
  );

  const scrollTerminalToBottom = useCallback(() => {
    const el = termViewportRef.current;
    if (!el) return;
    el.scrollTop = el.scrollHeight;
  }, []);

  useEffect(() => {
    autoScrollPausedRef.current = autoScrollPaused;
  }, [autoScrollPaused]);

  useEffect(() => {
    if (autoScrollPaused) return;
    const raf = window.requestAnimationFrame(scrollTerminalToBottom);
    return () => window.cancelAnimationFrame(raf);
  }, [activityFeed, autoScrollPaused, scrollTerminalToBottom]);

  const handleTogglePause = useCallback(() => {
    setAutoScrollPaused((prev) => {
      const next = !prev;
      autoScrollPausedRef.current = next;
      if (!next) {
        setUnreadWhilePaused(0);
        window.requestAnimationFrame(scrollTerminalToBottom);
      }
      return next;
    });
  }, [scrollTerminalToBottom]);

  const handleClearActivity = useCallback(() => {
    setActivityFeed([]);
    setUnreadWhilePaused(0);
  }, []);

  const performScan = useCallback(async () => {
    // Run fast local process/registry/port detection first (<200ms) so the 5 Device Console fields
    // render authentic state immediately while ADB probing settles.
    const fastDetect = await sendHostRequest<EmulatorDebloatScanResponse>(
      "emulator-debloater:detect",
      undefined,
      15000,
    ).catch(() => null);
    if (fastDetect) {
      setScanData((prev) => ({
        ...fastDetect,
        packages: prev?.deviceConnected && fastDetect.deviceConnected ? prev.packages : fastDetect.packages,
      }));
    }

    const res = await sendHostRequest<EmulatorDebloatScanResponse>(
      "emulator-debloater:connect-scan",
      { instanceId: selectedInstanceId || undefined },
      45000,
    );
    setScanData(res ?? null);
    const active = res?.activeInstance;
    if (active?.instanceId && !selectedInstanceId) {
      setSelectedInstanceId(active.instanceId);
    }
    if (active?.adbEndpoint) {
      setCustomEndpoint(active.adbEndpoint);
    }

    if (res?.emulatorInstalled) {
      pushActivity(
        "info",
        "detection",
        "detect",
        `Emulator detected · ${active?.displayName ?? "Emulator"}`,
        active?.installDir ? `Install: ${active.installDir}` : "",
      );
    } else {
      pushActivity(
        "warning",
        "detection",
        "detect",
        "No emulator detected",
        res?.connectionMessage || "No supported Android emulator installation detected.",
      );
    }

    if (res?.adbResolvedPath) {
      pushActivity(
        "success",
        "adb",
        "adb",
        "ADB binary resolved",
        res.adbResolvedPath,
      );
    }

    if (res?.adbServerRunning) {
      pushActivity("info", "adb", "adb", "ADB server ready", "");
    }

    if (res?.androidGuestReady) {
      pushActivity(
        "success",
        "adb",
        "guest",
        `Android guest ready (${active?.deviceSerial ?? "online"})`,
        res?.connectionMessage || "",
      );
    } else if (res?.emulatorInstalled) {
      pushActivity(
        "warning",
        "adb",
        "guest",
        "Android guest not connected",
        res?.connectionMessage || "Emulator is not connected over ADB.",
      );
    }

    if (res?.androidGuestReady && active?.instanceId) {
      try {
        const perf = await sendHostRequest<EmulatorPerformanceScanResponse>(
          "emulator-debloater:perf-inspect",
          {
            instanceId: active.instanceId,
            expectedDeviceSerial: active.deviceSerial || undefined,
          },
          60000,
        );
        setPerfData(perf);
        const cap = perf.guestCapability ?? res.guestCapability;
        if (cap?.probed) {
          pushActivity(
            cap.rootAvailable ? "success" : "warning",
            "adb",
            "capability",
            `${cap.rootStatusLabel} (${cap.shellIdentity || "shell"})`,
            `Android ${cap.androidVersion || "?"} API ${cap.androidSdkLevel || "?"} (${cap.buildType || "user"}) · ADB root: ${cap.adbRootResponse || "n/a"} · su: ${cap.suResponse || "n/a"}`,
          );
        }
        pushActivity(
          "info",
          "tweaks",
          "perf-inspect",
          `Inspected ${perf.totalCount} performance tweaks`,
          `${perf.eligibleCount ?? perf.notAppliedCount} eligible · ${perf.alreadyOptimalCount ?? perf.appliedCount} optimal · ${perf.ineligibleCount ?? ((perf.unsupportedCount ?? 0) + (perf.requiresPermissionCount ?? 0))} ineligible`,
        );
      } catch {
        // non-fatal during initial scan
      }
    }
    return res;
  }, [pushActivity, selectedInstanceId]);

  const scan = usePageScan("emulator-debloater", performScan);

  const activeInstance = scanData?.activeInstance ?? null;
  const activeInstanceId = selectedInstanceId || activeInstance?.instanceId || "default";
  const onlineDevice = scanData?.connectedDevices?.find((d) => d.isOnline) ?? null;
  const nonOnlineDevice = scanData?.connectedDevices?.find((d) => !d.isOnline) ?? null;
  const activeDeviceSerial = (activeInstance?.deviceSerial || onlineDevice?.serial || "").trim();
  const isGuestReady = Boolean(scanData?.androidGuestReady && activeDeviceSerial && activeInstance?.identityVerified !== false);

  const userProtectedSet = useMemo(
    () => new Set(userProtected.map((p) => p.toLowerCase())),
    [userProtected],
  );

  /* ── Connectivity Handlers ──────────────────────────────────────────────────────────── */

  const runConnectivityAction = async (
    label: string,
    cat: LiveActivityEntry["category"],
    fn: () => Promise<void>,
  ) => {
    if (!hasNativeBackend()) {
      notifyBackendRequired(label);
      return;
    }
    setBusyAction(label);
    try {
      await fn();
    } catch (err) {
      const msg = err instanceof Error ? err.message : `${label} failed`;
      toast.error(msg);
      pushActivity("error", cat, label, `${label} failed`, msg);
    } finally {
      setBusyAction(null);
    }
  };

  const handleDetectOnly = () =>
    runConnectivityAction("Detect Emulators", "detection", async () => {
      const res = await sendHostRequest<EmulatorDebloatScanResponse>("emulator-debloater:detect", undefined, 30000);
      setScanData((prev) => ({
        ...res,
        packages: prev?.deviceConnected && res.deviceConnected ? prev.packages : res.packages,
      }));
      if (res.activeInstance?.instanceId) setSelectedInstanceId(res.activeInstance.instanceId);
      if (res.activeInstance?.adbEndpoint) setCustomEndpoint(res.activeInstance.adbEndpoint);
      const msg = res.connectionMessage || "Emulator detection updated.";
      toast.success(msg);
      pushActivity(
        res.emulatorInstalled ? "info" : "warning",
        "detection",
        "detect",
        res.activeInstance ? `${res.activeInstance.displayName} detected` : "Emulator scan complete",
        msg,
      );
    });

  const handleRefreshDevices = () =>
    runConnectivityAction("Refresh Devices", "adb", async () => {
      const dev = await sendHostRequest<{
        success: boolean;
        adbExecutablePath: string;
        message: string;
        devices: EmulatorConnectedDeviceDto[];
      }>("emulator-debloater:list-devices", undefined, 20000);
      setScanData((prev) =>
        prev
          ? {
              ...prev,
              connectedDevices: dev.devices ?? prev.connectedDevices,
              adbServerRunning: dev.success || prev.adbServerRunning,
              deviceConnected: (dev.devices ?? []).some((d) => d.isOnline),
              connectionMessage: dev.message || prev.connectionMessage,
            }
          : prev,
      );
      toast.info(dev.message);
      pushActivity("info", "adb", "list-devices", `ADB devices refreshed (${dev.devices?.length ?? 0})`, dev.message);
      scan.refresh();
    });

  const handleConnectEndpoint = (endpointOverride?: string) =>
    runConnectivityAction("Connect ADB", "adb", async () => {
      const ep = (endpointOverride ?? customEndpoint).trim();
      const res = await sendHostRequest<EmulatorDebloatScanResponse>(
        "emulator-debloater:connect-custom",
        { instanceId: activeInstanceId, adbEndpoint: ep },
        45000,
      );
      setScanData(res);
      if (res.androidGuestReady) {
        const msg = `Connected and ready on ${res.activeInstance?.deviceSerial || ep}`;
        toast.success(msg);
        pushActivity("success", "adb", "connect-custom", "Android guest connected", msg);
        const perf = await sendHostRequest<EmulatorPerformanceScanResponse>(
          "emulator-debloater:perf-inspect",
          {
            instanceId: res.activeInstance?.instanceId || activeInstanceId,
            expectedDeviceSerial: res.activeInstance?.deviceSerial || undefined,
          },
          60000,
        );
        setPerfData(perf);
      } else {
        const msg = res.connectionMessage || `ADB connection check finished for ${ep}`;
        toast.warning(msg);
        pushActivity("warning", "adb", "connect-custom", `Endpoint check · ${ep}`, msg);
      }
    });

  const handleDisconnect = (serial?: string) =>
    runConnectivityAction("Disconnect ADB", "adb", async () => {
      const res = await sendHostRequest<{
        success: boolean;
        message: string;
        devices: EmulatorConnectedDeviceDto[];
      }>(
        "emulator-debloater:disconnect",
        { instanceId: activeInstanceId, deviceSerial: serial || activeDeviceSerial || undefined },
        20000,
      );
      toast.info(res.message);
      pushActivity("info", "adb", "disconnect", "ADB disconnected", res.message);
      await handleDetectOnly();
    });

  const handleRestartAdb = () =>
    runConnectivityAction("Restart ADB Server", "adb", async () => {
      const res = await sendHostRequest<{
        success: boolean;
        message: string;
        devices: EmulatorConnectedDeviceDto[];
      }>("emulator-debloater:restart-adb", { instanceId: activeInstanceId }, 30000);
      if (res.success) {
        toast.success(res.message);
        pushActivity("success", "adb", "restart-adb", "ADB server restarted", res.message);
      } else {
        toast.error(res.message);
        pushActivity("error", "adb", "restart-adb", "ADB restart failed", res.message);
      }
      await scan.refresh();
    });

  const handleInstallApk = () =>
    runConnectivityAction("Install APK", "debloat", async () => {
      if (!isGuestReady) {
        toast.warning("Connect an online Android emulator guest before installing an APK.");
        return;
      }
      const picked = await sendHostRequest<{
        cancelled: boolean;
        apkPath: string;
        apkFileName: string;
        fileSizeBytes: number;
      }>("emulator-debloater:pick-apk", undefined, 60000);
      if (picked.cancelled || !picked.apkPath) return;

      const installed = await sendHostRequest<{
        success: boolean;
        verified: boolean;
        apkFileName: string;
        message: string;
      }>(
        "emulator-debloater:install-apk",
        {
          instanceId: activeInstanceId,
          expectedDeviceSerial: activeDeviceSerial,
          apkPath: picked.apkPath,
          replaceExisting: true,
        },
        180000,
      );
      if (installed.success && installed.verified) {
        toast.success(installed.message);
        pushActivity("success", "debloat", "install-apk", `Installed ${installed.apkFileName}`, installed.message);
        scan.refresh();
      } else {
        toast.error(installed.message || "APK installation failed.");
        pushActivity("error", "debloat", "install-apk", "APK installation failed", installed.message);
      }
    });

  /* ── Shared RunModal Launchers ──────────────────────────────────────────────────────── */

  const launchEmulatorRunModal = (
    title: string,
    items: RunItem[],
    req: EmulatorRunRequest,
  ) => {
    if (!hasNativeBackend()) {
      notifyBackendRequired(title);
      return;
    }
    if (!isGuestReady) {
      toast.warning("Android guest is not connected & ready. Start or connect an emulator first.");
      return;
    }
    if (items.length === 0) {
      toast.info("No eligible items match this action right now.");
      return;
    }
    setRunTitle(title);
    setRunItems(items);
    setRunEmulatorReq(req);
    setRunOpen(true);
  };

  // Action 1: One-Click Bulk Disable Bloatware
  const safeBloatCandidates = useMemo(() => {
    const pkgs = scanData?.packages ?? [];
    return pkgs.filter(
      (p) =>
        tierKind(p) === "safe" &&
        p.isEnabled &&
        p.isInstalledForUser0 &&
        !userProtectedSet.has(p.packageId.toLowerCase()),
    );
  }, [scanData?.packages, userProtectedSet]);

  const handleBulkDisableBloatware = () => {
    const items: RunItem[] = safeBloatCandidates.map((p) => ({
      id: p.packageId,
      title: `${p.applicationName} (${p.packageId})`,
      risk: "SAFE",
    }));
    launchEmulatorRunModal("One-Click Bulk Disable Bloatware", items, {
      route: "emulator-debloater:safe-debloat",
      payload: {
        instanceId: activeInstanceId,
        expectedDeviceSerial: activeDeviceSerial,
        userProtectedPackages: userProtected,
      },
    });
  };

  // Action 2: One-Click Bulk Uninstall (verified safe bloatware only; user-installed apps/games preserved)
  const uninstallCandidates = useMemo(() => {
    const pkgs = scanData?.packages ?? [];
    return pkgs.filter(
      (p) =>
        p.isInstalledForUser0 &&
        tierKind(p) === "safe" &&
        !userProtectedSet.has(p.packageId.toLowerCase()),
    );
  }, [scanData?.packages, userProtectedSet]);

  const handleBulkUninstall = () => {
    const items: RunItem[] = uninstallCandidates.map((p) => ({
      id: p.packageId,
      title: `${p.applicationName} (${p.packageId})`,
      risk: p.isSystemApp ? "HIGH" : "MEDIUM",
    }));
    launchEmulatorRunModal("One-Click Bulk Uninstall (Deep Clean)", items, {
      route: "emulator-debloater:advanced-uninstall",
      payload: {
        instanceId: activeInstanceId,
        expectedDeviceSerial: activeDeviceSerial,
        packageIds: [],
        userProtectedPackages: userProtected,
        operation: 2,
        confirmed: true,
      },
      dangerWarning:
        "Aggressive Deep Clean runs `adb shell pm uninstall --user 0` on verified removable bloatware only. Protected Android core, Google Play, launchers, and user-installed apps/games are excluded. Android APK binaries are not backed up before uninstall.",
    });
  };

  // Action 3: One-Click Apply Pro Performance Tweaks & Verify (strictly eligible applicable/failed tweaks only)
  const perfApplyCandidates = useMemo(() => {
    return (perfData?.tweaks ?? []).filter((t) => {
      const st = tweakStatusKind(t);
      return t.compatibleWithGuest !== false && (st === "not_applied" || st === "failed");
    });
  }, [perfData?.tweaks]);

  const handleBulkPerformanceTweaks = () => {
    const list = perfApplyCandidates;
    if (list.length === 0 && isGuestReady) {
      launchEmulatorRunModal(
        "Apply 80+ Pro Performance Tweaks",
        [{ id: "all-83-tweaks", title: "All 83 Catalog Performance Settings (Inspect + Apply + Verify)", risk: "MEDIUM" }],
        {
          route: "emulator-debloater:perf-apply",
          payload: {
            instanceId: activeInstanceId,
            expectedDeviceSerial: activeDeviceSerial,
            tweakIds: [],
            onlyCompatible: true,
          },
          backupNote: "Original Android guest values saved for rollback before modification",
        },
      );
      return;
    }

    const items: RunItem[] = list.map((t) => ({
      id: t.tweakId,
      title: `${t.key} -> ${t.recommendedValue}`,
      risk: t.compatibleWithGuest ? "LOW" : "MEDIUM",
      restart: t.requiresRestart,
    }));
    launchEmulatorRunModal("Apply 80+ Pro Performance Tweaks", items, {
      route: "emulator-debloater:perf-apply",
      payload: {
        instanceId: activeInstanceId,
        expectedDeviceSerial: activeDeviceSerial,
        tweakIds: [],
        onlyCompatible: true,
      },
      backupNote: "Original Android guest values saved per setting for rollback",
    });
  };

  const handleExportConfig = () =>
    runConnectivityAction("Download Config", "detection", async () => {
      const res = await sendHostRequest<EmulatorConfigExportResponse>(
        "emulator-debloater:export-config",
        { instanceId: activeInstanceId || undefined },
        120000,
      );
      if (res.cancelled) {
        pushActivity("info", "detection", "export-config", "Config export cancelled", "Save dialog dismissed.");
        return;
      }
      if (!res.success) {
        const errMsg = res.message || "Failed to export emulator configuration.";
        toast.error(errMsg);
        pushActivity("error", "detection", "export-config", "Config export failed", errMsg);
        return;
      }
      const summary = `${res.exportedFilesCount} exported, ${res.skippedFilesCount} skipped, ${res.redactedSecretsCount} secret(s) sanitized -> ${res.outputZipPath}`;
      if (!res.isCompleteBackup || res.skippedFilesCount > 0) {
        toast.warning(res.message);
        pushActivity("warning", "detection", "export-config", `Partial config export · ${res.fileName}`, summary);
      } else {
        toast.success(res.message);
        pushActivity("success", "detection", "export-config", `Config exported · ${res.fileName}`, summary);
      }
    });

  /* ── Status Chips (Hero Pill Strip matching Lovable Image 2) ──────────────────────── */

  const emuChip: { tone: StatusTone; label: string } = !backendConnected || !scanData
    ? { tone: "muted", label: "—" }
    : !scanData.emulatorInstalled
      ? { tone: "muted", label: "Not detected" }
      : scanData.emulatorRunning
        ? { tone: "pos", label: "Running" }
        : { tone: "warn", label: "Stopped" };

  const adbChip: { tone: StatusTone; label: string } = !backendConnected || !scanData
    ? { tone: "muted", label: "—" }
    : isGuestReady || scanData.deviceConnected
      ? { tone: "pos", label: "ADB Connected" }
      : scanData.adbServerRunning
        ? { tone: "info", label: "Server Ready" }
        : { tone: "muted", label: "Disconnected" };

  const guestCap = perfData?.guestCapability ?? scanData?.guestCapability ?? null;
  const rootAvailable = Boolean(guestCap?.rootAvailable ?? perfData?.hasRootForProperties);
  const rootChip: { tone: StatusTone; label: string } = !backendConnected || !scanData || !isGuestReady
    ? { tone: "muted", label: "—" }
    : rootAvailable
      ? { tone: "pos", label: "Root Available" }
      : { tone: "warn", label: "Root Unavailable" };

  const deviceChipTone: StatusTone = !activeDeviceSerial ? "muted" : isGuestReady ? "pos" : "warn";

  return (
    <div className="eo-page eo-emd">
      {/* ── A. Control Header ── */}
      <PageHeader
        className="eo-emd-hero"
        guide={null}
        title="Emulator Debloater"
        sub="Android Emulator Management & Performance Suite"
        actions={
          <div className="eo-emd-hero-status" aria-label="Emulator status">
            <StatusIndicator size="sm" label="Emulator" reserve="Not detected" tone={emuChip.tone}>
              {emuChip.label}
            </StatusIndicator>
            <StatusIndicator size="sm" label="ADB" reserve="Disconnected" tone={adbChip.tone} active={busyAction === "Connect ADB"}>
              {adbChip.label}
            </StatusIndicator>
            <StatusIndicator size="sm" label="Device" reserve="emulator-5554" tone={deviceChipTone}>
              {activeDeviceSerial || "None"}
            </StatusIndicator>
            <StatusIndicator
              size="sm"
              label="Root"
              reserve="Root Unavailable"
              tone={rootChip.tone}
              title={guestCap?.adbRootResponse || guestCap?.optionalRootExplanation || undefined}
            >
              {rootChip.label}
            </StatusIndicator>
            <Btn
              variant="secondary"
              size="sm"
              loading={busyAction === "Download Config"}
              disabled={!backendConnected || busyAction === "Download Config" || !scanData?.emulatorInstalled}
              onClick={handleExportConfig}
            >
              <Download className="h-3.5 w-3.5" aria-hidden="true" />
              Download Config
            </Btn>
            <Btn
              variant="secondary"
              size="sm"
              loading={scan.scanning}
              disabled={!backendConnected || scan.scanning}
              onClick={() => scan.refresh()}
            >
              <RefreshCw className="h-3.5 w-3.5" aria-hidden="true" />
              Refresh / Detect
            </Btn>
          </div>
        }
      />

      {/* ── B + C + E. Main Workspace (Device Console + 3 Action Cards | Live Activity) ── */}
      <div className="eo-emd-workspace">
        <div className="eo-emd-main">
          {/* Device Console Card */}
          <section className="eo-card eo-emd-device" aria-label="Emulator device">
            <div className="eo-emd-head">
              <div className="eo-emd-head-title">
                <Cpu className="eo-emd-head-icon" aria-hidden="true" />
                <Label as="h2">Device console</Label>
                {activeInstance && (
                  <>
                    <StatusIndicator size="sm" tone={isGuestReady ? "pos" : scanData?.deviceConnected ? "warn" : "muted"}>
                      {isGuestReady ? "Android Guest Ready" : scanData?.deviceConnected ? "Connecting" : "Offline"}
                    </StatusIndicator>
                    {isGuestReady && (
                      <StatusIndicator
                        size="sm"
                        tone={rootAvailable ? "pos" : "warn"}
                        title={guestCap?.adbRootResponse || guestCap?.suResponse || guestCap?.shellIdentity || undefined}
                      >
                        {rootAvailable
                          ? `Root Available (${guestCap?.rootMethod || "uid=0"})`
                          : `Root Unavailable (${(guestCap?.shellIdentity || "uid=2000").split(/\s+/)[0]})`}
                      </StatusIndicator>
                    )}
                  </>
                )}
                {!backendConnected && (
                  <StatusIndicator size="sm" tone="warn" label="Desktop service">
                    Not connected
                  </StatusIndicator>
                )}
              </div>

              {(scanData?.detectedEmulators?.length ?? 0) > 0 && (
                <PremiumSelect
                  size="sm"
                  label="Target device"
                  value={selectedInstanceId || activeInstance?.instanceId || ""}
                  onChange={(val) => {
                    setSelectedInstanceId(val);
                    const found = scanData?.detectedEmulators?.find((e) => e.instanceId === val);
                    if (found?.adbEndpoint) setCustomEndpoint(found.adbEndpoint);
                  }}
                  options={(scanData?.detectedEmulators ?? []).map((e) => ({
                    value: e.instanceId,
                    label: `${e.displayName} (${e.isRunning ? "Running" : "Stopped"})${e.deviceSerial ? ` · ${e.deviceSerial}` : ""}`,
                  }))}
                />
              )}
            </div>

            <dl className="eo-emd-console">
              <KV
                k="Emulator"
                v={
                  activeInstance?.displayName
                  || (!scanData && (scan.scanning || busyAction === "Detect Emulators")
                    ? "Checking…"
                    : "None")
                }
              />
              <KV
                k="Process"
                v={
                  activeInstance
                    ? activeInstance.isRunning
                      ? `Running${activeInstance.processId ? ` · PID ${activeInstance.processId}` : ""}`
                      : "Stopped"
                    : !scanData && scan.scanning
                      ? "Checking…"
                      : "Stopped"
                }
              />
              <KV
                k="Android Version"
                v={
                  isGuestReady && activeInstance?.androidVersion
                    ? `Android ${activeInstance.androidVersion}`
                    : (scanData?.deviceConnected || nonOnlineDevice) && !isGuestReady
                      ? "Offline"
                      : !scanData && scan.scanning
                        ? "Checking…"
                        : "Unavailable"
                }
              />
              <KV
                k="Device Serial"
                v={
                  activeDeviceSerial
                    ? activeDeviceSerial
                    : nonOnlineDevice
                      ? `${nonOnlineDevice.serial} (${nonOnlineDevice.state || "Offline"})`
                      : !scanData && scan.scanning
                        ? "Checking…"
                        : "None"
                }
                mono
              />
              <KV
                k="ADB Server"
                v={
                  !scanData && scan.scanning
                    ? "Checking…"
                    : scanData?.adbServerRunning
                      ? scanData.deviceConnected || isGuestReady
                        ? `ADB Connected (${scanData.adbResolutionSource || "ADB"})`
                        : "Server Ready"
                      : scanData?.adbResolvedPath
                        ? "Stopped"
                        : "Unavailable"
                }
              />
            </dl>
            {(scanData?.connectionMessage || (backendConnected && scanData?.adbResolvedPath) || guestCap?.optionalRootExplanation) && (
              <p className="eo-emd-note">
                {scanData?.connectionMessage}
                {scanData?.connectionMessage && backendConnected && scanData?.adbResolvedPath ? " · " : ""}
                {backendConnected && scanData?.adbResolvedPath ? (
                  <>
                    ADB: <span className="font-mono">{scanData.adbResolvedPath}</span>
                  </>
                ) : null}
                {isGuestReady && guestCap?.optionalRootExplanation ? ` · ${guestCap.optionalRootExplanation}` : null}
              </p>
            )}

            <div className="eo-emd-actions">
              <Btn
                variant="secondary"
                size="sm"
                loading={busyAction === "Detect Emulators"}
                disabled={!backendConnected}
                onClick={handleDetectOnly}
              >
                <Radar className="h-3.5 w-3.5" aria-hidden="true" />
                Detect Emulator
              </Btn>
              <Btn
                variant="secondary"
                size="sm"
                loading={busyAction === "Connect ADB"}
                disabled={!backendConnected}
                onClick={() => handleConnectEndpoint("127.0.0.1:5555")}
              >
                <PlugZap className="h-3.5 w-3.5" aria-hidden="true" />
                Connect Default (5555)
              </Btn>
              <Btn
                variant="secondary"
                size="sm"
                aria-expanded={customOpen}
                disabled={!backendConnected}
                onClick={() => setCustomOpen((v) => !v)}
              >
                <Network className="h-3.5 w-3.5" aria-hidden="true" />
                Custom IP / Port
              </Btn>
              <Btn
                variant="secondary"
                size="sm"
                loading={busyAction === "Restart ADB Server"}
                disabled={!backendConnected}
                onClick={handleRestartAdb}
              >
                <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                Restart ADB
              </Btn>
              {backendConnected && (
                <Btn
                  variant="ghost"
                  size="sm"
                  loading={busyAction === "Refresh Devices"}
                  onClick={handleRefreshDevices}
                >
                  <Smartphone className="h-3.5 w-3.5" aria-hidden="true" />
                  Devices ({scanData?.connectedDevices?.length ?? 0})
                </Btn>
              )}
              {activeDeviceSerial && (
                <Btn
                  variant="ghost"
                  size="sm"
                  loading={busyAction === "Disconnect ADB"}
                  onClick={() => handleDisconnect(activeDeviceSerial)}
                >
                  Disconnect
                </Btn>
              )}
              {isGuestReady && (
                <Btn
                  variant="ghost"
                  size="sm"
                  loading={busyAction === "Install APK"}
                  onClick={handleInstallApk}
                >
                  <Upload className="h-3.5 w-3.5" aria-hidden="true" />
                  Install APK
                </Btn>
              )}
            </div>

            {customOpen && (
              <div className="eo-emd-endpoint" aria-label="Custom ADB endpoint">
                <label>
                  <span>ADB Endpoint (IP:Port)</span>
                  <input
                    className="eo-emd-input"
                    style={{ width: 210 }}
                    value={customEndpoint}
                    onChange={(e) => setCustomEndpoint(e.target.value)}
                    placeholder="127.0.0.1:5555"
                    spellCheck={false}
                  />
                </label>
                <Btn
                  size="sm"
                  variant="primary"
                  loading={busyAction === "Connect ADB"}
                  disabled={!backendConnected || !customEndpoint.trim()}
                  onClick={() => handleConnectEndpoint()}
                >
                  <PlugZap className="h-3.5 w-3.5" aria-hidden="true" />
                  Connect
                </Btn>
              </div>
            )}
          </section>

          {/* 3 Compact Equal-Height Primary Action Cards */}
          <section className="eo-emd-actions-grid" aria-label="One-click operations">
            <ActionCard
              tone="cyan"
              icon={<ShieldCheck />}
              badge="Safe & recommended"
              title="ONE-CLICK BULK DISABLE"
              desc="Safely disable eligible unnecessary emulator packages."
            >
              <Btn
                variant="primary"
                disabled={!isGuestReady || safeBloatCandidates.length === 0}
                onClick={handleBulkDisableBloatware}
              >
                <ShieldCheck className="h-3.5 w-3.5" aria-hidden="true" />
                Disable Bloatware
              </Btn>
            </ActionCard>

            <ActionCard
              tone="red"
              icon={<Trash2 />}
              badge="Aggressive / deep clean"
              title="ONE-CLICK BULK UNINSTALL"
              desc="Remove eligible unwanted emulator packages."
            >
              <Btn
                variant="danger"
                disabled={!isGuestReady || uninstallCandidates.length === 0}
                onClick={handleBulkUninstall}
              >
                <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
                Uninstall Bloatware
              </Btn>
            </ActionCard>

            <ActionCard
              tone="violet"
              icon={<Gauge />}
              badge="Gaming performance"
              title="80+ PRO PERFORMANCE TWEAKS"
              desc="Apply eligible Android emulator performance optimizations with verified readback."
            >
              <Btn
                variant="primary"
                disabled={!isGuestReady}
                onClick={handleBulkPerformanceTweaks}
              >
                <Zap className="h-3.5 w-3.5" aria-hidden="true" />
                Apply Performance Tweaks
              </Btn>
            </ActionCard>
          </section>
        </div>

        {/* Live Activity Terminal Aside */}
        <aside className="eo-card eo-emd-live" aria-label="Emulator live activity">
          <div className="eo-emd-live-head">
            <div className="eo-emd-live-head-row">
              <div className="min-w-0">
                <Label as="h2" className="eo-emd-live-title">
                  <Terminal className="h-3.5 w-3.5" aria-hidden="true" />
                  Live Activity
                </Label>
                <p className="eo-emd-meta">ADB &amp; optimization stream</p>
              </div>
              <div className="eo-emd-term-actions">
                <button
                  type="button"
                  className="eo-emd-term-btn"
                  data-active={autoScrollPaused ? "true" : undefined}
                  aria-pressed={autoScrollPaused}
                  onClick={handleTogglePause}
                  title={autoScrollPaused ? "Resume auto-scroll" : "Pause auto-scroll"}
                  data-testid="emd-term-pause"
                >
                  {autoScrollPaused ? <Play className="h-3 w-3" aria-hidden="true" /> : <Pause className="h-3 w-3" aria-hidden="true" />}
                  {autoScrollPaused ? "Resume" : "Pause"}
                </button>
                <button
                  type="button"
                  className="eo-emd-term-btn"
                  onClick={handleClearActivity}
                  disabled={activityFeed.length === 0}
                  title="Clear terminal logs"
                  data-testid="emd-term-clear"
                >
                  <Trash2 className="h-3 w-3" aria-hidden="true" />
                  Clear
                </button>
              </div>
            </div>
            {autoScrollPaused && (
              <button
                type="button"
                className="eo-emd-live-paused"
                onClick={handleTogglePause}
                title="Click to resume auto-scroll and jump to latest event"
              >
                <span>Auto-scroll paused</span>
                {unreadWhilePaused > 0 && (
                  <span className="eo-emd-live-unread">
                    +{unreadWhilePaused} new event{unreadWhilePaused === 1 ? "" : "s"} · Jump to bottom
                  </span>
                )}
              </button>
            )}
          </div>

          <div
            ref={termViewportRef}
            className="eo-emd-term"
            role="log"
            aria-live="polite"
            aria-label="Backend activity terminal"
          >
            {activityFeed.length === 0 ? (
              <div className="eo-emd-term-empty">
                <span className="eo-emd-term-prompt">$</span>
                <span>Awaiting live emulator, ADB, and optimization backend events…</span>
              </div>
            ) : (
              <div className="eo-emd-term-rows">
                {activityFeed.map((e) => {
                  const detail =
                    e.message && e.message.trim() && e.message.trim() !== e.title.trim()
                      ? e.message.trim()
                      : "";
                  return (
                    <div
                      key={e.id}
                      className="eo-emd-term-row"
                      data-level={e.level}
                      data-cat={e.category}
                    >
                      <time className="eo-emd-term-ts" dateTime={e.timestamp}>
                        [{formatClock(e.timestamp)}]
                      </time>
                      <span className="eo-emd-term-lvl">{terminalLevelTag(e.level)}</span>
                      {e.source && <span className="eo-emd-term-src">[{e.source}]</span>}
                      <span className="eo-emd-term-msg">
                        <span className="eo-emd-term-title">{e.title}</span>
                        {detail && <span className="eo-emd-term-detail"> — {detail}</span>}
                      </span>
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        </aside>
      </div>

      {/* Shared Optimization Execution Modal (Approve -> Backup -> OpProgress -> ExecutionResultPanel) */}
      <RunModal
        open={runOpen}
        onClose={() => {
          setRunOpen(false);
          scan.refresh();
        }}
        profile={runTitle}
        count={runItems.length}
        items={runItems}
        emulatorRequest={runEmulatorReq}
        onCompleteRaw={(raw) => {
          const rec = (raw && typeof raw === "object" ? raw : {}) as Record<string, unknown>;
          const updatedScan = (rec["updatedScan"] ?? rec["UpdatedScan"]) as
            | EmulatorDebloatScanResponse
            | EmulatorPerformanceScanResponse
            | undefined;
          if (updatedScan && "packages" in updatedScan && Array.isArray(updatedScan.packages)) {
            setScanData(updatedScan);
          } else if (updatedScan && "tweaks" in updatedScan && Array.isArray(updatedScan.tweaks)) {
            setPerfData(updatedScan);
          }
          pushActivity("success", "debloat", "RunModal", `${runTitle} finished`, `${runItems.length} target(s) processed`);
        }}
      />
    </div>
  );
}

function ActionCard({
  tone,
  icon,
  badge,
  title,
  desc,
  children,
}: {
  tone: "cyan" | "red" | "violet";
  icon: ReactNode;
  badge: string;
  title: string;
  desc: string;
  children: ReactNode;
}) {
  return (
    <article className="eo-card eo-emd-act" data-tone={tone}>
      <span className="eo-emd-act-wash" aria-hidden="true" />
      <div className="eo-emd-act-top">
        <span className="eo-emd-act-icon" aria-hidden="true">{icon}</span>
        <span className="eo-emd-act-badge">{badge}</span>
      </div>
      <h3 className="eo-emd-act-title">{title}</h3>
      <p className="eo-emd-act-desc">{desc}</p>
      <div className="eo-emd-act-cta">{children}</div>
    </article>
  );
}
