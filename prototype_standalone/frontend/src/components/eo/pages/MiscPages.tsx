// AiOptimizationView, BackupRestoreView, SettingsView, AboutView
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { hasNativeBackend, useIsBackendConnected, isDesktopApp } from "@/lib/eo/nativeBridge";
import { reconnectBackend } from "@/lib/eo/connectionStore";
import { sendHostRequest, subscribeHostEvent } from "@/lib/eo/hostRpc";
import { readHostOutcome, type HostOutcome } from "@/lib/eo/hostOutcome";
import { parseReadings, type ScanReadings } from "@/lib/eo/dashboardScan";
import {
  Badge,
  Bar,
  Btn,
  Card,
  Chips,
  Cols,
  Details,
  EmptyState,
  KV,
  Label,
  Modal,
  PageHeader,
  PremiumCircularCheckbox,
  RiskBadge,
  SearchBox,
  SectionTitle,
  Stepper,
  StatTiles,
  Toggle,
  whyDisabled,
} from "../kit";
import { GuideTip } from "../Guide";
import { usePageScan } from "../usePageScan";
import { useAppearance } from "../Appearance";
import { SettingsCenter } from "../SettingsCenter";
import { AiProcessKillerPanel } from "../AiProcessKillerPanel";
import { syncProcessKiller, useProcessKillerLive } from "../processKillerLiveStore";
import {
  useSettings,
  toggleAiOptimization,
  setAiFeature,
  useConfigVerification,
  useSettingsSaveStatus,
} from "../settingsStore";
import { deriveAiEngineControlState, type AiEngineControlId } from "@/lib/eo/aiOptimizationNormalizer";
import { AI_FEATURES, aiFeatureActive, serviceDisabledReason, type AiFeature } from "@/lib/eo/settings";
import { CountUp, NumberField, RangeSlider, Segmented } from "../controls";
import { StatusIndicator, type StatusTone } from "../StatusIndicator";
import {
  Activity,
  AlertCircle,
  Check,
  CheckCircle2,
  CheckSquare,
  Cpu,
  Eye,
  Feather,
  FileCode,
  Flame,
  Folder,
  Info,
  Layers,
  Maximize2,
  MemoryStick,
  Monitor,
  Play,
  Plus,
  RotateCcw,
  ShieldAlert,
  ShieldCheck,
  Sliders,
  SlidersHorizontal,
  Sparkles,
  Square,
  Target,
  Trash2,
  Zap,
  Loader2,
} from "lucide-react";
import { useOptimizationFlow, type FlowOutcome } from "../useOptimizationFlow";
import type { DetailStatus } from "@/lib/eo/progressModel";
import { RestorePointDialog } from "../RestorePoint";
import { WorkloadOptimizationPanel } from "../WorkloadOptimizationPanel";
import { useWorkloads, workloadActions } from "../workloadStore";
import { PremiumSelect } from "../dropdown";
import { useRestoreState } from "../restorePointStore";
import { SYSTEM_DRIVE } from "@/lib/eo/restorePoint";
import { CATALOG, type Risk } from "@/lib/eo/data";
import { cn } from "@/lib/utils";
import { toast } from "sonner";

/* ───────── AI OPTIMIZATION (2 sub-modules via top segmented control) ───────── */

interface PowerPlanItem {
  name: string;
  guid: string;
  type: "AI_CUSTOM" | "WINDOWS_STANDARD" | "WINDOWS_ULTIMATE" | "CUSTOM_USER";
  description: string;
  cpuMin: number;
  cpuMax: number;
  cooling: "Active" | "Passive";
}

const DEFAULT_POWER_PLANS: PowerPlanItem[] = [
  {
    name: "Error Optimizer AI — Max Performance",
    guid: "a1b00001-e0e0-4000-8000-000000000001",
    type: "AI_CUSTOM",
    description:
      "Adaptive AI scheme: 5%-100% adaptive processor scaling with zero-latency autonomous boost, active cooling, low-jitter thread dispatch, and full PCIe link speed.",
    cpuMin: 5,
    cpuMax: 100,
    cooling: "Active",
  },
  {
    name: "Error Optimizer AI — Battery Efficiency",
    guid: "a1b00002-e0e0-4000-8000-000000000002",
    type: "AI_CUSTOM",
    description:
      "Calibrated battery efficiency: 5%-80% processor scaling, passive cooling on DC, EPP energy bias, and PCIe ASPM maximum power savings.",
    cpuMin: 5,
    cpuMax: 80,
    cooling: "Passive",
  },
  {
    name: "Ultimate Performance",
    guid: "e9a42b02-d5df-448d-aa00-03f14749eb61",
    type: "WINDOWS_ULTIMATE",
    description: "OEM high-performance workstation scheme with disabled micro-latencies.",
    cpuMin: 100,
    cpuMax: 100,
    cooling: "Active",
  },
  {
    name: "High performance",
    guid: "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
    type: "WINDOWS_STANDARD",
    description: "Favors performance over energy consumption across all CPU p-states.",
    cpuMin: 100,
    cpuMax: 100,
    cooling: "Active",
  },
  {
    name: "Balanced",
    guid: "381b4222-f694-41f0-9685-ff5bb260df2e",
    type: "WINDOWS_STANDARD",
    description: "Standard Windows dynamic scaling balancing performance and power usage.",
    cpuMin: 5,
    cpuMax: 100,
    cooling: "Active",
  },
  {
    name: "Power saver",
    guid: "a1841308-3541-4fab-bc81-f71556f20b4a",
    type: "WINDOWS_STANDARD",
    description: "Reduces processor performance to save energy and extend laptop battery life.",
    cpuMin: 5,
    cpuMax: 70,
    cooling: "Passive",
  },
];

export function AiOptimizationPage() {
  const connected = useIsBackendConnected();
  const appSettings = useSettings();
  const configVerification = useConfigVerification();
  const saveStatus = useSettingsSaveStatus();
  // One AI master for the whole app: the same field Settings and Auto Optimize toggle.
  const aiMasterEnabled = appSettings.aiOptimizationEnabled;

  // Active Sub-Module Navigation (WORKLOAD OPTIMIZATION | POWER PLAN OPTIMIZATION | AI PROCESS KILLER)
  const [mod, setMod] = useState(() => {
    try {
      const hashQuery = window.location.hash.includes("?") ? window.location.hash.split("?")[1] : "";
      const rawTab = (
        new URLSearchParams(window.location.search).get("tab") ||
        new URLSearchParams(hashQuery).get("tab") ||
        ""
      ).toLowerCase();
      if (rawTab === "process-killer" || rawTab === "ai-process-killer") return "AI PROCESS KILLER";
      if (rawTab === "power-plan") return "POWER PLAN OPTIMIZATION";
    } catch { }
    return "WORKLOAD OPTIMIZATION";
  });

  /* ────────────── 1. WORKLOAD OPTIMIZER STATE (shared, event-driven) ────────────── */
  const wl = useWorkloads();
  const wlResolved = wl.workloads;
  const activeWorkloads = wlResolved.filter((w) => w.status === "OPTIMIZED");

  /* ────────────── 2. POWER PLAN GOVERNOR STATE ────────────── */
  const [powerPlans, setPowerPlans] = useState<PowerPlanItem[]>(() => (isDesktopApp() ? [] : DEFAULT_POWER_PLANS));
  const [activePowerPlan, setActivePowerPlan] = useState<string | null>(null);
  const [activePowerPlanGuid, setActivePowerPlanGuid] = useState<string | null>(null);
  const [lastVerifiedSettings, setLastVerifiedSettings] = useState<Array<{
    name: string;
    supported: boolean;
    verified: boolean;
    currentAC?: number;
    targetAC?: number;
    currentDC?: number;
    targetDC?: number;
    description?: string;
  }> | null>(null);
  const [lastPowerActivationMeta, setLastPowerActivationMeta] = useState<{
    status: "APPLIED" | "PARTIALLY_APPLIED" | "ALREADY_OPTIMAL" | "FAILED";
    schemeName: string;
    total: number;
    verified: number;
    unsupported: number;
    failed: number;
    unsupportedNames: string[];
    failedNames: string[];
  } | null>(null);
  const [powerRecommendation, setPowerRecommendation] = useState<{
    planName?: string;
    planGuid?: string;
    hardware?: string;
    reason?: string;
    isOptimal?: boolean;
  } | null>(null);
  const [activatingPlan, setActivatingPlan] = useState<string | null>(null);
  const [autoGovernorRunning, setAutoGovernorRunning] = useState<boolean | null>(null);
  const [governorLastError, setGovernorLastError] = useState<string | null>(null);
  const [lastActivationError, setLastActivationError] = useState<string | null>(null);
  const [backendPolicyEnabled, setBackendPolicyEnabled] = useState<boolean | null>(null);
  const [savingFeature, setSavingFeature] = useState<AiEngineControlId | null>(null);
  // Automatic power-plan selection follows detected workloads only while AI Power Plan is active (Settings → AI Optimization).
  const autoPowerPlan = backendPolicyEnabled ?? aiFeatureActive(appSettings, "powerPlan");

  const isPlanActive = (p: PowerPlanItem) => {
    if (activePowerPlanGuid && p.guid) {
      return activePowerPlanGuid.toLowerCase() === p.guid.toLowerCase();
    }
    if (!activePowerPlan) return false;
    return activePowerPlan.toLowerCase() === p.name.toLowerCase();
  };

  const refreshPowerPlans = async (notify = false) => {
    if (!hasNativeBackend()) return;
    try {
      const [res] = await Promise.all([
        sendHostRequest<{
          activeName?: string;
          activeGuid?: string;
          plans?: Array<Record<string, unknown>>;
          recommendedPlan?: string;
          recommendedGuid?: string;
          hardware?: string;
          recommendationReason?: string;
          reason?: string;
          isOptimal?: boolean;
          autoGovernorRunning?: boolean;
          governorState?: string;
          governorLastError?: string | null;
          lastActivationError?: string | null;
          lastActivation?: Record<string, unknown> | null;
          policyEnabled?: boolean;
          recommendation?: {
            planName?: string;
            planGuid?: string;
            hardware?: string;
            reason?: string;
            isOptimal?: boolean;
          };
        }>("power:discover", undefined, 25000),
        sendHostRequest<{ readings?: unknown }>("system:scan", undefined, 25000).catch(() => null),
      ]);
      // Strict readback: derive active plan ONLY from Windows-confirmed activeName/activeGuid or plans[].isActive
      const rawPlans = Array.isArray(res?.plans) ? res.plans : [];
      const activeEntry = rawPlans.find((p) => Boolean(p["isActive"] ?? p["IsActive"]));
      const readbackGuid = res?.activeGuid || (activeEntry ? String(activeEntry["guid"] ?? activeEntry["Guid"] ?? "") : "");
      const readbackName = res?.activeName || (activeEntry ? String(activeEntry["name"] ?? activeEntry["Name"] ?? "") : "");
      setActivePowerPlan(readbackName || null);
      setActivePowerPlanGuid(readbackGuid || null);
      const govRunning =
        typeof res?.autoGovernorRunning === "boolean"
          ? res.autoGovernorRunning
          : res?.governorState
            ? res.governorState.toLowerCase() === "running"
            : null;
      setAutoGovernorRunning(govRunning);
      setGovernorLastError(typeof res?.governorLastError === "string" && res.governorLastError ? res.governorLastError : null);
      setLastActivationError(typeof res?.lastActivationError === "string" && res.lastActivationError ? res.lastActivationError : null);
      setBackendPolicyEnabled(typeof res?.policyEnabled === "boolean" ? res.policyEnabled : null);
      if (res?.lastActivation && typeof res.lastActivation === "object") {
        const la = res.lastActivation;
        const laSettings = Array.isArray(la["verifiedSettings"] ?? la["VerifiedSettings"])
          ? ((la["verifiedSettings"] ?? la["VerifiedSettings"]) as Array<{
              name: string;
              supported: boolean;
              verified: boolean;
              currentAC?: number;
              targetAC?: number;
              currentDC?: number;
              targetDC?: number;
              description?: string;
            }>)
          : null;
        if (laSettings && laSettings.length > 0) setLastVerifiedSettings(laSettings);
        const laRawStatus = String(la["activationStatus"] ?? la["ActivationStatus"] ?? "").toUpperCase();
        const laStatus: "APPLIED" | "PARTIALLY_APPLIED" | "ALREADY_OPTIMAL" | "FAILED" =
          laRawStatus === "FAILED"
            ? "FAILED"
            : laRawStatus === "PARTIALLY_APPLIED"
              ? "PARTIALLY_APPLIED"
              : laRawStatus === "ALREADY_OPTIMAL"
                ? "ALREADY_OPTIMAL"
                : "APPLIED";
        setLastPowerActivationMeta({
          status: laStatus,
          schemeName: String(la["activeSchemeName"] ?? la["ActiveSchemeName"] ?? readbackName ?? ""),
          total: Number(la["settingsTotal"] ?? la["SettingsTotal"] ?? laSettings?.length ?? 0),
          verified: Number(la["settingsVerified"] ?? la["SettingsVerified"] ?? 0),
          unsupported: Number(la["settingsUnsupported"] ?? la["SettingsUnsupported"] ?? 0),
          failed: Number(la["settingsFailed"] ?? la["SettingsFailed"] ?? 0),
          unsupportedNames: Array.isArray(la["unsupportedSettingNames"]) ? (la["unsupportedSettingNames"] as string[]) : [],
          failedNames: Array.isArray(la["failedSettingNames"]) ? (la["failedSettingNames"] as string[]) : [],
        });
      }
      if (res?.recommendation) {
        setPowerRecommendation(res.recommendation);
      } else if (res?.recommendedPlan || res?.recommendedGuid || res?.recommendationReason || res?.reason) {
        const nextRec: {
          planName?: string;
          planGuid?: string;
          hardware?: string;
          reason?: string;
          isOptimal?: boolean;
        } = {};
        if (res.recommendedPlan) nextRec.planName = res.recommendedPlan;
        if (res.recommendedGuid) nextRec.planGuid = res.recommendedGuid;
        if (res.hardware) nextRec.hardware = res.hardware;
        const reasonVal = res.recommendationReason ?? res.reason;
        if (reasonVal) nextRec.reason = reasonVal;
        if (typeof res.isOptimal === "boolean") nextRec.isOptimal = res.isOptimal;
        setPowerRecommendation(nextRec);
      }
      if (Array.isArray(res?.plans) && res.plans.length > 0) {
        const discovered: PowerPlanItem[] = res.plans.map((p) => {
          const name = String(p["name"] ?? p["Name"] ?? p["friendlyName"] ?? "Windows Power Plan");
          const guid = String(p["guid"] ?? p["Guid"] ?? name);
          const typeRaw = String(p["planType"] ?? p["PlanType"] ?? p["type"] ?? "");
          const type: PowerPlanItem["type"] =
            typeRaw.includes("AI") || name.includes("Error Optimizer AI")
              ? "AI_CUSTOM"
              : name.toLowerCase().includes("ultimate")
                ? "WINDOWS_ULTIMATE"
                : typeRaw.includes("CUSTOM")
                  ? "CUSTOM_USER"
                  : "WINDOWS_STANDARD";
          return {
            name,
            guid,
            type,
            description: String(p["description"] ?? p["Description"] ?? `Power scheme GUID ${guid}`),
            cpuMin: Number(p["cpuMin"] ?? 5),
            cpuMax: Number(p["cpuMax"] ?? 100),
            cooling: "Active",
          };
        });
        setPowerPlans(discovered);
      }
      if (notify) toast.success("AI Optimization & Power Plans refreshed");
    } catch (err) {
      if (notify) toast.error("Power plan scan failed", { description: err instanceof Error ? err.message : String(err) });
    }
  };

  const scan = usePageScan("ai-optimization", async () => {
    await Promise.all([
      refreshPowerPlans(false),
      workloadActions.rescan().catch(() => undefined),
      syncProcessKiller().catch(() => undefined),
    ]);
  });

  useEffect(() => {
    if (connected) {
      void refreshPowerPlans(false);
      void syncProcessKiller();
      const unsubCfg = subscribeHostEvent<Record<string, unknown>>("event", (msg) => {
        if (msg["event"] === "global-config:changed" || msg["event"] === "settings:changed") {
          void refreshPowerPlans(false);
          void syncProcessKiller();
        }
      });
      return () => {
        unsubCfg();
      };
    } else if (isDesktopApp()) {
      setPowerPlans([]);
      setActivePowerPlan(null);
      setActivePowerPlanGuid(null);
      setPowerRecommendation(null);
      setAutoGovernorRunning(null);
      setBackendPolicyEnabled(null);
      setLastVerifiedSettings(null);
      setLastPowerActivationMeta(null);
      setGovernorLastError(null);
      setLastActivationError(null);
    }
    return undefined;
  }, [connected]);

  // Re-sync actual Windows power plan when active workloads transition
  const prevOptimized = useRef(activeWorkloads.length);
  useEffect(() => {
    const prev = prevOptimized.current;
    prevOptimized.current = activeWorkloads.length;
    if (!connected || !autoPowerPlan || prev === activeWorkloads.length) return;
    void refreshPowerPlans(false);
  }, [activeWorkloads.length, autoPowerPlan, connected]);

  /* Modal state for creating power plan */
  const [planModalOpen, setPlanModalOpen] = useState(false);
  const [newPlanName, setNewPlanName] = useState("EO Custom Performance");
  const [newPlanBaseScheme, setNewPlanBaseScheme] = useState("High performance");
  const [newPlanCpuMin, setNewPlanCpuMin] = useState(100);
  const [newPlanCpuMax, setNewPlanCpuMax] = useState(100);
  const [newPlanCooling, setNewPlanCooling] = useState<"Active" | "Passive">("Active");

  /* Power actions need the Windows service; explain instead of failing after a click */
  const powerOffline = whyDisabled([!connected, "Connect the ERROR OPTIMIZER background service to change power plans"]);

  /* Handlers */
  const handleRefresh = () => {
    void refreshPowerPlans(true);
  };

  const handleActivatePowerPlan = async (p: string) => {
    setActivatingPlan(p);
    try {
      const pLower = p.toLowerCase();
      const matched = powerPlans.find(
        (x) => x.guid.toLowerCase() === pLower || x.name.toLowerCase() === pLower
      );
      const matchedNameLower = matched?.name.toLowerCase() ?? "";
      const isAiCustom = matched?.type === "AI_CUSTOM";
      const isAiMax =
        pLower.includes("ai max") ||
        pLower.includes("a1b00001") ||
        (pLower.includes("error optimizer ai") && pLower.includes("max performance")) ||
        (isAiCustom && matchedNameLower.includes("max performance"));
      const isAiBattery =
        pLower.includes("ai battery") ||
        pLower.includes("a1b00002") ||
        (pLower.includes("error optimizer ai") && pLower.includes("battery efficiency")) ||
        (isAiCustom && matchedNameLower.includes("battery efficiency"));

      interface PowerActivationResponse {
        success?: boolean;
        Success?: boolean;
        alreadyActive?: boolean;
        AlreadyActive?: boolean;
        verified?: boolean;
        Verified?: boolean;
        activeSchemeVerified?: boolean;
        ActiveSchemeVerified?: boolean;
        activationStatus?: string;
        ActivationStatus?: string;
        settingsTotal?: number;
        SettingsTotal?: number;
        settingsVerified?: number;
        SettingsVerified?: number;
        settingsUnsupported?: number;
        SettingsUnsupported?: number;
        settingsFailed?: number;
        SettingsFailed?: number;
        unsupportedSettingNames?: string[];
        UnsupportedSettingNames?: string[];
        failedSettingNames?: string[];
        FailedSettingNames?: string[];
        name?: string;
        Name?: string;
        activeSchemeName?: string;
        ActiveSchemeName?: string;
        guid?: string;
        Guid?: string;
        activeSchemeGuid?: string;
        ActiveSchemeGuid?: string;
        message?: string;
        Message?: string;
        verifiedSettings?: Array<{
          name: string;
          supported: boolean;
          verified: boolean;
          currentAC?: number;
          targetAC?: number;
          currentDC?: number;
          targetDC?: number;
          description?: string;
        }>;
      }
      let res: PowerActivationResponse | null = null;

      if (isAiMax) {
        res = await sendHostRequest<PowerActivationResponse>(
          "power:create-ai-max",
          undefined,
          30000
        );
      } else if (isAiBattery) {
        res = await sendHostRequest<PowerActivationResponse>(
          "power:create-ai-battery",
          undefined,
          30000
        );
      } else if (pLower.includes("ultimate") || pLower.includes("e9a42b02")) {
        res = await sendHostRequest<PowerActivationResponse>(
          "power:enable-ultimate",
          undefined,
          30000
        );
      } else if (pLower === "balanced" || pLower.includes("381b4222")) {
        res = await sendHostRequest<PowerActivationResponse>(
          "power:restore-balanced",
          undefined,
          30000
        );
      } else {
        const targetGuid = matched?.guid && matched.guid.includes("-") ? matched.guid : p;
        res = await sendHostRequest<PowerActivationResponse>(
          "power:apply",
          { guid: targetGuid },
          30000
        );
      }

      const okSuccess = Boolean(res?.success ?? res?.Success);
      const okVerified = Boolean(res?.verified ?? res?.Verified ?? res?.activeSchemeVerified ?? res?.ActiveSchemeVerified);
      const respMessage = res?.message ?? res?.Message;

      if (!res || !okSuccess || !okVerified) {
        setLastActivationError(respMessage || "Windows rejected power scheme activation or readback verification failed.");
        setLastPowerActivationMeta({
          status: "FAILED",
          schemeName: matched?.name ?? p,
          total: 0,
          verified: 0,
          unsupported: 0,
          failed: 0,
          unsupportedNames: [],
          failedNames: [],
        });
        toast.error(`Activation Failed`, {
          description: respMessage || "Windows rejected power scheme activation or readback verification failed.",
        });
        await refreshPowerPlans(false);
        return;
      }

      setLastActivationError(null);
      const activeName = res.activeSchemeName ?? res.ActiveSchemeName ?? res.name ?? res.Name ?? "";
      const activeGuid = res.activeSchemeGuid ?? res.ActiveSchemeGuid ?? res.guid ?? res.Guid ?? "";
      // Only update active plan from confirmed Windows readback fields
      if (okVerified && activeGuid) {
        setActivePowerPlanGuid(activeGuid);
        if (activeName) setActivePowerPlan(activeName);
      }

      const nextSettings = res.verifiedSettings ?? [];
      if (nextSettings.length > 0) {
        setLastVerifiedSettings(nextSettings);
      } else {
        setLastVerifiedSettings(null);
      }

      const totalSettings = res.settingsTotal ?? res.SettingsTotal ?? nextSettings.length;
      const verifiedSettings = res.settingsVerified ?? res.SettingsVerified ?? nextSettings.filter((x) => x.verified).length;
      const unsupportedSettings = res.settingsUnsupported ?? res.SettingsUnsupported ?? nextSettings.filter((x) => !x.supported).length;
      const failedSettings = res.settingsFailed ?? res.SettingsFailed ?? nextSettings.filter((x) => x.supported && !x.verified).length;
      const unsupportedNames =
        res.unsupportedSettingNames ?? res.UnsupportedSettingNames ?? nextSettings.filter((x) => !x.supported).map((x) => x.name);
      const failedNames =
        res.failedSettingNames ?? res.FailedSettingNames ?? nextSettings.filter((x) => x.supported && !x.verified).map((x) => x.name);
      const alreadyActive = Boolean(res.alreadyActive ?? res.AlreadyActive);
      const isPartial = totalSettings > 0 && (unsupportedSettings > 0 || failedSettings > 0);
      const rawStatus = String(res.activationStatus ?? res.ActivationStatus ?? "").toUpperCase();
      const activationStatus: "APPLIED" | "PARTIALLY_APPLIED" | "ALREADY_OPTIMAL" | "FAILED" =
        rawStatus === "PARTIALLY_APPLIED" || isPartial
          ? "PARTIALLY_APPLIED"
          : rawStatus === "ALREADY_OPTIMAL" || alreadyActive
            ? "ALREADY_OPTIMAL"
            : "APPLIED";

      setLastPowerActivationMeta({
        status: activationStatus,
        schemeName: activeName,
        total: totalSettings,
        verified: verifiedSettings,
        unsupported: unsupportedSettings,
        failed: failedSettings,
        unsupportedNames,
        failedNames,
      });

      if (activationStatus === "PARTIALLY_APPLIED") {
        const summaryParts = [
          `${verifiedSettings}/${totalSettings} settings confirmed`,
          ...(unsupportedSettings > 0 ? [`${unsupportedSettings} unsupported`] : []),
          ...(failedSettings > 0 ? [`${failedSettings} failed${failedNames.length ? ` (${failedNames.join(", ")})` : ""}`] : []),
        ];
        toast.warning(`Power Plan Activated (Partial): ${activeName}`, {
          description: `Verified active Windows scheme. ${summaryParts.join(" · ")}.`,
        });
      } else if (activationStatus === "ALREADY_OPTIMAL") {
        toast.info(`Power Plan Already Optimal: ${activeName}`, {
          description: totalSettings > 0
            ? `${verifiedSettings}/${totalSettings} settings confirmed on active scheme.`
            : `Verified '${activeName}' (${activeGuid}) is already active.`,
        });
      } else {
        const desc = totalSettings > 0
          ? `Verified active plan '${activeName}'. ${verifiedSettings}/${totalSettings} settings confirmed.`
          : `Verified '${activeName}' (${activeGuid}) as active Windows scheme.`;
        toast.success(`Power Plan Activated: ${activeName}`, {
          description: desc,
        });
      }

      await refreshPowerPlans(false);
    } catch (err) {
      toast.error(`Power plan activation error`, {
        description: err instanceof Error ? err.message : String(err),
      });
      await refreshPowerPlans(false);
    } finally {
      setActivatingPlan(null);
    }
  };

  const handleCreatePowerPlan = async () => {
    if (!newPlanName.trim()) return;
    try {
      const res = (await sendHostRequest("power:create-ai-max", {
        name: newPlanName.trim(),
        baseScheme: newPlanBaseScheme,
        cpuMin: newPlanCpuMin,
        cpuMax: newPlanCpuMax,
        cooling: newPlanCooling,
      }, 30000)) as {
        success?: boolean;
        Success?: boolean;
        verified?: boolean;
        Verified?: boolean;
        name?: string;
        Name?: string;
        activeSchemeName?: string;
        ActiveSchemeName?: string;
        guid?: string;
        message?: string;
        Message?: string;
      };
      setPlanModalOpen(false);
      const createdOk = Boolean((res?.success ?? res?.Success) && (res?.verified ?? res?.Verified));
      const createdName = res?.name ?? res?.Name ?? res?.activeSchemeName ?? res?.ActiveSchemeName ?? newPlanName.trim();
      const createdMsg = res?.message ?? res?.Message;
      const cSettings = (res as { verifiedSettings?: typeof lastVerifiedSettings })?.verifiedSettings ?? null;
      if (cSettings && cSettings.length > 0) setLastVerifiedSettings(cSettings);
      if (createdOk) {
        const cTotal = (res as { settingsTotal?: number; SettingsTotal?: number })?.settingsTotal ?? (res as { SettingsTotal?: number })?.SettingsTotal ?? cSettings?.length ?? 0;
        const cVerified = (res as { settingsVerified?: number; SettingsVerified?: number })?.settingsVerified ?? (res as { SettingsVerified?: number })?.SettingsVerified ?? cSettings?.filter((x) => x.verified).length ?? 0;
        const cUnsupported = (res as { settingsUnsupported?: number; SettingsUnsupported?: number })?.settingsUnsupported ?? (res as { SettingsUnsupported?: number })?.SettingsUnsupported ?? cSettings?.filter((x) => !x.supported).length ?? 0;
        const cFailed = (res as { settingsFailed?: number; SettingsFailed?: number })?.settingsFailed ?? (res as { SettingsFailed?: number })?.SettingsFailed ?? cSettings?.filter((x) => x.supported && !x.verified).length ?? 0;
        if (cTotal > 0 && (cUnsupported > 0 || cFailed > 0)) {
          toast.warning("Power Plan Created & Activated (Partial)", {
            description: `Active scheme '${createdName}' verified. ${cVerified}/${cTotal} settings confirmed${cUnsupported > 0 ? `, ${cUnsupported} unsupported` : ""}${cFailed > 0 ? `, ${cFailed} failed` : ""}.`,
          });
        } else {
          toast.success("Power Plan Created & Activated", {
            description: cTotal > 0
              ? `Enforced ${createdName} (${cVerified}/${cTotal} settings verified).`
              : `Enforced ${createdName} (${newPlanCpuMin}%-${newPlanCpuMax}% CPU state).`,
          });
        }
      } else {
        toast.error("Power plan creation failed", {
          description: createdMsg ?? "Scheme creation or activation was rejected by Windows.",
        });
      }
      await refreshPowerPlans(false);
    } catch (err) {
      toast.error("Power plan creation failed", { description: err instanceof Error ? err.message : String(err) });
    }
  };

  const pkLive = useProcessKillerLive();
  const pkStatus = pkLive.status;

  const modFeature: AiFeature = mod === "WORKLOAD OPTIMIZATION" ? "workload" : mod === "AI PROCESS KILLER" ? "processKiller" : "powerPlan";
  const featureOff = appSettings.aiFeatures[modFeature] ? null : AI_FEATURES.find((f) => f.id === modFeature)!.label;

  const engineLockReason =
    serviceDisabledReason(connected && hasNativeBackend()) ??
    (saveStatus.status === "saving" ? "Saving and verifying with the system engine…" : null) ??
    (hasNativeBackend() && configVerification !== "verified"
      ? "Waiting for the system engine to confirm settings…"
      : null);

  const handleToggleAiFeature = async (id: AiEngineControlId, next: boolean) => {
    setSavingFeature(id);
    try {
      const ok = await setAiFeature(id, next);
      if (ok && connected && hasNativeBackend()) {
        if (id === "powerPlan") void refreshPowerPlans(false);
        else if (id === "processKiller") void syncProcessKiller();
        else if (id === "workload" && aiMasterEnabled && next) void workloadActions.rescan();
      }
    } finally {
      setSavingFeature(null);
    }
  };

  const engineControls: Array<{
    id: AiEngineControlId;
    title: string;
    description: string;
    icon: ReactNode;
    view: ReturnType<typeof deriveAiEngineControlState>;
  }> = [
    {
      id: "workload",
      title: "AI Workload Optimization",
      description: "Automatically detect active workloads and apply supported workload-aware optimizations.",
      icon: <Cpu aria-hidden="true" />,
      view: deriveAiEngineControlState("workload", {
        backendConnected: connected && hasNativeBackend(),
        configVerification,
        savingFeature,
        settings: appSettings,
        workload: { scanning: wl.scanning, lastScanAt: wl.lastScanAt, scanError: wl.scanError },
        power: { autoGovernorRunning, scanning: scan.phase === "scanning" },
        processKiller: { hasLoaded: pkStatus !== null, status: pkStatus },
      }),
    },
    {
      id: "powerPlan",
      title: "AI Power Plan",
      description: "Automatically manage the appropriate Windows power plan based on workload and power policies.",
      icon: <Zap aria-hidden="true" />,
      view: deriveAiEngineControlState("powerPlan", {
        backendConnected: connected && hasNativeBackend(),
        configVerification,
        savingFeature,
        settings: appSettings,
        workload: { scanning: wl.scanning, lastScanAt: wl.lastScanAt, scanError: wl.scanError },
        power: { autoGovernorRunning, scanning: scan.phase === "scanning" },
        processKiller: { hasLoaded: pkStatus !== null, status: pkStatus },
      }),
    },
    {
      id: "processKiller",
      title: "AI Process Killer",
      description: "Monitor and safely govern eligible third-party background processes and startup services.",
      icon: <ShieldCheck aria-hidden="true" />,
      view: deriveAiEngineControlState("processKiller", {
        backendConnected: connected && hasNativeBackend(),
        configVerification,
        savingFeature,
        settings: appSettings,
        workload: { scanning: wl.scanning, lastScanAt: wl.lastScanAt, scanError: wl.scanError },
        power: { autoGovernorRunning, scanning: scan.phase === "scanning" },
        processKiller: { hasLoaded: pkStatus !== null, status: pkStatus },
      }),
    },
  ];

  const aiTone: StatusTone = !aiMasterEnabled ? "neg" : connected ? "pos" : "warn";
  const aiLabel = !aiMasterEnabled ? "PAUSED" : connected ? "READY" : "AWAITING BACKEND";
  const analysisTone: StatusTone = scan.phase === "done" ? "pos" : scan.phase === "scanning" ? "warn" : scan.phase === "error" ? "err" : "muted";
  const analysisLabel = scan.phase === "done" ? "SCANNED" : scan.phase === "scanning" ? "SCANNING" : scan.phase === "error" ? "SCAN FAILED" : "NOT SCANNED";
  return (
    <div className="eo-ai space-y-3">
      <PageHeader
        title="AI Optimization"
        badges={
          <StatusIndicator tone={aiTone} size="sm" label="Engine" live reserve="AWAITING BACKEND">
            {aiLabel}
          </StatusIndicator>
        }
        sub="Workload-aware optimization and Windows power scheme governance."
        scan={scan}
      />

      {/* AI console: 3-section top analysis bar + canonical AI engine controls directly below. */}
      <Card className="eo-ai-console">
        <div className="eo-ai-engine" aria-label="AI analysis overview" role="group">
          <div className="eo-ai-cell">
            <span className="eo-label text-muted-foreground">Analysis</span>
            <StatusIndicator tone={analysisTone} size="sm" active={scan.phase === "scanning"} reserve="SCAN FAILED">
              {analysisLabel}
            </StatusIndicator>
          </div>
          <div className="eo-ai-cell">
            <span className="eo-label text-muted-foreground">Hardware context</span>
            <span className="eo-ai-val" title={powerRecommendation?.hardware}>
              {powerRecommendation?.hardware ?? (connected ? "Not provided" : "Unavailable")}
            </span>
          </div>
          <div
            className="eo-ai-cell eo-ai-switch"
            title={
              appSettings.aiOptimizationEnabled
                ? "Deterministic rule-based governance evaluating hardware capabilities, thermal state, process protection rules, and active workload policies."
                : "Rule-based adaptive governance is paused. Individual AI engines do not execute new actions while Master AI is OFF."
            }
          >
            <span className="eo-label text-muted-foreground">Rule governance</span>
            <span className="flex items-center gap-2">
              <Toggle
                label="Rule-based Adaptive Governance"
                on={appSettings.aiOptimizationEnabled}
                disabledReason={engineLockReason}
                onChange={() => void toggleAiOptimization()}
              />
              <span className="eo-ai-val">{appSettings.aiOptimizationEnabled ? "On" : "Off"}</span>
            </span>
          </div>
        </div>

        <div className="eo-ai-engines-band" role="group" aria-label="AI engine controls">
          <div className="eo-ai-engines-head">
            <span className="eo-label text-muted-foreground">AI engine controls</span>
            <div className="flex items-center gap-2">
              {saveStatus.status === "error" && saveStatus.error && (
                <span className="text-[11px] font-medium text-destructive" role="alert">
                  {saveStatus.error}
                </span>
              )}
              {!aiMasterEnabled && (
                <span className="text-[11px] text-muted-foreground">
                  Master switch is OFF — automatic AI execution is paused
                </span>
              )}
            </div>
          </div>

          <div className="eo-ai-engines-row">
            {engineControls.map((eng) => (
              <div
                key={eng.id}
                className="eo-ai-eng-ctl"
                data-engine-id={eng.id}
                title={eng.view.detail}
              >
                <div className="eo-ai-eng-top">
                  <span className="eo-ai-eng-name">
                    {eng.icon}
                    <span>{eng.title}</span>
                  </span>
                  <Toggle
                    label={eng.title}
                    on={appSettings.aiFeatures[eng.id]}
                    disabledReason={engineLockReason}
                    onChange={(on) => void handleToggleAiFeature(eng.id, on)}
                  />
                </div>
                <p className="eo-ai-eng-desc">{eng.description}</p>
                <div className="eo-ai-eng-foot">
                  <StatusIndicator
                    size="sm"
                    tone={eng.view.tone}
                    active={eng.view.status === "Starting"}
                    reserve="Unavailable"
                  >
                    {eng.view.status}
                  </StatusIndicator>
                  {!aiMasterEnabled && appSettings.aiFeatures[eng.id] && (
                    <span className="text-[10.5px] text-muted-foreground truncate" title={eng.view.detail}>
                      Master OFF
                    </span>
                  )}
                </div>
              </div>
            ))}
          </div>
        </div>
      </Card>

      <div className="eo-ai-modbar">
        <Segmented
          label="AI module"
          options={["WORKLOAD OPTIMIZATION", "POWER PLAN OPTIMIZATION", "AI PROCESS KILLER"]}
          value={mod}
          onChange={setMod}
        />
        <Btn size="sm" variant="ghost" onClick={() => { handleRefresh(); if (mod === "AI PROCESS KILLER") void syncProcessKiller(); }}>
          Refresh
        </Btn>
      </div>

      <div
        key={mod}
        className={cn(
          "eo-swap space-y-3 transition-opacity duration-200",
          !aiMasterEnabled && "opacity-60 pointer-events-none",
        )}
      >
        {aiMasterEnabled && featureOff && (
          <p className="eo-set-note" role="note">
            {featureOff} is turned off. Enable it above or in Settings → AI Optimization to let it act automatically.
          </p>
        )}
        {mod === "WORKLOAD OPTIMIZATION" && <WorkloadOptimizationPanel />}

        {mod === "AI PROCESS KILLER" && (
          <AiProcessKillerPanel />
        )}

        {mod === "POWER PLAN OPTIMIZATION" && (
          <div className="eo-ai-power-layout">
            {!connected && (
              <Card className="col-span-full border border-warning/40 bg-warning/10 p-3">
                <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
                  <div className="flex items-center gap-2 text-warning">
                    <AlertCircle className="h-4 w-4 shrink-0" />
                    <span>
                      <strong>Provider Unavailable</strong> — Desktop power plan service is disconnected. Connect to read live Windows power schemes and governor status.
                    </span>
                  </div>
                  <Btn size="sm" variant="primary" onClick={() => void reconnectBackend().then(() => refreshPowerPlans(false))}>
                    Reconnect / Retry
                  </Btn>
                </div>
              </Card>
            )}
            <Card className="eo-ai-rec">
              <SectionTitle
                title="Power recommendation"
                badge={
                  <div className="flex flex-wrap items-center gap-1.5">
                    {lastPowerActivationMeta ? (
                      <Badge
                        tone={
                          lastPowerActivationMeta.status === "FAILED"
                            ? "danger"
                            : lastPowerActivationMeta.status === "PARTIALLY_APPLIED"
                              ? "warning"
                              : lastPowerActivationMeta.status === "ALREADY_OPTIMAL"
                                ? "cyan"
                                : "success"
                        }
                      >
                        {lastPowerActivationMeta.status === "FAILED"
                          ? "Activation Failed"
                          : lastPowerActivationMeta.status === "PARTIALLY_APPLIED"
                            ? "Partially Applied"
                            : lastPowerActivationMeta.status === "ALREADY_OPTIMAL"
                              ? "Already Optimal"
                              : "Fully Applied"}
                      </Badge>
                    ) : powerRecommendation ? (
                      <Badge tone="cyan">RECOMMENDATION</Badge>
                    ) : (
                      <Badge>NO RECOMMENDATION YET</Badge>
                    )}
                    {connected && activePowerPlan && (
                      <Badge tone="success">Scheme Active</Badge>
                    )}
                  </div>
                }
                right={
                  <>
                    <Btn size="sm" variant="primary" disabled={!!powerOffline} disabledReason={powerOffline} onClick={() => setPlanModalOpen(true)}>
                      + Create plan
                    </Btn>
                    <Btn size="sm" disabled={!!powerOffline} disabledReason={powerOffline} loading={activatingPlan === "Balanced"} onClick={() => handleActivatePowerPlan("Balanced")}>
                      Restore Balanced
                    </Btn>
                  </>
                }
              />
              <dl className="eo-ai-facts">
                {(
                  [
                    ["Recommended plan", powerRecommendation?.planName ?? (connected ? "Not provided" : "—")],
                    [
                      "Workload",
                      connected
                        ? activeWorkloads.length > 0
                          ? activeWorkloads.map((w) => w.name).join(", ")
                          : "Idle / Multitasking"
                        : "Awaiting detection",
                    ],
                    ["Active plan (readback)", activePowerPlan ?? (connected ? "Not verified" : "Provider Unavailable")],
                  ] as const
                ).map(([k, v]) => (
                  <div key={k}>
                    <dt className="eo-label text-muted-foreground">{k}</dt>
                    <dd title={v}>{v}</dd>
                  </div>
                ))}
              </dl>
              {(lastActivationError || governorLastError) && (
                <p className="mt-2 text-[11px] text-destructive" role="alert">
                  {lastActivationError || governorLastError}
                </p>
              )}
              {powerRecommendation?.reason && (
                <Details
                  inline
                  title="Why this plan"
                  hint={
                    powerRecommendation.isOptimal &&
                    activePowerPlanGuid &&
                    (!powerRecommendation.planGuid ||
                      activePowerPlanGuid.toLowerCase() === powerRecommendation.planGuid.toLowerCase())
                      ? "Current plan already optimal"
                      : undefined
                  }
                >
                  <p className="text-[12px] text-muted-foreground">{powerRecommendation.reason}</p>
                </Details>
              )}
            </Card>

            <Card className="eo-ai-plans">
              <SectionTitle
                title="Power plans"
                guide="ai.power"
                badge={
                  <Badge tone={!connected ? "warning" : autoGovernorRunning ? "cyan" : "muted"}>
                    {!connected
                      ? "Provider Unavailable"
                      : autoGovernorRunning
                        ? "Governor Running"
                        : "Governor Stopped"}
                  </Badge>
                }
                right={
                  <>
                    <Btn
                      size="sm"
                      disabled={!!powerOffline}
                      disabledReason={powerOffline}
                      loading={activatingPlan === "AI Battery Efficiency"}
                      onClick={() => handleActivatePowerPlan("AI Battery Efficiency")}
                      title="Calibrated AI power scheme for battery efficiency"
                    >
                      AI battery efficiency
                    </Btn>
                    <Btn
                      size="sm"
                      variant="primary"
                      disabled={!!powerOffline}
                      disabledReason={powerOffline}
                      loading={activatingPlan === "AI Max Performance"}
                      onClick={() => handleActivatePowerPlan("AI Max Performance")}
                      title="Calibrated AI power scheme for maximum performance"
                    >
                      AI max performance
                    </Btn>
                  </>
                }
              />
              <div className="eo-ai-plan-list">
                {powerPlans.length === 0 ? (
                  <EmptyState
                    title={connected ? "No power schemes found" : "Provider Unavailable"}
                    sub={
                      connected
                        ? "No Windows power schemes returned yet. Click Refresh or Rescan."
                        : "Connect the native service to inspect and govern real Windows power schemes."
                    }
                  />
                ) : powerPlans.map((p) => {
                  const isActive = isPlanActive(p);
                  const isActivating = activatingPlan === p.guid || activatingPlan === p.name;
                  const isRecommended =
                    (powerRecommendation?.planName && p.name.toLowerCase().includes(powerRecommendation.planName.toLowerCase())) ||
                    (powerRecommendation?.planGuid && p.guid.toLowerCase() === powerRecommendation.planGuid.toLowerCase());
                  return (
                    <div key={p.guid || p.name} className="eo-ai-plan" data-active={isActive ? "true" : undefined}>
                      <div className="min-w-0 flex-1">
                        <div className="flex min-w-0 items-center gap-2">
                          <span className="truncate font-semibold">{p.name}</span>
                          <Badge
                            tone={
                              p.type === "AI_CUSTOM"
                                ? "cyan"
                                : p.type === "WINDOWS_ULTIMATE"
                                  ? "primary"
                                  : p.type === "CUSTOM_USER"
                                    ? "warning"
                                    : "muted"
                            }
                          >
                            {p.type.replace("_", " ")}
                          </Badge>
                          {isRecommended && <Badge tone="cyan">RECOMMENDED</Badge>}
                        </div>
                        <p className="eo-ai-plan-desc" title={p.description}>{p.description}</p>
                      </div>
                      {isActive ? (
                        <StatusIndicator tone="pos" size="sm">
                          Scheme Active
                        </StatusIndicator>
                      ) : (
                        <Btn size="sm" variant="ghost" disabled={!!powerOffline} disabledReason={powerOffline} loading={isActivating} onClick={() => handleActivatePowerPlan(p.guid || p.name)}>
                          Activate
                        </Btn>
                      )}
                    </div>
                  );
                })}
              </div>
              {lastVerifiedSettings && lastVerifiedSettings.length > 0 && (
                <Details
                  inline
                  title="Setting verification"
                  hint={`${lastPowerActivationMeta?.verified ?? lastVerifiedSettings.filter((x) => x.verified).length} / ${lastPowerActivationMeta?.total ?? lastVerifiedSettings.length} confirmed · ${lastPowerActivationMeta?.unsupported ?? lastVerifiedSettings.filter((x) => !x.supported).length} unsupported · ${lastPowerActivationMeta?.failed ?? lastVerifiedSettings.filter((x) => x.supported && !x.verified).length} failed`}
                >
                  <div className="space-y-2">
                    <div className="flex flex-wrap items-center gap-1.5 text-[10px]">
                      <Badge
                        tone={
                          lastPowerActivationMeta?.status === "PARTIALLY_APPLIED"
                            ? "warning"
                            : lastPowerActivationMeta?.status === "FAILED"
                              ? "danger"
                              : lastPowerActivationMeta?.status === "ALREADY_OPTIMAL"
                                ? "cyan"
                                : "success"
                        }
                      >
                        {lastPowerActivationMeta?.status === "PARTIALLY_APPLIED"
                          ? "Partially Applied"
                          : lastPowerActivationMeta?.status === "ALREADY_OPTIMAL"
                            ? "Already Optimal"
                            : lastPowerActivationMeta?.status === "FAILED"
                              ? "Activation Failed"
                              : "Fully Applied"}
                      </Badge>
                      <span className="text-muted-foreground">
                        {lastVerifiedSettings.filter((x) => x.verified).length} verified,{" "}
                        {lastVerifiedSettings.filter((x) => !x.supported).length} unsupported by firmware,{" "}
                        {lastVerifiedSettings.filter((x) => x.supported && !x.verified).length} failed readback
                      </span>
                    </div>
                    <div className="flex flex-wrap gap-1.5">
                      {lastVerifiedSettings.map((x) => (
                        <Badge key={x.name} tone={!x.supported ? "warning" : x.verified ? "success" : "danger"} className="text-[9.5px]">
                          {x.name}: {!x.supported ? "UNSUPPORTED" : x.verified ? "VERIFIED" : "FAILED"}
                        </Badge>
                      ))}
                    </div>
                  </div>
                </Details>
              )}
            </Card>
          </div>
        )}
      </div>

      {/* Modal: Create Power Plan */}
      <Modal
        open={planModalOpen}
        onClose={() => setPlanModalOpen(false)}
        title="Create new custom Windows power plan"
        footer={
          <>
            <Btn variant="ghost" onClick={() => setPlanModalOpen(false)}>
              Cancel
            </Btn>
            <Btn variant="primary" onClick={handleCreatePowerPlan}>
              Create & verify plan
            </Btn>
          </>
        }
      >
        <div className="space-y-3">
          <Cols cols="1fr 1fr">
            <div>
              <Label className="mb-1">PLAN NAME</Label>
              <input
                className="h-9 w-full rounded-lg border border-border bg-window px-3 text-sm focus:outline-none focus:border-cyan"
                value={newPlanName}
                onChange={(e) => setNewPlanName(e.target.value)}
                placeholder="e.g. EO Custom Gaming Plan"
              />
            </div>
            <div>
              <Label className="mb-1">DUPLICATE REAL BASE SCHEME</Label>
              <PremiumSelect
                label="Duplicate real base scheme"
                value={newPlanBaseScheme}
                onChange={setNewPlanBaseScheme}
                options={["High performance", "Balanced", "Ultimate Performance"]}
              />
            </div>
          </Cols>

          <Cols cols="1fr 1fr">
            <div>
              <div className="flex items-center justify-between mb-1">
                <Label>MIN PROCESSOR STATE</Label>
                <span className="font-mono text-xs text-cyan">{newPlanCpuMin}%</span>
              </div>
              <RangeSlider
                id="eo-new-plan-min"
                label="Minimum processor state"
                value={newPlanCpuMin}
                onChange={setNewPlanCpuMin}
                min={5}
                max={100}
                step={5}
                valueText={`${newPlanCpuMin}%`}
              />
            </div>
            <div>
              <div className="flex items-center justify-between mb-1">
                <Label>MAX PROCESSOR STATE</Label>
                <span className="font-mono text-xs text-cyan">{newPlanCpuMax}%</span>
              </div>
              <RangeSlider
                id="eo-new-plan-max"
                label="Maximum processor state"
                value={newPlanCpuMax}
                onChange={setNewPlanCpuMax}
                min={50}
                max={100}
                step={5}
                valueText={`${newPlanCpuMax}%`}
              />
            </div>
          </Cols>

          <div>
            <Label className="mb-1">SYSTEM COOLING POLICY</Label>
            <PremiumSelect
              label="System Cooling Policy"
              value={newPlanCooling}
              onChange={(v) => setNewPlanCooling(v as "Active" | "Passive")}
              options={["Active", "Passive"]}
            />
            <p className="text-[11px] text-muted-foreground mt-1">
              Active cooling increases fan speed before slowing the processor. Supported natively
              via Windows powercfg.
            </p>
          </div>
        </div>
      </Modal>
    </div>
  );
}

/* ───────── BACKUP & RESTORE ───────── */
interface LiveTxItem {
  id: string;
  name: string;
  cat: string;
  module: string;
  at: string;
  restorable: boolean;
  statusText: string;
  beforeState: string;
  afterState: string;
  targetKey: string;
  rollbackMethod: string;
  isV4Snapshot?: boolean;
  v4BatchId?: string;
}

interface ProfileContainerItem {
  profileName: string;
  displayName: string;
  totalTransactions: number;
  restorableTransactions: number;
  lastBackupTime: string | null;
}

const TX_FILTERS = [
  "ALL",
  "REGISTRY",
  "POWER",
  "INPUT",
  "NETWORK",
  "STORAGE",
  "MEMORY",
  "SERVICES",
  "REPAIR",
  "✓ RESTORABLE",
  "NON-REVERSIBLE",
];

export type BackupPageState =
  | "INITIAL_LOADING"
  | "LOADING_METADATA"
  | "LOADING_MORE"
  | "READY"
  | "EMPTY"
  | "PARTIAL_RESULTS"
  | "ACCESS_DENIED"
  | "CORRUPTED_METADATA"
  | "BACKEND_UNAVAILABLE"
  | "FAILED"
  | "CANCELLED";

function formatBytes(bytes: number): string {
  if (!bytes || bytes <= 0) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB"];
  const i = Math.floor(Math.log(bytes) / Math.log(1024));
  return `${(bytes / Math.pow(1024, i)).toFixed(1)} ${units[i]}`;
}

/** Toast for a backup deletion reply: partial failures are warnings, counts only when reported. */
function notifyDeleteOutcome(out: HostOutcome, freedBytes: number, title: string) {
  const parts = [
    out.skipped ? `${out.skipped} protected/skipped` : "",
    out.failed ? `${out.failed} failed` : "",
    freedBytes > 0 ? `Freed ${formatBytes(freedBytes)}` : "",
    out.message ?? "",
    "Windows System Restore points untouched.",
  ].filter(Boolean);
  const description = parts.join(" · ");
  if (out.tone === "warning") toast.warning(`${title} — some could not be deleted`, { description });
  else toast.success(title, { description });
}

export function BackupRestorePage() {
  const connected = useIsBackendConnected();
  const [pageState, setPageState] = useState<BackupPageState>("INITIAL_LOADING");
  const [query, setQuery] = useState("");
  const [f, setF] = useState("ALL");
  const [displayLimit, setDisplayLimit] = useState(40);
  const [d, setD] = useState<LiveTxItem | null>(null);
  const [restore, setRestore] = useState(false);
  const [restoreTarget, setRestoreTarget] = useState<LiveTxItem | null>(null);
  const [restoreProfileTarget, setRestoreProfileTarget] = useState<ProfileContainerItem | null>(null);
  const [createRp, setCreateRp] = useState(false);
  const [transactions, setTransactions] = useState<LiveTxItem[]>([]);
  const [profileContainers, setProfileContainers] = useState<ProfileContainerItem[]>([]);
  const [statsView, setStatsView] = useState<{
    totalBackups: number | null;
    profiles: number | null;
    optimizations: number | null;
    registryValues: number | null;
    restorable: number | null;
    nonReversible: number | null;
  }>({
    totalBackups: null,
    profiles: null,
    optimizations: null,
    registryValues: null,
    restorable: null,
    nonReversible: null,
  });
  const [rpCount, setRpCount] = useState<number | null>(null);
  const [latestRp, setLatestRp] = useState<{ name: string; at: string } | null>(null);
  const [protectionOn, setProtectionOn] = useState<boolean | null>(null);
  const [protDrive, setProtDrive] = useState<string>(SYSTEM_DRIVE.label);
  const [, setProtDetail] = useState<string | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  // Multi-selection state
  const [selectionMode, setSelectionMode] = useState(false);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());

  // Deletion modals & progress state
  const [confirmDeleteSelected, setConfirmDeleteSelected] = useState(false);
  const [confirmDeleteAll, setConfirmDeleteAll] = useState(false);
  const [isDeleting, setIsDeleting] = useState(false);
  const [deleteProgress, setDeleteProgress] = useState<{
    stage: string;
    percent?: number;
  } | null>(null);

  const rpState = useRestoreState();
  const activeReqId = useRef(0);

  useEffect(() => {
    return () => {
      activeReqId.current = 0;
    };
  }, []);

  useEffect(() => {
    setDisplayLimit(40);
  }, [query, f]);

  const loadBackups = async (notify = false) => {
    if (!hasNativeBackend()) {
      setPageState("BACKEND_UNAVAILABLE");
      return;
    }
    const currentReqId = ++activeReqId.current;
    setBusy(true);
    setLoadError(null);
    setPageState((cur) => (cur === "READY" || cur === "EMPTY" || cur === "PARTIAL_RESULTS" ? "LOADING_METADATA" : "INITIAL_LOADING"));

    const tStart = performance.now();

    // Query Windows System Restore points asynchronously without blocking backup manifest enumeration
    void sendHostRequest<Array<Record<string, unknown>>>("restorepoint:list", undefined, 8000)
      .then((rpRes) => {
        if (activeReqId.current !== currentReqId) return;
        if (Array.isArray(rpRes)) {
          setRpCount(rpRes.length);
          const first = rpRes[0];
          if (first && typeof first === "object") {
            setLatestRp({
              name: String(first["description"] ?? first["Description"] ?? "Restore Point"),
              at: String(first["creationTime"] ?? first["CreationTime"] ?? ""),
            });
          } else {
            setLatestRp(null);
          }
        }
      })
      .catch(() => {
        /* non-fatal: System Restore query timed out or disabled */
      });

    void sendHostRequest<Record<string, unknown>>("restorepoint:status", undefined, 6000)
      .then((statusRes) => {
        if (activeReqId.current !== currentReqId) return;
        if (statusRes) {
          const enabled = statusRes["isEnabled"] ?? statusRes["protectionEnabled"] ?? statusRes["enabled"];
          if (typeof enabled === "boolean") setProtectionOn(enabled);
          const drv = statusRes["drive"] ?? statusRes["SystemDrive"];
          if (typeof drv === "string" && drv.trim()) setProtDrive(drv.trim());
          const rsn = statusRes["reason"] ?? statusRes["StatusReason"];
          if (typeof rsn === "string" && rsn.trim()) setProtDetail(rsn.trim());
        }
      })
      .catch(() => {
        /* non-fatal: protection status query timed out */
      });

    try {
      const bkRes = await sendHostRequest<Record<string, unknown>>("backup:list", undefined, 15000);
      if (activeReqId.current !== currentReqId) return;
      const tIpc = performance.now();

      const rawTx = (
        Array.isArray(bkRes?.["transactions"])
          ? (bkRes["transactions"] as Array<Record<string, unknown>>)
          : []
      ).filter((t) => {
        const op = String(t["operationType"] ?? t["OperationType"] ?? "").toLowerCase();
        const rb = String(t["rollbackMethod"] ?? t["RollbackMethod"] ?? "").toLowerCase();
        return op !== "systemrestorepoint" && rb !== "systemrestorepoint";
      });
      const rawV4 = Array.isArray(bkRes?.["v4Backups"])
        ? (bkRes["v4Backups"] as Array<Record<string, unknown>>)
        : [];
      const rawV4Tx = Array.isArray(bkRes?.["v4Transactions"])
        ? (bkRes["v4Transactions"] as Array<Record<string, unknown>>)
        : [];

      const mapped: LiveTxItem[] = rawTx.map((t, i) => {
        const canRb = Boolean(t["canRollback"] ?? t["CanRollback"]);
        const rbStatus = String(t["rollbackStatus"] ?? t["RollbackStatus"] ?? (canRb ? "AVAILABLE" : "NOT_SUPPORTED")).toUpperCase();
        return {
          id: String(t["transactionId"] ?? t["TransactionId"] ?? `tx-${i}`),
          name: String(t["optimizationName"] ?? t["OptimizationName"] ?? "Optimization"),
          cat: String(t["category"] ?? t["Category"] ?? "REGISTRY").toUpperCase(),
          module: String(t["profileName"] ?? t["ProfileName"] ?? "Manual"),
          at: String(t["displayTimestamp"] ?? t["DisplayTimestamp"] ?? t["timestamp"] ?? ""),
          restorable: canRb && rbStatus !== "RESTORED" && rbStatus !== "NOT_SUPPORTED",
          statusText: rbStatus,
          beforeState: String(t["beforeState"] ?? t["BeforeState"] ?? "Captured value"),
          afterState: String(t["afterState"] ?? t["AfterState"] ?? "Applied value"),
          targetKey: String(t["targetKey"] ?? t["TargetKey"] ?? ""),
          rollbackMethod: String(t["rollbackMethod"] ?? t["RollbackMethod"] ?? "Snapshot restore"),
        };
      });

      for (const v4 of rawV4) {
        const snapId = String(v4["id"] ?? v4["Id"] ?? "");
        if (!snapId) continue;
        const targetName = String(v4["target"] ?? v4["Target"] ?? v4["component"] ?? v4["Component"] ?? `V4 Snapshot ${snapId}`);
        const comp = String(v4["component"] ?? v4["Component"] ?? "V4 Emulator");
        const createdRaw = String(v4["createdUtc"] ?? v4["CreatedUtc"] ?? "");
        const atStr = createdRaw ? new Date(createdRaw).toLocaleString() : "";
        mapped.push({
          id: snapId,
          name: targetName,
          cat: "SNAPSHOT",
          module: comp,
          at: atStr,
          restorable: true,
          statusText: "AVAILABLE",
          beforeState: "Pre-optimization file/config state",
          afterState: "Modified",
          targetKey: String(v4["sourcePath"] ?? v4["SourcePath"] ?? "V4 Snapshot Container"),
          rollbackMethod: "BackupStore File Snapshot",
          isV4Snapshot: true,
        });
      }

      let v4RegCount = 0;
      let v4RestorableTxCount = 0;
      let v4NonRevTxCount = 0;
      for (const vtx of rawV4Tx) {
        const txId = String(vtx["transactionId"] ?? vtx["TransactionId"] ?? "");
        const batchId = String(vtx["batchId"] ?? vtx["BatchId"] ?? "");
        const restored = Boolean(vtx["restored"] ?? vtx["Restored"]);
        if (!txId) continue;
        const cat = String(vtx["targetType"] ?? vtx["TargetType"] ?? "REGISTRY").toUpperCase();
        const isRestorable = !restored && Boolean(batchId);
        if (cat === "REGISTRY") v4RegCount++;
        if (isRestorable) v4RestorableTxCount++;
        else v4NonRevTxCount++;
        mapped.push({
          id: `v4tx-${txId}`,
          name: String(vtx["targetIdentifier"] ?? vtx["TargetIdentifier"] ?? "V4 Transaction"),
          cat,
          module: batchId ? `V4 Batch (${batchId})` : "V4 Engine",
          at: vtx["timestamp"] ? new Date(String(vtx["timestamp"])).toLocaleString() : "",
          restorable: isRestorable,
          statusText: restored ? "RESTORED" : "AVAILABLE",
          beforeState: String(vtx["previousState"] ?? vtx["PreviousState"] ?? "Previous state"),
          afterState: String(vtx["newState"] ?? vtx["NewState"] ?? "New state"),
          targetKey: String(vtx["targetIdentifier"] ?? vtx["TargetIdentifier"] ?? ""),
          rollbackMethod: "V4 Transaction Log",
          isV4Snapshot: Boolean(batchId),
          ...(batchId ? { v4BatchId: batchId } : {}),
        });
      }

      const tMap = performance.now();
      console.debug(`[BackupAudit] Backups ready in ${(tMap - tStart).toFixed(1)}ms (IPC: ${(tIpc - tStart).toFixed(1)}ms, Map: ${(tMap - tIpc).toFixed(1)}ms) - total items: ${mapped.length}`);

      setTransactions(mapped);

      const rawGroups = Array.isArray(bkRes?.["profileGroups"])
        ? (bkRes["profileGroups"] as Array<Record<string, unknown>>)
        : [];
      const activeContainers: ProfileContainerItem[] = rawGroups
        .map((g) => ({
          profileName: String(g["profileName"] ?? g["ProfileName"] ?? ""),
          displayName: String(g["displayName"] ?? g["DisplayName"] ?? g["profileName"] ?? "Profile"),
          totalTransactions: Number(g["totalTransactions"] ?? g["TotalTransactions"] ?? 0),
          restorableTransactions: Number(g["restorableTransactions"] ?? g["RestorableTransactions"] ?? 0),
          lastBackupTime: g["lastBackupTime"]
            ? new Date(String(g["lastBackupTime"])).toLocaleString()
            : g["LastBackupTime"]
              ? new Date(String(g["LastBackupTime"])).toLocaleString()
              : null,
        }))
        .filter((g) => g.totalTransactions > 0);
      setProfileContainers(activeContainers);

      const stats = (bkRes?.["stats"] ?? {}) as Record<string, unknown>;
      const numOr = (k1: string, k2: string, fb: number) => {
        const v = stats[k1] ?? stats[k2];
        return typeof v === "number" && Number.isFinite(v) ? v : fb;
      };
      const baseTotal = numOr("totalBackups", "TotalBackups", rawTx.length);
      const baseRestorable = numOr("restorableCount", "RestorableCount", mapped.filter((t) => !t.isV4Snapshot && t.restorable).length);
      const baseNonRev = numOr("nonReversibleCount", "NonReversibleCount", mapped.filter((t) => !t.isV4Snapshot && !t.restorable).length);
      const baseOptimizations = numOr("optimizationBackups", "OptimizationBackups", rawTx.length);
      const baseRegistry = numOr("registryBackups", "RegistryBackups", 0);

      setStatsView({
        totalBackups: baseTotal + rawV4.length + rawV4Tx.length,
        profiles: activeContainers.length > 0 ? activeContainers.length : numOr("profileBackups", "ProfileBackups", 0),
        optimizations: baseOptimizations + rawV4Tx.length,
        registryValues: baseRegistry + v4RegCount,
        restorable: baseRestorable + rawV4.length + v4RestorableTxCount,
        nonReversible: baseNonRev + v4NonRevTxCount,
      });

      if (mapped.length === 0) {
        setPageState("EMPTY");
      } else {
        setPageState("READY");
      }

      if (notify) toast.success("Backups refreshed");
    } catch (err) {
      if (activeReqId.current !== currentReqId) return;
      const msg = err instanceof Error ? err.message : String(err);
      setLoadError(msg);
      const lower = msg.toLowerCase();
      if (lower.includes("access") || lower.includes("denied") || lower.includes("unauthorized")) {
        setPageState("ACCESS_DENIED");
      } else if (lower.includes("corrupt") || lower.includes("json") || lower.includes("deserial")) {
        setPageState("CORRUPTED_METADATA");
      } else if (
        lower.includes("disconnect") ||
        lower.includes("pipe") ||
        lower.includes("refused") ||
        lower.includes("unavailable") ||
        lower.includes("not connected")
      ) {
        setPageState("BACKEND_UNAVAILABLE");
      } else {
        setPageState("FAILED");
      }
      if (notify) toast.error("Failed to load backups", { description: msg });
    } finally {
      if (activeReqId.current === currentReqId) {
        setBusy(false);
      }
    }
  };

  const openTransactionDetails = (t: LiveTxItem) => {
    setD(t);
    if (!hasNativeBackend() || t.v4BatchId) return;
    const payload = t.isV4Snapshot ? { backupId: t.id } : { transactionId: t.id };
    void sendHostRequest<{ valid?: boolean; Valid?: boolean; reason?: string; Reason?: string }>(
      "backup:validate",
      payload,
      15000,
    )
      .then((res) => {
        const isValid = res?.valid === true || res?.Valid === true;
        const reason = String(res?.reason ?? res?.Reason ?? "").trim();
        if (!isValid) {
          const failLabel = reason ? `INTEGRITY FAILED: ${reason}` : "INTEGRITY FAILED";
          setD((cur) => (cur && cur.id === t.id ? { ...cur, restorable: false, statusText: failLabel } : cur));
          setTransactions((prev) =>
            prev.map((row) => (row.id === t.id ? { ...row, restorable: false, statusText: failLabel } : row)),
          );
        }
      })
      .catch(() => {
        /* preserve loaded state if validation RPC is transient */
      });
  };

  const scan = usePageScan("backup-restore", () => loadBackups(false));

  const executeRestore = async () => {
    setRestore(false);
    setBusy(true);
    try {
      if (restoreProfileTarget) {
        const res = (await sendHostRequest(
          "backup:restore-profile",
          { profileName: restoreProfileTarget.profileName },
          90000,
        )) as { success?: boolean; Success?: boolean; message?: string; Message?: string };
        if (res?.success === false || res?.Success === false) {
          throw new Error(res.message ?? res.Message ?? "Profile restore failed.");
        }
        toast.success("Profile container restored", {
          description: `${restoreProfileTarget.displayName} (${res?.message ?? res?.Message ?? "completed"})`,
        });
      } else if (restoreTarget) {
        if (!restoreTarget.v4BatchId) {
          const valPayload = restoreTarget.isV4Snapshot
            ? { backupId: restoreTarget.id }
            : { transactionId: restoreTarget.id };
          const valRes = (await sendHostRequest("backup:validate", valPayload, 20000)) as {
            valid?: boolean;
            Valid?: boolean;
            reason?: string;
            Reason?: string;
          };
          if (valRes?.valid !== true && valRes?.Valid !== true) {
            throw new Error(
              valRes?.reason ?? valRes?.Reason ?? "Pre-restore backup integrity validation failed.",
            );
          }
        }
        if (restoreTarget.isV4Snapshot) {
          const payload = restoreTarget.v4BatchId
            ? { batchId: restoreTarget.v4BatchId }
            : { backupId: restoreTarget.id };
          const snapRes = (await sendHostRequest("backup:restore-snapshot", payload, 60000)) as {
            success?: boolean;
            Success?: boolean;
            message?: string;
            Message?: string;
          };
          if (snapRes?.success === false || snapRes?.Success === false) {
            throw new Error(snapRes.message ?? snapRes.Message ?? "Snapshot restore failed.");
          }
        } else {
          const res = (await sendHostRequest(
            "backup:restore-transaction",
            { transactionId: restoreTarget.id },
            60000,
          )) as { success?: boolean; Success?: boolean; message?: string; Message?: string };
          if (res?.success === false || res?.Success === false) {
            throw new Error(res.message ?? res.Message ?? "Transaction restore failed.");
          }
        }
        toast.success("Backup restored", { description: restoreTarget.name });
      } else {
        const res = (await sendHostRequest("backup:restore-full", undefined, 120000)) as {
          success?: boolean;
          Success?: boolean;
          message?: string;
          Message?: string;
        };
        if (res?.success === false || res?.Success === false) {
          throw new Error(res.message ?? res.Message ?? "Full system restore failed.");
        }
        toast.success("System rollback completed", {
          description: res?.message ?? res?.Message ?? "All restorable transactions reverted.",
        });
      }
      await loadBackups(false);
    } catch (err) {
      toast.error("Backup restore failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setRestoreTarget(null);
      setRestoreProfileTarget(null);
      setBusy(false);
    }
  };

  const toggleSelect = (id: string, e?: React.MouseEvent) => {
    if (e) e.stopPropagation();
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };

  const vis = useMemo(() => {
    const q = query.trim().toLowerCase();
    return transactions.filter(
      (t) =>
        (!q ||
          t.name.toLowerCase().includes(q) ||
          t.module.toLowerCase().includes(q) ||
          t.targetKey.toLowerCase().includes(q)) &&
        (f === "ALL" ||
          t.cat === f ||
          (f === "✓ RESTORABLE" && t.restorable) ||
          (f === "NON-REVERSIBLE" && !t.restorable)),
    );
  }, [transactions, query, f]);

  const handleSelectAllVisible = () => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      vis.forEach((t) => next.add(t.id));
      return next;
    });
  };

  const handleSelectAll = () => {
    setSelectedIds(new Set(transactions.map((t) => t.id)));
  };

  const handleDeselectAll = () => {
    setSelectedIds(new Set());
  };

  const isAllVisibleSelected = vis.length > 0 && vis.every((t) => selectedIds.has(t.id));
  const isSomeVisibleSelected = !isAllVisibleSelected && vis.some((t) => selectedIds.has(t.id));

  const selectedTransactions = useMemo(() => {
    return transactions.filter((t) => selectedIds.has(t.id));
  }, [transactions, selectedIds]);

  const selectedCategoryCounts = useMemo(() => {
    const counts: Record<string, number> = {};
    for (const t of selectedTransactions) {
      counts[t.cat] = (counts[t.cat] || 0) + 1;
    }
    return counts;
  }, [selectedTransactions]);

  const selectedRestorableCount = useMemo(() => {
    return selectedTransactions.filter((t) => t.restorable).length;
  }, [selectedTransactions]);

  const executeDeleteSelected = async () => {
    if (selectedIds.size === 0) return;
    setIsDeleting(true);
    setDeleteProgress({ stage: `Deleting ${selectedIds.size} selected backup(s)...`, percent: 20 });
    try {
      const idsToDelete = Array.from(selectedIds);
      setDeleteProgress({ stage: "Communicating with backend storage..." });
      const res = (await sendHostRequest("backup:delete-bulk", { ids: idsToDelete }, 60000)) as {
        success?: boolean;
        deleted?: boolean;
        deletedCount?: number;
        skippedCount?: number;
        failedCount?: number;
        freedBytes?: number;
        message?: string;
      };
      const out = readHostOutcome(res);
      if (out.tone === "error") throw new Error(out.message ?? "The desktop service reported the deletion failed.");
      setDeleteProgress({ stage: "Reconciling manifests and updating dashboard..." });

      notifyDeleteOutcome(out, res?.freedBytes ?? 0, out.done !== undefined ? `Deleted ${out.done} backup(s)` : "Selected backups deleted");

      setSelectedIds(new Set());
      setConfirmDeleteSelected(false);
      setSelectionMode(false);
      await loadBackups(false);
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      toast.error("Failed to delete selected backups", { description: msg });
    } finally {
      setIsDeleting(false);
      setDeleteProgress(null);
    }
  };

  const executeDeleteAll = async () => {
    setIsDeleting(true);
    setDeleteProgress({ stage: "Purging all application backups..." });
    try {
      setDeleteProgress({ stage: "Removing transaction records and snapshots..." });
      const res = (await sendHostRequest("backup:delete-all", { confirmation: true, deleteAll: true }, 90000)) as {
        success?: boolean;
        deleted?: boolean;
        deletedCount?: number;
        skippedCount?: number;
        failedCount?: number;
        freedBytes?: number;
        message?: string;
      };
      const out = readHostOutcome(res);
      if (out.tone === "error") throw new Error(out.message ?? "The desktop service reported the deletion failed.");
      setDeleteProgress({ stage: "Refreshing backup inventory..." });

      notifyDeleteOutcome(
        out,
        res?.freedBytes ?? 0,
        out.done !== undefined ? `Application backups deleted (${out.done} removed)` : "Application backups deleted",
      );

      setSelectedIds(new Set());
      setConfirmDeleteAll(false);
      setSelectionMode(false);
      await loadBackups(false);
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      toast.error("Failed to purge application backups", { description: msg });
    } finally {
      setIsDeleting(false);
      setDeleteProgress(null);
    }
  };

  const displayedRows = useMemo(() => vis.slice(0, displayLimit), [vis, displayLimit]);
  const protTone: StatusTone = loadError
    ? "neg"
    : !connected
      ? "warn"
      : protectionOn === false
        ? "warn"
        : "pos";
  const protLabel = !connected
    ? "NOT CONNECTED"
    : loadError
      ? "ERROR"
      : protectionOn === true
        ? "PROTECTION ON"
        : protectionOn === false
          ? "PROTECTION OFF"
          : "CHECKING…";
  const effectiveRp = latestRp ?? rpState.last;
  const filtered = query.trim() !== "" || f !== "ALL";

  return (
    <div className="eo-bk space-y-3">
      <PageHeader
        className="eo-bk-header"
        title="Backup & Restore"
        sub="Manage backups and restore previous system states."
        actions={
          <div className="eo-bk-actions">
            <span className="eo-bk-action-group">
            <Btn size="sm" loading={busy} onClick={() => void loadBackups(true)}>
              <RotateCcw aria-hidden="true" className="h-3.5 w-3.5" />
              Refresh
            </Btn>
            <Btn size="sm" onClick={() => setCreateRp(true)}>
              <ShieldCheck aria-hidden="true" className="h-3.5 w-3.5" />
              Create restore point
            </Btn>
            </span>
            <span className="eo-bk-action-group">
            <Btn
              size="sm"
              variant={selectionMode ? "primary" : "ghost"}
              disabled={transactions.length === 0 || busy}
              disabledReason={busy ? "Wait for the current backup operation to finish" : "No backups to select"}
              onClick={() => {
                setSelectionMode((prev) => !prev);
                if (selectionMode) setSelectedIds(new Set());
              }}
            >
              <CheckSquare aria-hidden="true" className="h-3.5 w-3.5" />
              {selectionMode ? "Exit selection" : "Select"}
            </Btn>
            <Btn
              size="sm"
              disabled={!transactions.some((t) => t.restorable) || busy}
              disabledReason={busy ? "Wait for the current backup operation to finish" : "No restorable backups reported by the desktop service"}
              onClick={() => {
                setRestoreTarget(null);
                setRestoreProfileTarget(null);
                setRestore(true);
              }}
            >
              Restore entire system
            </Btn>
            </span>
            <span className="eo-bk-action-group eo-bk-action-danger">
            <Btn
              size="sm"
              variant="danger"
              disabled={transactions.length === 0 || busy}
              disabledReason={busy ? "Wait for the current backup operation to finish" : "No backups to delete"}
              onClick={() => setConfirmDeleteAll(true)}
            >
              <Trash2 aria-hidden="true" className="h-3.5 w-3.5" />
              Delete backups
            </Btn>
            </span>
          </div>
        }
      />
      <StatTiles
        items={[
          { label: "TOTAL BACKUPS", value: statsView.totalBackups ?? "—" },
          { label: "RESTORABLE", value: statsView.restorable ?? "—" },
          { label: "SYSTEM RESTORE POINTS", value: rpCount ?? "—", tone: "cyan" },
        ]}
      />
      <div className="eo-bk-top">
        <Card className="eo-bk-protect">
          <SectionTitle
            title="SYSTEM PROTECTION"
            guide="backup.restore-point"
          />
          <dl className="eo-bk-facts">
            <div>
              <dt>Status</dt>
              <dd>
                <StatusIndicator tone={protTone} size="sm" live>
                  {protLabel}
                </StatusIndicator>
              </dd>
            </div>
            <div>
              <dt>Drive</dt>
              <dd title={protDrive}>{protDrive}</dd>
            </div>
            <div>
              <dt>Last restore point</dt>
              <dd title={effectiveRp ? `${effectiveRp.name} · ${effectiveRp.at}` : undefined}>
                {effectiveRp
                  ? `“${effectiveRp.name}” · ${effectiveRp.at}`
                  : "None created"}
              </dd>
            </div>
          </dl>
          {loadError && <p className="eo-bk-desc text-destructive">Backend query error: {loadError}</p>}
        </Card>
        <Card className="eo-bk-profiles">
          <SectionTitle
            title="PROFILE CONTAINERS"
          />
          {profileContainers.length > 0 ? (
            <ul className="eo-bk-prof-list">
              {profileContainers.map((p) => (
                <li key={p.profileName} className="eo-bk-prof-row">
                  <div className="min-w-0">
                    <div className="eo-bk-prof-name">{p.displayName}</div>
                    <div className="eo-bk-prof-meta">
                      {p.restorableTransactions}/{p.totalTransactions} restorable
                      {p.lastBackupTime ? ` · ${p.lastBackupTime}` : ""}
                    </div>
                  </div>
                  <Btn
                    size="sm"
                    disabled={busy || p.restorableTransactions === 0}
                    onClick={() => {
                      setRestoreTarget(null);
                      setRestoreProfileTarget(p);
                      setRestore(true);
                    }}
                  >
                    Restore
                  </Btn>
                </li>
              ))}
            </ul>
          ) : (
            <div className="eo-bk-empty">
              No profile backups yet.
            </div>
          )}
        </Card>
      </div>
      <Card className="eo-bk-history">
        <SectionTitle
          title="TRANSACTION HISTORY"
          sub={
            loadError
              ? "Failed to load transaction history from backend"
              : filtered
                ? `${vis.length} of ${transactions.length} transactions`
                : `${transactions.length} transactions`
          }
        />
        <div className="eo-bk-toolbar">
          <SearchBox placeholder="Search transactions…" value={query} onChange={setQuery} />
          <PremiumSelect
            size="sm"
            className="eo-bk-filter"
            label="Transaction filter"
            value={f}
            onChange={setF}
            options={TX_FILTERS}
          />
          <Btn
            size="sm"
            disabled={!filtered}
            disabledReason="No filters applied"
            onClick={() => {
              setF("ALL");
              setQuery("");
            }}
          >
            Reset filters
          </Btn>
        </div>
        {selectionMode && (
          <div className="eo-bk-selbar">
            <div className="eo-bk-selbar-info">
              <Badge tone="cyan">SELECTION MODE</Badge>
              <span className="text-foreground">
                {selectedIds.size} of {transactions.length} selected
              </span>
              {vis.length !== transactions.length && (
                <span className="text-muted-foreground text-[11px]">
                  ({vis.length} visible in filter)
                </span>
              )}
            </div>
            <div className="eo-bk-selbar-actions">
              <Btn
                size="sm"
                variant="ghost"
                onClick={handleSelectAllVisible}
                disabled={vis.length === 0}
              >
                Select visible ({vis.length})
              </Btn>
              <Btn
                size="sm"
                variant="ghost"
                onClick={handleSelectAll}
                disabled={transactions.length === 0}
              >
                Select all ({transactions.length})
              </Btn>
              <Btn
                size="sm"
                variant="ghost"
                onClick={handleDeselectAll}
                disabled={selectedIds.size === 0}
              >
                Deselect all
              </Btn>
              <Btn
                size="sm"
                variant="danger"
                disabled={selectedIds.size === 0 || isDeleting || busy}
                onClick={() => setConfirmDeleteSelected(true)}
              >
                <Trash2 className="h-3.5 w-3.5" />
                Delete selected ({selectedIds.size})
              </Btn>
              <Btn
                size="sm"
                variant="ghost"
                onClick={() => {
                  setSelectionMode(false);
                  setSelectedIds(new Set());
                }}
              >
                Cancel
              </Btn>
            </div>
          </div>
        )}
        {loadError || ["ACCESS_DENIED", "CORRUPTED_METADATA", "BACKEND_UNAVAILABLE", "FAILED"].includes(pageState) ? (
          <EmptyState
            title={
              pageState === "ACCESS_DENIED"
                ? "BACKUP ACCESS DENIED"
                : pageState === "CORRUPTED_METADATA"
                  ? "CORRUPTED BACKUP METADATA"
                  : pageState === "BACKEND_UNAVAILABLE"
                    ? "BACKEND SERVICE UNAVAILABLE"
                    : "FAILED TO LOAD BACKUP INVENTORY"
            }
            sub={
              pageState === "ACCESS_DENIED"
                ? "Administrative privileges are required to access Windows backup storage and System Restore."
                : pageState === "CORRUPTED_METADATA"
                  ? "The backup manifest or index could not be parsed. The automatic recovery rebuild may be needed."
                  : pageState === "BACKEND_UNAVAILABLE"
                    ? "The ERROR OPTIMIZER background service is currently unreachable over named pipe."
                    : (loadError ?? "An unexpected error occurred while querying the backup catalog.")
            }
            action={
              <Btn size="sm" onClick={() => void loadBackups(true)}>
                Retry
              </Btn>
            }
          />
        ) : vis.length ? (
          <div className="eo-bk-table" role="table" aria-label="Transaction history">
            <div
              className="eo-bk-row eo-bk-head"
              role="row"
              style={{
                gridTemplateColumns: selectionMode
                  ? "36px minmax(0, 1fr) 96px minmax(0, 150px) 132px 140px"
                  : undefined,
              }}
            >
              {selectionMode && (
                <span role="columnheader" className="flex items-center justify-center">
                  <PremiumCircularCheckbox
                    on={isAllVisibleSelected}
                    mixed={isSomeVisibleSelected}
                    onChange={() => {
                      if (isAllVisibleSelected) {
                        setSelectedIds((prev) => {
                          const next = new Set(prev);
                          vis.forEach((t) => next.delete(t.id));
                          return next;
                        });
                      } else {
                        setSelectedIds((prev) => {
                          const next = new Set(prev);
                          vis.forEach((t) => next.add(t.id));
                          return next;
                        });
                      }
                    }}
                    label="Toggle select all visible transactions"
                  />
                </span>
              )}
              <span role="columnheader">Transaction</span>
              <span role="columnheader">Category</span>
              <span role="columnheader">Profile / Module</span>
              <span role="columnheader">Timestamp</span>
              <span role="columnheader">Status</span>
            </div>
            {displayedRows.map((t) => {
              const isSelected = selectedIds.has(t.id);
              return (
                <button
                  key={t.id}
                  type="button"
                  role="row"
                  onClick={() => {
                    if (selectionMode) {
                      toggleSelect(t.id);
                    } else {
                      openTransactionDetails(t);
                    }
                  }}
                  style={{
                    gridTemplateColumns: selectionMode
                      ? "36px minmax(0, 1fr) 96px minmax(0, 150px) 132px 140px"
                      : undefined,
                  }}
                  className={cn(
                    "eo-bk-row eo-bk-tx",
                    selectionMode && isSelected && "bg-destructive/10 border-destructive/40 text-foreground",
                  )}
                >
                  {selectionMode && (
                    <span
                      role="cell"
                      className="flex items-center justify-center"
                      onClick={(e) => toggleSelect(t.id, e)}
                    >
                      <PremiumCircularCheckbox
                        on={isSelected}
                        onChange={() => toggleSelect(t.id)}
                        label={`Select ${t.name}`}
                      />
                    </span>
                  )}
                  <span role="cell" className="eo-bk-name" title={t.name}>
                    {t.name}
                  </span>
                  <span role="cell">
                    <Badge>{t.cat}</Badge>
                  </span>
                  <span role="cell" className="eo-bk-mod" title={t.module}>
                    {t.module}
                  </span>
                  <span role="cell" className="eo-bk-time">
                    {t.at}
                  </span>
                  <span role="cell">
                    <StatusIndicator tone={t.restorable ? "pos" : "warn"} size="sm">
                      {t.restorable ? "RESTORABLE" : "NON-REVERSIBLE"}
                    </StatusIndicator>
                  </span>
                </button>
              );
            })}
            {vis.length > displayLimit && (
              <div className="flex justify-center p-3 border-t border-border/40">
                <Btn
                  size="sm"
                  variant="ghost"
                  onClick={() => setDisplayLimit((prev) => prev + 40)}
                >
                  Load more ({vis.length - displayLimit} remaining)
                </Btn>
              </div>
            )}
          </div>
        ) : !filtered && pageState !== "INITIAL_LOADING" ? (
          <div className="eo-bk-empty">No backup transactions yet.</div>
        ) : (
          <EmptyState
            title={
              filtered
                ? "NO TRANSACTIONS MATCH THESE FILTERS"
                : pageState === "INITIAL_LOADING"
                  ? "RETRIEVING BACKUP CATALOG…"
                  : "NO BACKUP TRANSACTIONS RECORDED YET"
            }
            sub={
              filtered
                ? "Try another search or reset the filters."
                : pageState === "INITIAL_LOADING"
                  ? "Reading transaction catalog and verification states from backend storage."
                  : "Universal transaction records and state backups will appear here automatically."
            }
            action={
              filtered ? (
                <Btn
                  size="sm"
                  onClick={() => {
                    setF("ALL");
                    setQuery("");
                  }}
                >
                  Reset filters
                </Btn>
              ) : undefined
            }
          />
        )}
      </Card>
      <Modal
        open={!!d}
        onClose={() => setD(null)}
        title="Transaction details"
        footer={
          <>
            <Btn variant="ghost" onClick={() => setD(null)}>
              Close
            </Btn>
            {d?.restorable && (
              <Btn
                variant="primary"
                onClick={() => {
                  setRestoreTarget(d);
                  setD(null);
                  setRestore(true);
                }}
              >
                Restore
              </Btn>
            )}
          </>
        }
      >
        {d && (
          <div className="space-y-4">
            <div>
              <KV k="Optimization:" v={d.name} />
              <KV k="Profile / Module:" v={d.module} />
              <KV k="Category & Risk:" v={d.cat} />
              <KV k="Timestamp:" v={d.at} />
              <KV k="Machine Identity:" v="Local PC" />
            </div>
            <Details title="TARGET KEY / PATH & STATE TRANSITION">
              <KV k="Before State:" v={d.beforeState} />
              <KV k="After State:" v={d.afterState} />
            </Details>
            <div>
              <Label className="mb-1 text-cyan">ROLLBACK DIAGNOSTICS</Label>
              <KV k="Rollback Method:" v={d.rollbackMethod} />
              <KV k="Status:" v={d.restorable ? "Available" : d.statusText} />
            </div>
          </div>
        )}
      </Modal>
      <Modal
        open={restore}
        onClose={() => {
          setRestore(false);
          setRestoreProfileTarget(null);
        }}
        title="Proceed with restore?"
        footer={
          <>
            <Btn
              variant="ghost"
              onClick={() => {
                setRestore(false);
                setRestoreProfileTarget(null);
              }}
            >
              Cancel
            </Btn>
            <Btn
              variant="danger"
              disabled={busy}
              onClick={() => void executeRestore()}
            >
              Proceed with restore
            </Btn>
          </>
        }
      >
        <p className="text-sm text-muted-foreground">
          {restoreProfileTarget
            ? `All recorded changes for the ${restoreProfileTarget.displayName} profile container will be reverted and verified.`
            : restoreTarget
              ? `Transaction "${restoreTarget.name}" will be rolled back to its captured pre-optimization state.`
              : "All restorable transactions across profiles and modules will be reverted to baseline and verified."}
        </p>
      </Modal>
      <Modal
        open={confirmDeleteSelected}
        onClose={() => !isDeleting && setConfirmDeleteSelected(false)}
        title={`Delete ${selectedIds.size} selected backup${selectedIds.size === 1 ? "" : "s"}?`}
        footer={
          <>
            <Btn
              variant="ghost"
              disabled={isDeleting}
              onClick={() => setConfirmDeleteSelected(false)}
            >
              Cancel
            </Btn>
            <Btn
              variant="danger"
              loading={isDeleting}
              onClick={() => void executeDeleteSelected()}
            >
              <Trash2 className="h-3.5 w-3.5" />
              Delete {selectedIds.size} {selectedIds.size === 1 ? "backup" : "backups"}
            </Btn>
          </>
        }
      >
        <div className="space-y-4">
          <div className="flex items-start gap-3 p-3 rounded-lg border border-destructive/30 bg-destructive/5 text-xs">
            <AlertCircle className="h-5 w-5 text-destructive shrink-0 mt-0.5" />
            <div className="space-y-1">
              <div className="font-semibold text-destructive">Permanent Application Backup Deletion</div>
              <p className="text-muted-foreground leading-relaxed">
                The selected backup transactions will be permanently deleted from local disk storage and removed from the active manifest. This operation cannot be undone.
              </p>
            </div>
          </div>

          <div className="grid grid-cols-2 gap-2 text-xs">
            <div className="p-2.5 rounded-lg border border-border bg-window/50">
              <div className="text-[10px] font-bold text-muted-foreground uppercase">Selected Backups</div>
              <div className="text-lg font-bold text-foreground mt-0.5">{selectedIds.size}</div>
            </div>
            <div className="p-2.5 rounded-lg border border-border bg-window/50">
              <div className="text-[10px] font-bold text-muted-foreground uppercase">Restorable Count</div>
              <div className="text-lg font-bold text-foreground mt-0.5">{selectedRestorableCount}</div>
            </div>
          </div>

          {Object.keys(selectedCategoryCounts).length > 0 && (
            <div>
              <Label className="text-[10px] font-bold text-muted-foreground uppercase mb-1.5 block">
                Affected Categories
              </Label>
              <div className="flex flex-wrap gap-1.5">
                {Object.entries(selectedCategoryCounts).map(([cat, count]) => (
                  <Badge key={cat} tone="cyan">
                    {cat} ({count})
                  </Badge>
                ))}
              </div>
            </div>
          )}

          <div className="p-2.5 rounded-lg border border-cyan/30 bg-cyan/5 text-xs text-muted-foreground">
            <div className="flex items-center gap-1.5 text-cyan font-semibold text-[11px] mb-1">
              <ShieldCheck className="h-4 w-4 shrink-0" />
              WINDOWS SYSTEM RESTORE SAFEGUARD
            </div>
            Windows System Restore points and System Protection will NOT be affected.
          </div>

          {deleteProgress && (
            <div className="space-y-1.5 pt-2 border-t border-border/40">
              <div className="flex justify-between text-xs font-semibold text-foreground">
                <span className="inline-flex items-center gap-1.5">
                  <Loader2 aria-hidden="true" className="eo-spin h-3.5 w-3.5" />
                  {deleteProgress.stage}
                </span>
                {deleteProgress.percent !== undefined && <span>{deleteProgress.percent}%</span>}
              </div>
              {deleteProgress.percent !== undefined && <Bar value={deleteProgress.percent} tone="danger" />}
            </div>
          )}
        </div>
      </Modal>
      <Modal
        open={confirmDeleteAll}
        onClose={() => !isDeleting && setConfirmDeleteAll(false)}
        title="Delete all application backups?"
        footer={
          <>
            <Btn
              variant="ghost"
              disabled={isDeleting}
              onClick={() => setConfirmDeleteAll(false)}
            >
              Cancel
            </Btn>
            <Btn
              variant="danger"
              loading={isDeleting}
              onClick={() => void executeDeleteAll()}
            >
              <Trash2 className="h-3.5 w-3.5" />
              Delete all application backups
            </Btn>
          </>
        }
      >
        <div className="space-y-4">
          <div className="flex items-start gap-3 p-3 rounded-lg border border-destructive/30 bg-destructive/5 text-xs">
            <AlertCircle className="h-5 w-5 text-destructive shrink-0 mt-0.5" />
            <div className="space-y-1">
              <div className="font-semibold text-destructive">Permanent System Rollback Manifest Purge</div>
              <p className="text-muted-foreground leading-relaxed">
                This will permanently delete all application-managed optimization transactions, profile rollback containers, registry snapshots, and V4 configuration backups. All history and restorable snapshots will be purged.
              </p>
            </div>
          </div>

          <div className="grid grid-cols-3 gap-2 text-xs">
            <div className="p-2.5 rounded-lg border border-border bg-window/50">
              <div className="text-[10px] font-bold text-muted-foreground uppercase">Total Backups</div>
              <div className="text-lg font-bold text-foreground mt-0.5">{transactions.length}</div>
            </div>
            <div className="p-2.5 rounded-lg border border-border bg-window/50">
              <div className="text-[10px] font-bold text-muted-foreground uppercase">Profile Containers</div>
              <div className="text-lg font-bold text-foreground mt-0.5">{profileContainers.length}</div>
            </div>
            <div className="p-2.5 rounded-lg border border-border bg-window/50">
              <div className="text-[10px] font-bold text-muted-foreground uppercase">Restorable</div>
              <div className="text-lg font-bold text-foreground mt-0.5">{statsView.restorable ?? 0}</div>
            </div>
          </div>

          <div className="p-2.5 rounded-lg border border-cyan/30 bg-cyan/5 text-xs text-muted-foreground">
            <div className="flex items-center gap-1.5 text-cyan font-semibold text-[11px] mb-1">
              <ShieldCheck className="h-4 w-4 shrink-0" />
              WINDOWS SYSTEM RESTORE SAFEGUARD
            </div>
            Windows System Restore points and System Protection will NOT be affected. Only Error Optimizer's application-level backup storage will be cleared.
          </div>

          {deleteProgress && (
            <div className="space-y-1.5 pt-2 border-t border-border/40">
              <div className="flex justify-between text-xs font-semibold text-foreground">
                <span className="inline-flex items-center gap-1.5">
                  <Loader2 aria-hidden="true" className="eo-spin h-3.5 w-3.5" />
                  {deleteProgress.stage}
                </span>
                {deleteProgress.percent !== undefined && <span>{deleteProgress.percent}%</span>}
              </div>
              {deleteProgress.percent !== undefined && <Bar value={deleteProgress.percent} tone="danger" />}
            </div>
          )}
        </div>
      </Modal>
      <RestorePointDialog
        open={createRp}
        onClose={() => {
          setCreateRp(false);
          void loadBackups(false);
        }}
        defaultName="Manual restore point"
      />
    </div>
  );
}

/* ───────── SETTINGS ───────── */
export function SettingsPage() {
  return <SettingsCenter />;
}

/* ───────── ABOUT ───────── */
export function AboutPage() {
  const [audit, setAudit] = useState<Record<string, unknown> | null>(null);
  const [readings, setReadings] = useState<ScanReadings | null>(null);
  const [scanningHw, setScanningHw] = useState(false);

  const refreshAbout = async (notify = false) => {
    if (!hasNativeBackend()) return;
    setScanningHw(true);
    try {
      const [auditRes, scanRes] = await Promise.all([
        sendHostRequest<Record<string, unknown>>("about:audit", undefined, 15000).catch(() => null),
        sendHostRequest<{ readings?: unknown }>("system:scan", undefined, 25000).catch(() => null),
      ]);
      if (auditRes) setAudit(auditRes);
      if (scanRes) {
        const raw = scanRes.readings !== undefined ? scanRes.readings : scanRes;
        const parsed = parseReadings(raw);
        if (parsed) setReadings(parsed);
      }
      if (notify) toast.success("Hardware & catalog audit refreshed");
    } catch (err) {
      if (notify) {
        toast.error("Hardware rescan failed", {
          description: err instanceof Error ? err.message : String(err),
        });
      }
    } finally {
      setScanningHw(false);
    }
  };

  usePageScan("about", () => refreshAbout(false));

  const strVal = (v: unknown): string | null =>
    typeof v === "string" && v.trim() ? v.trim() : null;
  const numVal = (v: unknown): number | null =>
    typeof v === "number" && Number.isFinite(v) ? v : null;
  const ramGb = readings?.ram.totalGb ?? numVal(audit?.["ramTotalGb"]);
  const osVersion = strVal(audit?.["osVersion"]);
  // Error Optimizer supports Windows 10 and Windows 11; report only what the detected OS shows.
  const windowsSupport = !osVersion
    ? "Not detected"
    : /windows\s*11/i.test(osVersion)
      ? "Supported · Windows 11"
      : /windows\s*10/i.test(osVersion)
        ? "Supported · Windows 10"
        : "Not verified";

  return (
    <div className="eo-about space-y-3">
      <PageHeader
        title="About Error Optimizer"
        sub="Application information, system compatibility and community links."
      />
      <section className="eo-card eo-about-hero" aria-label="Application identity">
        <img src="/favicon.png" alt="" aria-hidden="true" className="eo-about-logo" width={36} height={36} />
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="eo-about-name">ERROR OPTIMIZER</h2>
            <Badge tone="cyan">DESKTOP EDITION</Badge>
          </div>
          <p className="eo-about-desc">
            An advanced Windows optimization suite designed to improve system responsiveness, gaming performance, resource efficiency and system control.
          </p>
        </div>
        <dl className="eo-about-facts">
          <div>
            <dt>Version</dt>
            <dd>V4</dd>
          </div>
          <div>
            <dt>Build</dt>
            <dd>{strVal(audit?.["appVersion"]) ?? "desktop-ui"}</dd>
          </div>
        </dl>
      </section>
      <div className="eo-about-grid">
        <Card className="eo-about-system">
          <SectionTitle
            title="HARDWARE ENGINE & COMPATIBILITY"
            right={
              <Btn size="sm" loading={scanningHw} disabled={scanningHw} onClick={() => void refreshAbout(true)}>
                <RotateCcw aria-hidden="true" className="h-3.5 w-3.5" />
                Rescan
              </Btn>
            }
          />
          <dl className="eo-about-specs">
            {[
              ["CPU", readings?.cpu.model ?? strVal(audit?.["cpuName"]) ?? "Data unavailable"],
              ["GPU", readings?.gpu.model ?? strVal(audit?.["gpuName"]) ?? "Data unavailable"],
              ["RAM", ramGb != null ? `${ramGb} GB` : "Data unavailable"],
              ["OPTIMIZATION ENGINE", audit ? "Ready" : "Not connected"],
            ].map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd title={v}>{v}</dd>
              </div>
            ))}
          </dl>
          <h3 className="eo-about-subhead">Compatibility</h3>
          <dl className="eo-about-specs">
            {[
              ["WINDOWS", osVersion ?? "Not detected"],
              ["ARCHITECTURE", strVal(audit?.["architecture"]) ?? "Not detected"],
              ["SUPPORT", windowsSupport],
            ].map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd title={v}>{v}</dd>
              </div>
            ))}
          </dl>
        </Card>
        <Card className="eo-about-connect">
          <SectionTitle title="COMMUNITY" />
          <ul className="eo-about-links">
            {[
              ["DISCORD", "Community Server", "Join", "https://discord.gg/QxfMNGbm54"],
              ["YOUTUBE", "@Errorfftamil", "Watch", "https://youtube.com/@errorfftamil?si=Jwgv22YRaXKzv7Ve"],
              ["INSTAGRAM", "@errorexeff", "Open", "https://www.instagram.com/errorexeff?utm_source=ig_web_button_share_sheet&xtok=ZDNlZDc0MzIxNw=="],
              ["KICK", "Live Streaming", "Watch", "https://kick.com/errorexeff"],
            ].map(([a, b, c, url]) => (
              <li key={a}>
                <div className="min-w-0">
                  <Label className="text-cyan">{a}</Label>
                  <div className="eo-about-link-name" title={b}>{b}</div>
                </div>
                <Btn
                  size="sm"
                  label={`${c} ${a}`}
                  title={`${c} ${a}`}
                  onClick={async () => {
                    try {
                      await sendHostRequest("window:open-external", { channel: a, url }, 10000);
                    } catch (err) {
                      if (typeof window !== "undefined" && url) {
                        window.open(url, "_blank", "noopener,noreferrer");
                      } else {
                        toast.error("Unable to open link", { description: err instanceof Error ? err.message : String(err) });
                      }
                    }
                  }}
                >
                  <span>{c}</span>
                  <span aria-hidden="true"> →</span>
                </Btn>
              </li>
            ))}
          </ul>
        </Card>
      </div>
    </div>
  );
}

