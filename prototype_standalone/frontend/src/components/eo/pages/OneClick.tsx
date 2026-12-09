// OneClickOptimizationView — dedicated full-page workflow.
import { runLabel } from "@/lib/eo/actionLabel";
import { useMemo, useState } from "react";
import { PremiumSelect } from "../dropdown";
import { CatalogFilterDropdown, normalizeFilterScope } from "../CatalogFilterDropdown";
import { useNavigate } from "@tanstack/react-router";
import { usePageScan } from "../usePageScan";
import { hasNativeBackend, isDesktopApp, useIsBackendConnected } from "@/lib/eo/nativeBridge";
import { useConnectionState } from "@/lib/eo/connectionStore";

import {
  BackLink,
  PageHeader,
  Badge,
  Btn,
  SelectionBar,
  Card,
  KV,
  Label,
  Modal,
  RiskBadge,
  OptToolbar,
  OptSearch,
  OptEmptyState,
  OptActionBar,
  OptAside,
  OptCatalogSummary,
  OptGroupedList,
  OptItem,
  OptMain,
  OptWorkspace,
  SectionTitle,
  optItemState,
  whyDisabled,
} from "../kit";
import { RunModal } from "../RunModal";
import { useOptimizeWorkflow } from "../useOptimizeWorkflow";
import { ONE_CLICK_ACTIONS, ONE_CLICK_GROUPS } from "@/lib/eo/data";
import { filterRecommendations } from "@/lib/eo/recommendations";

const PROTECTED = [
  "Windows core binaries",
  "Display & audio drivers",
  "Active foreground application",
  "Anti-cheat & game launchers",
  "Security software",
  "User files & logins",
];
/** "SYSTEM PERFORMANCE" → "System Performance" (catalog titles are stored upper-case). */
const titleCase = (s: string) =>
  s
    .toLowerCase()
    .replace(/(^|[\s/&(-])([a-z])/g, (_m, p: string, c: string) => p + c.toUpperCase());

export function OneClickPage() {
  const wf = useOptimizeWorkflow(1400);
  const { scan, sel, setSel, summary, selectedItems, lastRun } = wf;
  const navigate = useNavigate();
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState("ALL");
  const [scope, setScope] = useState("ACTIONABLE");
  const [detail, setDetail] = useState<string | null>(null);
  const [run, setRun] = useState(false);
  const [runningInBackground, setRunningInBackground] = useState(false);

  const d = ONE_CLICK_ACTIONS.find((a) => a.id === detail);

  // Analyze is this page's scan when the background service is connected.
  const pageScan = usePageScan(
    "one-click",
    () =>
      new Promise<void>((resolve) => {
        wf.analyze(resolve);
      }),
  );
  const connected = useIsBackendConnected();
  const connection = useConnectionState();
  const analyzed = wf.analyzed || pageScan.ready;

  const isDone = (id: string, title: string) => wf.getCategory(id, title) === "OPTIMIZED";
  const all = useMemo(
    () => filterRecommendations(category === "ALL" ? null : category, "All Optimizations", query),
    [category, query],
  );
  const doneList = analyzed ? ONE_CLICK_ACTIONS.filter((a) => wf.getCategory(a.id, a.title) === "OPTIMIZED") : [];
  const ineligibleList = analyzed ? ONE_CLICK_ACTIONS.filter((a) => wf.getCategory(a.id, a.title) === "INELIGIBLE") : [];
  const eligibleList = analyzed ? ONE_CLICK_ACTIONS.filter((a) => wf.getCategory(a.id, a.title) === "ELIGIBLE") : [];
  const normScope = normalizeFilterScope(scope);
  const visible = all.filter((a) => {
    const bucket = wf.getCategory(a.id, a.title);
    if (normScope === "ALL") return true;
    if (normScope === "OPTIMIZED") return bucket === "OPTIMIZED";
    if (normScope === "INELIGIBLE") return bucket === "INELIGIBLE";
    return bucket === "ELIGIBLE";
  });
  const allEligible = analyzed && sel.size === wf.moded.eligibleCount;
  const highSel = selectedItems.filter((i) => i.risk === "HIGH").length;
  const value = (n: number) => (analyzed ? n : "—");

  const actionReason = whyDisabled(
    [!analyzed, "Run the analysis first"],
    [scan.running, "Analysis in progress — wait for it to finish"],
    [!sel.size, "Select at least one optimization"],
  );
  const waitingText = connected
    ? "Press Refresh to analyze this PC and list its recommendations."
    : (isDesktopApp() && connection.message) ||
      "Connect the ERROR OPTIMIZER background service, then press Refresh to analyze this PC.";

  return (
    <div className="eo-tier eo-oc space-y-3">
      <PageHeader
        back={<BackLink onClick={() => navigate({ to: "/" })} />}
        title="1-Click Optimization"
        sub="Analyze, review, and apply safe improvements in one pass."
        scan={pageScan}
      />
      {runningInBackground && !run && (
        <Card className="flex flex-wrap items-center justify-between gap-2 border-cyan/35 bg-cyan/5 py-2.5">
          <div className="flex items-center gap-2 text-xs font-medium text-foreground">
            <span className="h-2 w-2 animate-pulse rounded-full bg-cyan" aria-hidden="true" />
            <span>1-Click Optimization is executing in the background via the desktop service.</span>
          </div>
          <Btn size="sm" variant="secondary" onClick={() => setRun(true)}>
            View progress
          </Btn>
        </Card>
      )}
      <OptWorkspace>
        <OptMain>
          <Card className="eo-opt-panel eo-opt-main">
            <SectionTitle
              title="Recommended optimizations"
              badge={
                analyzed ? (
                  <span className="eo-opt-count tabular-nums">{visible.length}</span>
                ) : undefined
              }
            />
            <OptToolbar
              search={
                <OptSearch label="Search recommendations" value={query} onChange={setQuery} />
              }
              filters={
                <>
                  <div className="eo-opt-filter eo-opt-filter-sm">
                    <PremiumSelect
                      label="1-Click category"
                      value={category}
                      onChange={setCategory}
                      options={[
                        { value: "ALL", label: "All categories" },
                        ...ONE_CLICK_GROUPS.map((g) => ({ value: g.key, label: titleCase(g.key) })),
                      ]}
                    />
                  </div>
                  <div className="eo-opt-filter">
                    <CatalogFilterDropdown
                      value={scope}
                      onChange={setScope}
                      counts={{
                        actionable: eligibleList.length,
                        optimized: doneList.length,
                        ineligible: ineligibleList.length,
                        all: analyzed ? ONE_CLICK_ACTIONS.length : 0,
                      }}
                    />
                  </div>
                </>
              }
            />
            <OptActionBar
              selection={
                <SelectionBar
                  count={analyzed ? sel.size : 0}
                  total={analyzed ? wf.moded.eligibleCount : 0}
                  onAll={wf.selectRecommended}
                  onClear={() => setSel(new Set())}
                  autoLabel="RECOMMENDED"
                  moded={wf.moded}
                  title="1-CLICK OPTIMIZATION"
                />
              }
              summary={
                analyzed ? (
                  <>
                    <span
                      className={
                        allEligible ? "font-semibold text-success" : "font-semibold text-cyan"
                      }
                    >
                      {allEligible ? "Eligible optimizations only" : "Custom selection only"}
                    </span>
                    {summary.restart > 0 && (
                      <span className="font-semibold text-warning">
                        {" "}
                        · {summary.restart} requires restart
                      </span>
                    )}
                    {highSel > 0 && (
                      <span className="font-semibold text-warning">
                        {" "}
                        · {highSel} high-risk — review before applying
                      </span>
                    )}
                  </>
                ) : undefined
              }
              action={
                <Btn
                  variant="primary"
                  disabled={!runningInBackground && Boolean(actionReason)}
                  disabledReason={!runningInBackground ? actionReason : undefined}
                  onClick={() => setRun(true)}
                >
                  {runningInBackground ? "View live progress" : runLabel("1-Click")}
                </Btn>
              }
            />
            {scan.running ? (
              <OptEmptyState kind="scanning">
                Analyzing hardware and Windows configuration…
              </OptEmptyState>
            ) : !analyzed ? (
              <OptEmptyState kind="waiting">{waitingText}</OptEmptyState>
            ) : !visible.length ? (
              <OptEmptyState
                kind={normScope === "ACTIONABLE" && eligibleList.length === 0 ? "optimal" : "empty"}
              >
                {normScope === "ACTIONABLE" && eligibleList.length === 0
                  ? "Everything is already optimized. No changes are necessary."
                  : "No recommendations match this search or filter."}
              </OptEmptyState>
            ) : (
              <OptGroupedList
                label="1-Click recommendations"
                items={visible}
                groupOf={(a) => (category === "ALL" ? titleCase(a.group) : undefined)}
                render={(a) => {
                  const bucket = wf.getCategory(a.id, a.title);
                  return (
                    <OptItem
                      key={a.id}
                      name={titleCase(a.title)}
                      purpose={a.restart ? `Requires restart · ${a.desc}` : a.desc}
                      risk={a.risk || "LOW"}
                      state={optItemState({
                        done: bucket === "OPTIMIZED",
                        ineligible: bucket === "INELIGIBLE",
                        eligibilityState: wf.getStatus(a.id, a.title) ?? undefined,
                      })}
                      selected={bucket === "ELIGIBLE" && sel.has(a.id)}
                      onToggle={() => wf.toggle(a.id)}
                      onDetails={() => setDetail(a.id)}
                    />
                  );
                }}
              />
            )}
          </Card>
          {lastRun && (
            <Card>
              <SectionTitle
                title={`Last run · ${lastRun.at}`}
                right={
                  <Btn size="sm" variant="quiet" onClick={wf.dismissRun}>
                    Dismiss
                  </Btn>
                }
              />
              <KV k="Selected" v={lastRun.selected} />
              <KV k="Operations" v={lastRun.operationCount} />
              <KV k="Changes applied" v={lastRun.realChanges} />
              <KV k="Restart noted" v={lastRun.restartNoted} />
              <p className="mt-2 text-xs text-muted-foreground">
                Included: {lastRun.titles.join(" · ")}
              </p>
            </Card>
          )}
        </OptMain>
        <OptAside>
          <OptCatalogSummary
            status={
              !connected && !analyzed
                ? { tone: "muted", label: "DISCONNECTED" }
                : scan.running
                  ? { tone: "warn", label: "SCANNING", active: true }
                  : !analyzed
                    ? { tone: "muted", label: "AWAITING SCAN" }
                    : eligibleList.length === 0
                      ? { tone: "pos", label: "OPTIMAL" }
                      : { tone: "info", label: `${eligibleList.length} READY` }
            }
            total={{ label: "Recommendations", value: value(ONE_CLICK_ACTIONS.length) }}
            counts={[
              { label: "Eligible", value: value(eligibleList.length), tone: "cyan" },
              { label: allEligible ? "Selected" : "Custom selected", value: value(sel.size) },
              { label: "Optimized", value: value(doneList.length), tone: "success" },
              { label: "Ineligible", value: value(ineligibleList.length) },
            ]}
            risk={
              analyzed
                ? {
                    safe: eligibleList.filter(
                      (a) => a.risk === "SAFE" || a.risk === "LOW" || !a.risk,
                    ).length,
                    medium: eligibleList.filter((a) => a.risk === "MEDIUM").length,
                    high: eligibleList.filter((a) => a.risk === "HIGH").length,
                    label: "Eligible risk",
                  }
                : undefined
            }
          >
            <p className="mt-2 text-xs text-muted-foreground">Protected: {PROTECTED.join(" · ")}</p>
          </OptCatalogSummary>
        </OptAside>
      </OptWorkspace>

      <Modal
        open={!!d}
        onClose={() => setDetail(null)}
        title={d?.title ?? ""}
        sub="Optimization details"
        footer={
          d &&
          (() => {
            const dStatus = wf.getStatus(d.id, d.title);
            const dDone = dStatus === "AlreadyCompleted" || dStatus === "Verified";
            const dAdmin = dStatus === "RequiresAdmin";
            const dSel = sel.has(d.id);
            const dTone = dDone ? "success" : dAdmin ? "warning" : dSel ? "cyan" : "muted";
            const dLabel = dDone
              ? "ALREADY OPTIMAL"
              : dAdmin
                ? "REQUIRES ADMIN"
                : dSel
                  ? "SELECTED — READY"
                  : "UNSELECTED";
            return (
              <div className="flex w-full items-center justify-between">
                <Badge tone={dTone} className="text-[10px] font-bold">
                  {dLabel}
                </Badge>
                <Btn variant="primary" onClick={() => setDetail(null)}>
                  Close
                </Btn>
              </div>
            );
          })()
        }
      >
        {d && (
          <div className="space-y-4">
            <p className="text-[12.5px] text-muted-foreground">{d.desc}</p>
            <div>
              <Label as="h3" className="mb-1 text-cyan">
                ANALYSIS & TARGET STATE
              </Label>
              <KV k="Why recommended:" v={d.why} />
              <KV k="Current state:" v={wf.getStateLabel(d.id, d.title)} />
              <KV k="Target configuration:" v="Optimized" />
            </div>
            <div>
              <Label as="h3" className="mb-1 text-cyan">
                SAFETY, VERIFICATION & RESTORE
              </Label>
              <KV k="Safety & Risk:" v={<RiskBadge risk={d?.risk || "LOW"} />} />
              <KV k="Safety notes:" v={d.safety} />
              <KV k="Restart requirement:" v={d.restart ? "Required" : "Not required"} />
              <KV k="Verification method:" v="Verified readback" />
              <KV k="Rollback capability:" v="Transactional rollback per operation" />
            </div>
          </div>
        )}
      </Modal>

      <RunModal
        open={run}
        onClose={() => {
          setRun(false);
          if (!runningInBackground) {
            pageScan.refresh();
          }
        }}
        profile="1-Click"
        progressKey="one-click"
        count={sel.size}
        items={selectedItems.map((i) => ({ ...i, category: i.group }))}
        onExecutionRunningChange={setRunningInBackground}
        onComplete={(sum) => {
          wf.complete(sum);
          pageScan.refresh();
        }}
      />
    </div>
  );
}
