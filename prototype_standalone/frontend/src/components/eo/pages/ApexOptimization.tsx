import { useCallback, useMemo, useState } from "react";
import { RotateCcw } from "lucide-react";
import { toast } from "sonner";
import { runLabel } from "@/lib/eo/actionLabel";
import { usePageScan } from "../usePageScan";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { logV4 } from "../v4Store";
import {
  Badge,
  Btn,
  Card,
  CatalogFilterDropdown,
  Cols,
  Details,
  KV,
  Label,
  Modal,
  OptActionBar,
  OptAside,
  OptCatalogSummary,
  OptEmptyState,
  OptGroupedList,
  OptItem,
  OptMain,
  OptSearch,
  OptToolbar,
  OptWorkspace,
  PageHeader,
  RiskBadge,
  SectionTitle,
  SelectionBar,
  normalizeFilterScope,
  optItemState,
  whyDisabled,
} from "../kit";
import { PremiumSelect } from "../dropdown";
import { RunModal } from "../RunModal";
import { useModedSelection } from "../useSelection";
import type { Risk } from "@/lib/eo/data";

export interface ApexHardwareProfile {
  cpuName: string;
  physicalCores: number;
  logicalProcessors: number;
  isHybridCpu: boolean;
  pCoreCount: number;
  eCoreCount: number;
  isAmdX3D: boolean;
  isDualCcdAmd3DVcache: boolean;
  gpuName: string;
  vramGb: number;
  supportsHags: boolean;
  isDiscreteGpu: boolean;
  totalRamGb: number;
  availableRamGb: number;
  ramLoadPercent: number;
  memoryPressureSeverity: string;
  hasNvmeStorage: boolean;
  supportsBypassIo: boolean;
  primaryDriveType: string;
  isOnAcPower: boolean;
  activePowerPlan: string;
  osName: string;
  osBuild: string;
  isWindows11: boolean;
  isAdministrator: boolean;
  currentProcessCount: number;
  currentBackgroundProcessCount: number;
  activeWorkload: string;
}

export interface ApexCandidate {
  candidateId: string;
  displayName: string;
  description: string;
  category: number;
  categoryName: string;
  originProfile: string;
  mergedFromProfiles: string[];
  target: string;
  actionType: string;
  targetValue: unknown;
  valueType: string;
  currentValue: string;
  targetValueDisplay: string;
  risk: string;
  warning: string;
  requiresRestart: boolean;
  requiresAdmin: boolean;
  supportsBackup: boolean;
  verificationMode: string;
  rollbackStrategy: string;
  isSelected: boolean;
  isEligible: boolean;
  isAlreadyOptimal: boolean;
  isProtected: boolean;
  eligibilityStatus: string;
  exclusionExplanation?: string | undefined;
}

export type ApexProfileId = "Normal" | "Pro" | "Ultimate" | "MaximumPerformance";

export interface ApexPlan {
  planId: string;
  selectedProfile: string;
  workloadFocus: string;
  hardwareProfile: ApexHardwareProfile;
  candidates: ApexCandidate[];
  totalCandidates: number;
  eligibleCount: number;
  protectedCount: number;
  blockedBySafetyCount: number;
  alreadyOptimalCount: number;
  unsupportedCount: number;
  ineligibleCount: number;
  requiresAdminCount: number;
  requiresRestartCount: number;
  deduplicatedCount: number;
  mergedProfileCounts: Record<string, number>;
  categoryCounts: Record<string, number>;
}

const CATEGORY_LABELS: Record<string, string> = {
  CpuScheduling: "CPU & Scheduling",
  GpuDisplay: "GPU & Display",
  MemoryCache: "Memory & Cache",
  StorageIo: "Storage & I/O",
  NetworkLatency: "Network Latency",
  PowerPolicy: "Power Policy",
  BackgroundConvergence: "Background & Services",
  InputLatency: "Input Latency",
  SystemIntegrity: "System & Integrity",
};

function mapRiskLevel(risk: string | undefined): Risk {
  const r = (risk ?? "").trim().toUpperCase();
  if (r === "HIGH" || r === "CRITICAL") return "HIGH";
  if (r === "MEDIUM" || r === "MODERATE") return "MEDIUM";
  if (r === "SAFE") return "SAFE";
  return "LOW";
}

function formatCategoryLabel(categoryName: string): string {
  return CATEGORY_LABELS[categoryName] ?? categoryName;
}

function formatProfileTag(p: string): string {
  if (p === "MaximumPerformance") return "MAX PERF";
  return p.toUpperCase();
}

export function normalizeApexHardwareProfile(raw: unknown): ApexHardwareProfile | null {
  if (!raw || typeof raw !== "object") return null;
  const r = raw as Record<string, unknown>;
  return {
    cpuName: String(r["cpuName"] ?? r["CpuName"] ?? "Detecting CPU..."),
    physicalCores: Number(r["physicalCores"] ?? r["PhysicalCores"] ?? 0),
    logicalProcessors: Number(r["logicalProcessors"] ?? r["LogicalProcessors"] ?? 0),
    isHybridCpu: Boolean(r["isHybridCpu"] ?? r["IsHybridCpu"] ?? false),
    pCoreCount: Number(r["pCoreCount"] ?? r["PCoreCount"] ?? 0),
    eCoreCount: Number(r["eCoreCount"] ?? r["ECoreCount"] ?? 0),
    isAmdX3D: Boolean(r["isAmdX3D"] ?? r["IsAmdX3D"] ?? false),
    isDualCcdAmd3DVcache: Boolean(r["isDualCcdAmd3DVcache"] ?? r["IsDualCcdAmd3DVcache"] ?? false),
    gpuName: String(r["gpuName"] ?? r["GpuName"] ?? "Detecting GPU..."),
    vramGb: Number(r["vramGb"] ?? r["VramGb"] ?? 0),
    supportsHags: Boolean(r["supportsHags"] ?? r["SupportsHags"] ?? false),
    isDiscreteGpu: Boolean(r["isDiscreteGpu"] ?? r["IsDiscreteGpu"] ?? false),
    totalRamGb: Number(r["totalRamGb"] ?? r["TotalRamGb"] ?? 0),
    availableRamGb: Number(r["availableRamGb"] ?? r["AvailableRamGb"] ?? 0),
    ramLoadPercent: Number(r["ramLoadPercent"] ?? r["RamLoadPercent"] ?? 0),
    memoryPressureSeverity: String(r["memoryPressureSeverity"] ?? r["MemoryPressureSeverity"] ?? "OptimalBaseline"),
    hasNvmeStorage: Boolean(r["hasNvmeStorage"] ?? r["HasNvmeStorage"] ?? false),
    supportsBypassIo: Boolean(r["supportsBypassIo"] ?? r["SupportsBypassIo"] ?? false),
    primaryDriveType: String(r["primaryDriveType"] ?? r["PrimaryDriveType"] ?? "SSD"),
    isOnAcPower: Boolean(r["isOnAcPower"] ?? r["IsOnAcPower"] ?? true),
    activePowerPlan: String(r["activePowerPlan"] ?? r["ActivePowerPlan"] ?? ""),
    osName: String(r["osName"] ?? r["OsName"] ?? "Windows"),
    osBuild: String(r["osBuild"] ?? r["OsBuild"] ?? ""),
    isWindows11: Boolean(r["isWindows11"] ?? r["IsWindows11"] ?? true),
    isAdministrator: Boolean(r["isAdministrator"] ?? r["IsAdministrator"] ?? true),
    currentProcessCount: Number(r["currentProcessCount"] ?? r["CurrentProcessCount"] ?? 0),
    currentBackgroundProcessCount: Number(r["currentBackgroundProcessCount"] ?? r["CurrentBackgroundProcessCount"] ?? 0),
    activeWorkload: String(r["activeWorkload"] ?? r["ActiveWorkload"] ?? "Universal"),
  };
}

export function normalizeApexPlan(raw: unknown): ApexPlan | null {
  if (!raw || typeof raw !== "object") return null;
  const r = raw as Record<string, unknown>;
  const rawHw = r["hardwareProfile"] ?? r["HardwareProfile"];
  const rawCandidates = r["candidates"] ?? r["Candidates"];
  const rawCounts = r["categoryCounts"] ?? r["CategoryCounts"];
  const rawMergedCounts = r["mergedProfileCounts"] ?? r["MergedProfileCounts"];

  const candidates: ApexCandidate[] = Array.isArray(rawCandidates)
    ? rawCandidates
        .filter((entry): entry is Record<string, unknown> => Boolean(entry && typeof entry === "object"))
        .map((c) => {
          const rawMerged = c["mergedFromProfiles"] ?? c["MergedFromProfiles"];
          const origin = String(c["originProfile"] ?? c["OriginProfile"] ?? "Normal");
          const mergedFromProfiles = Array.isArray(rawMerged)
            ? rawMerged.map((v) => String(v)).filter(Boolean)
            : origin
              ? [origin]
              : [];
          const targetVal = c["targetValue"] ?? c["TargetValue"];
          const expl = c["exclusionExplanation"] ?? c["ExclusionExplanation"];
          const rawEligible = c["isEligible"] ?? c["IsEligible"];
          const rawProtected = Boolean(c["isProtected"] ?? c["IsProtected"] ?? false);
          const rawAlreadyOptimal = Boolean(c["isAlreadyOptimal"] ?? c["IsAlreadyOptimal"] ?? false);
          const rawStatus = c["eligibilityStatus"] ?? c["EligibilityStatus"];
          const normalizedStatus =
            typeof rawStatus === "string" && rawStatus.trim()
              ? rawStatus.trim().toUpperCase()
              : rawAlreadyOptimal
                ? "ALREADY_OPTIMIZED"
                : rawProtected
                  ? "BLOCKED_BY_SAFETY"
                  : rawEligible === true
                    ? "ELIGIBLE"
                    : "UNKNOWN";
          const isEligible =
            typeof rawEligible === "boolean"
              ? rawEligible && !rawProtected && !rawAlreadyOptimal
              : normalizedStatus === "ELIGIBLE" && !rawProtected && !rawAlreadyOptimal;

          return {
            candidateId: String(c["candidateId"] ?? c["CandidateId"] ?? ""),
            displayName: String(c["displayName"] ?? c["DisplayName"] ?? ""),
            description: String(c["description"] ?? c["Description"] ?? ""),
            category: Number(c["category"] ?? c["Category"] ?? 0),
            categoryName: String(c["categoryName"] ?? c["CategoryName"] ?? "SystemIntegrity"),
            originProfile: origin,
            mergedFromProfiles,
            target: String(c["target"] ?? c["Target"] ?? ""),
            actionType: String(c["actionType"] ?? c["ActionType"] ?? ""),
            targetValue: targetVal,
            valueType: String(c["valueType"] ?? c["ValueType"] ?? ""),
            currentValue: String(c["currentValue"] ?? c["CurrentValue"] ?? ""),
            targetValueDisplay: String(
              c["targetValueDisplay"] ?? c["TargetValueDisplay"] ?? (targetVal !== undefined && targetVal !== null ? String(targetVal) : ""),
            ),
            risk: String(c["risk"] ?? c["Risk"] ?? "Safe"),
            warning: String(c["warning"] ?? c["Warning"] ?? ""),
            requiresRestart: Boolean(c["requiresRestart"] ?? c["RequiresRestart"] ?? false),
            requiresAdmin: Boolean(c["requiresAdmin"] ?? c["RequiresAdmin"] ?? false),
            supportsBackup: Boolean(
              c["supportsBackup"] ??
                c["SupportsBackup"] ??
                (String(c["rollbackStrategy"] ?? c["RollbackStrategy"] ?? "Snapshot").toUpperCase() !== "TRANSIENT" &&
                  String(c["rollbackStrategy"] ?? c["RollbackStrategy"] ?? "Snapshot").toUpperCase() !== "NONE"),
            ),
            verificationMode: String(c["verificationMode"] ?? c["VerificationMode"] ?? "ReadBack"),
            rollbackStrategy: String(c["rollbackStrategy"] ?? c["RollbackStrategy"] ?? "Snapshot"),
            isSelected: isEligible && Boolean(c["isSelected"] ?? c["IsSelected"] ?? false),
            isEligible,
            isAlreadyOptimal: rawAlreadyOptimal,
            isProtected: rawProtected,
            eligibilityStatus: normalizedStatus,
            exclusionExplanation: typeof expl === "string" ? expl : undefined,
          };
        })
    : [];

  const toNumberMap = (src: unknown): Record<string, number> =>
    src && typeof src === "object"
      ? Object.fromEntries(Object.entries(src as Record<string, unknown>).map(([k, v]) => [k, Number(v ?? 0)]))
      : {};

  return {
    planId: String(r["planId"] ?? r["PlanId"] ?? ""),
    selectedProfile: String(r["selectedProfile"] ?? r["SelectedProfile"] ?? "MaximumPerformance"),
    workloadFocus: String(r["workloadFocus"] ?? r["WorkloadFocus"] ?? "Universal"),
    hardwareProfile: normalizeApexHardwareProfile(rawHw) ?? {
      cpuName: "Detecting CPU...",
      physicalCores: 0,
      logicalProcessors: 0,
      isHybridCpu: false,
      pCoreCount: 0,
      eCoreCount: 0,
      isAmdX3D: false,
      isDualCcdAmd3DVcache: false,
      gpuName: "Detecting GPU...",
      vramGb: 0,
      supportsHags: false,
      isDiscreteGpu: false,
      totalRamGb: 0,
      availableRamGb: 0,
      ramLoadPercent: 0,
      memoryPressureSeverity: "OptimalBaseline",
      hasNvmeStorage: false,
      supportsBypassIo: false,
      primaryDriveType: "SSD",
      isOnAcPower: true,
      activePowerPlan: "",
      osName: "Windows",
      osBuild: "",
      isWindows11: true,
      isAdministrator: true,
      currentProcessCount: 0,
      currentBackgroundProcessCount: 0,
      activeWorkload: "Universal",
    },
    candidates,
    totalCandidates: Number(r["totalCandidates"] ?? r["TotalCandidates"] ?? candidates.length),
    eligibleCount: Number(r["eligibleCount"] ?? r["EligibleCount"] ?? 0),
    protectedCount: Number(r["protectedCount"] ?? r["ProtectedCount"] ?? 0),
    blockedBySafetyCount: Number(r["blockedBySafetyCount"] ?? r["BlockedBySafetyCount"] ?? r["protectedCount"] ?? r["ProtectedCount"] ?? 0),
    alreadyOptimalCount: Number(r["alreadyOptimalCount"] ?? r["AlreadyOptimalCount"] ?? 0),
    unsupportedCount: Number(r["unsupportedCount"] ?? r["UnsupportedCount"] ?? 0),
    ineligibleCount: Number(r["ineligibleCount"] ?? r["IneligibleCount"] ?? 0),
    requiresAdminCount: Number(r["requiresAdminCount"] ?? r["RequiresAdminCount"] ?? 0),
    requiresRestartCount: Number(r["requiresRestartCount"] ?? r["RequiresRestartCount"] ?? 0),
    deduplicatedCount: Number(r["deduplicatedCount"] ?? r["DeduplicatedCount"] ?? 0),
    mergedProfileCounts: toNumberMap(rawMergedCounts),
    categoryCounts: toNumberMap(rawCounts),
  };
}

export function ApexOptimizationPage() {
  const connected = useIsBackendConnected();
  const [plan, setPlan] = useState<ApexPlan | null>(null);
  const [viewMode, setViewMode] = useState("ACTIONABLE");
  const [cat, setCat] = useState("ALL");
  const [searchQuery, setSearchQuery] = useState("");
  const [detail, setDetail] = useState<ApexCandidate | null>(null);
  const [runOpen, setRunOpen] = useState(false);
  const [lastBatchId, setLastBatchId] = useState<string>("");
  const [rollingBack, setRollingBack] = useState(false);

  const scan = usePageScan("apex-optimization", async () => {
    if (!hasNativeBackend()) {
      throw new Error("ERROR OPTIMIZER background service disconnected.");
    }
    const [rawPlan, rawStatus] = await Promise.all([
      sendHostRequest<unknown>("apex:plan", { workloadFocus: "Universal" }, 45000),
      sendHostRequest<{ lastBatchId?: string; LastBatchId?: string }>("apex:status", undefined, 15000).catch(() => null),
    ]);
    const normalized = normalizeApexPlan(rawPlan);
    if (!normalized) {
      throw new Error("APEX Optimization plan returned an empty or malformed response.");
    }
    setPlan(normalized);
    const lb = rawStatus?.lastBatchId ?? rawStatus?.LastBatchId;
    if (lb) setLastBatchId(lb);
    return normalized;
  });

  const backendLoaded = Boolean(plan);
  const candidates = plan?.candidates ?? [];

  const isPendingCandidate = (c: ApexCandidate) =>
    c.eligibilityStatus === "ELIGIBLE" && c.isEligible && !c.isProtected && !c.isAlreadyOptimal;
  const isOptimizedCandidate = (c: ApexCandidate) =>
    !isPendingCandidate(c) && (c.isAlreadyOptimal || c.eligibilityStatus === "ALREADY_OPTIMIZED");
  const isProtectedCandidate = (c: ApexCandidate) =>
    !isPendingCandidate(c) &&
    !isOptimizedCandidate(c) &&
    (c.isProtected || c.eligibilityStatus === "BLOCKED_BY_SAFETY" || c.eligibilityStatus === "PROTECTED");
  const isUnsupportedCandidate = (c: ApexCandidate) =>
    !isPendingCandidate(c) &&
    !isOptimizedCandidate(c) &&
    !isProtectedCandidate(c) &&
    c.eligibilityStatus === "UNSUPPORTED";
  const isOtherIneligibleCandidate = (c: ApexCandidate) =>
    !isPendingCandidate(c) &&
    !isOptimizedCandidate(c) &&
    !isProtectedCandidate(c) &&
    !isUnsupportedCandidate(c);

  const pendingList = useMemo(
    () => candidates.filter(isPendingCandidate),
    [candidates],
  );
  const optimizedList = useMemo(
    () => candidates.filter(isOptimizedCandidate),
    [candidates],
  );
  const protectedList = useMemo(
    () => candidates.filter(isProtectedCandidate),
    [candidates],
  );
  const unsupportedList = useMemo(
    () => candidates.filter(isUnsupportedCandidate),
    [candidates],
  );
  const otherIneligibleList = useMemo(
    () => candidates.filter(isOtherIneligibleCandidate),
    [candidates],
  );
  const naList = useMemo(
    () => candidates.filter((c) => !isPendingCandidate(c) && !isOptimizedCandidate(c)),
    [candidates],
  );

  const selectableItems = useMemo(
    () =>
      pendingList
        .map((c) => ({
          id: c.candidateId,
          risk: mapRiskLevel(c.risk),
          done: false,
          ineligible: false,
        })),
    [pendingList],
  );

  const apexSel = useModedSelection<string>("apex-optimization", selectableItems);
  const { sel } = apexSel;
  const isCustom = apexSel.mode === "CUSTOM";

  const categories = useMemo(() => {
    const unique = Array.from(new Set(candidates.map((c) => c.categoryName).filter(Boolean))).sort();
    return ["ALL", ...unique];
  }, [candidates]);

  const normViewMode = normalizeFilterScope(viewMode);
  const q = searchQuery.trim().toLowerCase();

  const matchesFilter = useCallback(
    (c: ApexCandidate) => {
      if (cat !== "ALL" && c.categoryName !== cat) return false;
      if (!q) return true;
      return (
        c.displayName.toLowerCase().includes(q) ||
        c.candidateId.toLowerCase().includes(q) ||
        c.target.toLowerCase().includes(q) ||
        c.actionType.toLowerCase().includes(q) ||
        c.mergedFromProfiles.some((p) => p.toLowerCase().includes(q))
      );
    },
    [cat, q],
  );

  const visPending = useMemo(() => pendingList.filter(matchesFilter), [pendingList, matchesFilter]);
  const visOptimized = useMemo(() => optimizedList.filter(matchesFilter), [optimizedList, matchesFilter]);
  const visNA = useMemo(() => naList.filter(matchesFilter), [naList, matchesFilter]);

  const visActive = useMemo(() => {
    if (normViewMode === "OPTIMIZED") return visOptimized;
    if (normViewMode === "INELIGIBLE") return visNA;
    if (normViewMode === "ALL") return [...visPending, ...visOptimized, ...visNA];
    return visPending;
  }, [normViewMode, visPending, visOptimized, visNA]);

  const selectedItems = useMemo(
    () => pendingList.filter((c) => sel.has(c.candidateId)),
    [pendingList, sel],
  );

  const handleRollbackLastBatch = async () => {
    if (!hasNativeBackend()) return;
    setRollingBack(true);
    try {
      const res = (await sendHostRequest<{ success?: boolean; message?: string }>(
        "apex:rollback",
        { batchId: lastBatchId },
        60000,
      )) as { success?: boolean; message?: string };
      if (res?.success) {
        toast.success("APEX rollback completed", { description: res.message });
      } else {
        toast.warning("APEX rollback result", { description: res?.message ?? "No reversible entries found." });
      }
      scan.refresh();
    } catch (err) {
      toast.error("APEX rollback failed", { description: err instanceof Error ? err.message : String(err) });
    } finally {
      setRollingBack(false);
    }
  };

  const actionReason = whyDisabled(
    [!connected, "Connect the Windows desktop service to optimize this computer"],
    [scan.scanning, "Evaluating APEX optimization eligibility"],
    [!backendLoaded, "Waiting for the desktop service to report the APEX inventory"],
    [backendLoaded && pendingList.length === 0, "Nothing eligible to apply — every reported item is already optimized or ineligible"],
    [backendLoaded && !sel.size, "Select at least one eligible optimization to apply"],
  );
  const value = (n: number) => (backendLoaded ? n : "—");

  return (
    <div className="eo-tier eo-apex space-y-3">
      <PageHeader
        title="APEX OPTIMIZATION"
        accent="bg-primary"
        guide="apex"
        sub="Hardware-gated unified Windows optimization across CPU, GPU, memory, storage, network, and power policies."
        scan={scan}
      />

      <OptWorkspace>
        <OptMain>
          <Card className="eo-opt-panel eo-opt-main">
            <SectionTitle
              title="Apex optimizations"
              sub="Every available optimization capability, combined into one intelligent optimization experience."
              badge={backendLoaded ? <span className="eo-opt-count tabular-nums">{visActive.length}</span> : undefined}
            />
            <OptToolbar
              search={
                <OptSearch
                  label="Search APEX inventory"
                  placeholder="Search optimizations, IDs, targets, or source profiles…"
                  value={searchQuery}
                  onChange={setSearchQuery}
                />
              }
              filters={
                <>
                  <div className="eo-opt-filter eo-opt-filter-sm">
                    <PremiumSelect
                      label="APEX category"
                      value={cat}
                      onChange={setCat}
                      options={categories.map((c) => ({
                        value: c,
                        label: c === "ALL" ? "All Categories" : formatCategoryLabel(c),
                      }))}
                    />
                  </div>
                  <div className="eo-opt-filter">
                    <CatalogFilterDropdown
                      value={viewMode}
                      onChange={setViewMode}
                      counts={{
                        actionable: pendingList.length,
                        optimized: optimizedList.length,
                        ineligible: naList.length,
                        all: candidates.length,
                      }}
                    />
                  </div>
                </>
              }
            />

            <OptActionBar
              selection={
                <SelectionBar
                  count={backendLoaded ? sel.size : 0}
                  total={backendLoaded ? apexSel.eligibleCount : 0}
                  moded={apexSel}
                  title="APEX OPTIMIZATION"
                />
              }
              summary={
                backendLoaded && pendingList.length === 0 ? (
                  <span className="font-medium text-success">Everything is already optimized. No changes are necessary.</span>
                ) : (
                  <>
                    <span className={isCustom ? "font-semibold text-cyan" : "font-semibold text-success"}>
                      {isCustom ? "Custom selection only" : "Eligible optimizations only"}
                    </span>
                    {apexSel.highRiskSelectedCount > 0 && (
                      <span className="font-semibold text-warning">
                        {" "}· {apexSel.highRiskSelectedCount} high-risk — review before applying
                      </span>
                    )}
                  </>
                )
              }
              action={
                <Btn
                  variant="primary"
                  disabled={Boolean(actionReason)}
                  disabledReason={actionReason}
                  onClick={() => setRunOpen(true)}
                >
                  {runLabel("Apex")}
                </Btn>
              }
            />

            {scan.error && <p role="alert" className="text-danger py-3">{scan.error}</p>}

            {!backendLoaded ? (
              <OptEmptyState kind={scan.scanning ? "scanning" : "waiting"}>
                {scan.scanning
                  ? "Merging Normal, Pro, Ultimate & Max Performance profiles and evaluating Windows eligibility…"
                  : "Connect the Windows desktop service to load hardware eligibility and optimization actions."}
              </OptEmptyState>
            ) : visActive.length === 0 ? (
              <OptEmptyState kind={normViewMode === "ACTIONABLE" && pendingList.length === 0 ? "optimal" : "empty"}>
                {normViewMode === "ACTIONABLE" && pendingList.length === 0
                  ? "Everything is already optimized. No changes are necessary."
                  : normViewMode === "OPTIMIZED"
                    ? "No verified already-optimal operations reported yet."
                    : normViewMode === "INELIGIBLE"
                      ? "No ineligible or unsupported operations for this hardware configuration."
                      : "No operations match the active search or view filter."}
              </OptEmptyState>
            ) : (
              <OptGroupedList
                label="Apex optimizations"
                items={visActive}
                groupOf={(c) => (cat === "ALL" ? formatCategoryLabel(c.categoryName) : undefined)}
                render={(c) => {
                  const isActionable = c.eligibilityStatus === "ELIGIBLE" && c.isEligible && !c.isProtected && !c.isAlreadyOptimal;
                  const isOptimized = c.isAlreadyOptimal || c.eligibilityStatus === "ALREADY_OPTIMIZED";
                  const itemState = optItemState({
                    done: isOptimized,
                    ineligible: !isActionable && !isOptimized,
                    eligibilityState: c.eligibilityStatus,
                  });
                  return (
                    <OptItem
                      key={c.candidateId}
                      name={c.displayName}
                      purpose={c.exclusionExplanation || c.description || c.target}
                      risk={mapRiskLevel(c.risk)}
                      state={itemState}
                      selected={isActionable && sel.has(c.candidateId)}
                      onToggle={() => apexSel.toggle(c.candidateId)}
                      onDetails={() => setDetail(c)}
                    />
                  );
                }}
              />
            )}
          </Card>
        </OptMain>

        <OptAside>
          <OptCatalogSummary
            status={
              !connected
                ? { tone: "muted", label: "DISCONNECTED" }
                : scan.scanning
                  ? { tone: "warn", label: backendLoaded ? "REFRESHING" : "SCANNING", active: true }
                  : !backendLoaded
                    ? { tone: "muted", label: "AWAITING SCAN" }
                    : pendingList.length === 0
                      ? { tone: "pos", label: "OPTIMAL" }
                      : { tone: "info", label: `${pendingList.length} READY` }
            }
            total={{
              label: "Catalog items",
              value: value(candidates.length),
            }}
            counts={[
              { label: "Eligible", value: value(pendingList.length), tone: "cyan" },
              { label: "Already Optimized", value: value(optimizedList.length), tone: "success" },
              { label: "Protected", value: value(protectedList.length), tone: "warning" },
              { label: "Unsupported", value: value(unsupportedList.length), tone: "muted" },
              { label: "Ineligible", value: value(otherIneligibleList.length), tone: "muted" },
            ]}
            risk={
              backendLoaded
                ? {
                    safe: pendingList.filter((c) => {
                      const r = mapRiskLevel(c.risk);
                      return r === "SAFE" || r === "LOW";
                    }).length,
                    medium: pendingList.filter((c) => mapRiskLevel(c.risk) === "MEDIUM").length,
                    high: pendingList.filter((c) => mapRiskLevel(c.risk) === "HIGH").length,
                    label: "Eligible risk",
                  }
                : undefined
            }
          />
              {plan?.hardwareProfile && (
            <Card className="p-3.5 space-y-1.5 text-xs">
              <Label>SYSTEM CONTEXT</Label>
              <KV k="Strategy Engine" v={formatProfileTag(plan.selectedProfile)} />
              <KV
                k="CPU"
                v={
                  plan.hardwareProfile.physicalCores > 0
                    ? `${plan.hardwareProfile.cpuName} (${plan.hardwareProfile.physicalCores}C${plan.hardwareProfile.isHybridCpu && plan.hardwareProfile.pCoreCount > 0 ? ` ${plan.hardwareProfile.pCoreCount}P+${plan.hardwareProfile.eCoreCount}E` : ""}/${plan.hardwareProfile.logicalProcessors}T)`
                    : plan.hardwareProfile.cpuName || "Detected"
                }
              />
              <KV k="OS" v={`${plan.hardwareProfile.osName} (${plan.hardwareProfile.osBuild || "Live"})`} />
              <KV k="Privileges" v={plan.hardwareProfile.isAdministrator ? "Administrator" : "Standard User"} />
              <KV k="Power" v={plan.hardwareProfile.isOnAcPower ? "AC Power" : "Battery"} />
              <KV k="Duplicates collapsed" v={plan.deduplicatedCount} />
              {lastBatchId && (
                <div className="pt-2 border-t border-border/60">
                  <Btn
                    size="sm"
                    variant="ghost"
                    className="w-full justify-center"
                    loading={rollingBack}
                    onClick={handleRollbackLastBatch}
                  >
                    <RotateCcw className="h-3.5 w-3.5" />
                    Rollback Last APEX Batch
                  </Btn>
                </div>
              )}
            </Card>
          )}
        </OptAside>
      </OptWorkspace>

      {/* Transparency Details Modal */}
      <Modal
        open={Boolean(detail)}
        onClose={() => setDetail(null)}
        title={detail?.displayName ?? "Optimization details"}
        sub={detail?.candidateId}
        footer={<Btn onClick={() => setDetail(null)}>Close</Btn>}
      >
        {detail && (
          <div className="space-y-3 text-xs">
            <KV k="Description" v={detail.description || detail.displayName} />
            <KV k="Merged Profiles" v={detail.mergedFromProfiles.join(", ") || detail.originProfile} />
            <KV k="Action Mechanism" v={detail.actionType} mono />
            <KV k="Risk" v={<RiskBadge risk={mapRiskLevel(detail.risk)} />} />
            <KV k="Eligibility State" v={detail.eligibilityStatus} />
            <KV k="Restart Required" v={detail.requiresRestart ? "Yes (reboot recommended)" : "No"} />
            <KV k="Verification & Rollback" v={`${detail.verificationMode} · ${detail.rollbackStrategy}`} />
            <Details title="TECHNICAL TARGET LOCATION">
              <p className="font-mono text-[11px] break-all text-muted-foreground">
                ID: {detail.candidateId}
                <br />
                Target: {detail.target}
              </p>
            </Details>
            {detail.exclusionExplanation && (
              <div className="rounded-lg border border-warning/40 bg-warning/10 p-3 text-xs text-warning">
                {detail.exclusionExplanation}
              </div>
            )}
            <Cols cols="minmax(0, 1fr) minmax(0, 1fr)" gap={14} className="items-stretch">
              <div className="rounded-lg border border-border bg-window p-3">
                <Label>Current Windows State</Label>
                <div className="mt-1 font-mono text-xs text-muted-foreground">
                  {detail.currentValue || "Not set / Unknown"}
                </div>
              </div>
              <div className="rounded-lg border border-success/30 bg-window p-3">
                <Label className="text-success">Target Optimal Value</Label>
                <div className="mt-1 font-mono text-xs">
                  {detail.targetValueDisplay || String(detail.targetValue ?? "Optimized")}
                </div>
              </div>
            </Cols>
          </div>
        )}
      </Modal>

      {/* Shared Confirmation -> Backup -> Live OpProgress -> ExecutionResultPanel */}
      <RunModal
        open={runOpen}
        onClose={() => {
          setRunOpen(false);
          scan.refresh();
        }}
        profile="APEX Optimization"
        count={selectedItems.length}
        items={selectedItems.map((c) => ({
          id: c.candidateId,
          title: c.displayName,
          risk: mapRiskLevel(c.risk),
          restart: c.requiresRestart,
          category: c.categoryName || String(c.category),
          action: c.actionType,
          target: c.target,
        }))}
        apexOptions={{
          profile: plan?.selectedProfile ?? "MaximumPerformance",
          workloadFocus: plan?.workloadFocus ?? "Universal",
          isCustomSelection: isCustom,
          maxPasses: 1,
        }}
        onComplete={(sum) => {
          if (sum.realChanges > 0) {
            logV4(`APEX Optimization · ${formatProfileTag(plan?.selectedProfile ?? "MaximumPerformance")}`, `${sum.realChanges} change(s) applied and verified.`);
          }
          scan.refresh();
        }}
      />
    </div>
  );
}

// Keep unused-warning clean if formatProfileTag helper needed by callers
export { formatProfileTag };
