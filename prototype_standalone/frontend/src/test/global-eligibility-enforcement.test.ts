import { describe, expect, it } from "vitest";
import { normalizeOptimizationCatalog } from "../lib/eo/catalogContract";
import { parseRegistryScan } from "../lib/eo/registryScan";
import { normalizeApexPlan } from "../components/eo/pages/ApexOptimization";

describe("Global Eligibility Enforcement Contract", () => {
  it("keeps strictly ELIGIBLE items in eligibleItems and excludes AlreadyOptimal, Ineligible, Unsupported, Diagnostic, and Unknown", () => {
    const raw = {
      items: [
        { id: "opt.eligible", name: "Valid Latency Optimization", category: "CPU", risk: "LOW", eligibilityState: "ELIGIBLE" },
        { id: "opt.optimal", name: "Already Optimal Entry", category: "CPU", risk: "LOW", eligibilityState: "ALREADY_OPTIMAL" },
        { id: "opt.applied", name: "Already Applied Entry", category: "CPU", risk: "LOW", isApplied: true, eligibilityState: "ELIGIBLE" },
        { id: "opt.unsupported_hw", name: "X3D Cache Lock", category: "CPU", risk: "LOW", eligibilityState: "UNSUPPORTED_HARDWARE" },
        { id: "opt.unsupported_os", name: "OS Specific Feature", category: "SYSTEM", risk: "LOW", eligibilityState: "UNSUPPORTED_OS" },
        { id: "opt.protected", name: "Protected Security Service", category: "SECURITY", risk: "HIGH", eligibilityState: "PROTECTED_BY_POLICY" },
        { id: "opt.audit", name: "Read-Only Audit Check", category: "SYSTEM", risk: "SAFE", executionType: "READ_ONLY_AUDIT", eligibilityState: "READ_ONLY_AUDIT" },
        { id: "opt.req_admin", name: "Admin Required Entry", category: "SYSTEM", risk: "LOW", eligibilityState: "REQUIRES_ADMIN" },
        { id: "opt.deferred", name: "Deferred Entry", category: "SYSTEM", risk: "LOW", eligibilityState: "DEFERRED" },
        { id: "opt.unknown", name: "Unknown Unverified Entry", category: "SYSTEM", risk: "LOW", eligibilityState: "UNKNOWN" },
        { id: "opt.omitted", name: "Omitted State Fails Closed", category: "SYSTEM", risk: "LOW" },
      ],
    };

    const result = normalizeOptimizationCatalog(raw, "global-eligibility-test");
    expect(result.eligibleItems.map((i) => i.id)).toEqual(["opt.eligible"]);
    expect(result.alreadyOptimizedItems.map((i) => i.id)).toEqual(["opt.optimal", "opt.applied"]);
    expect(result.deferredItems.map((i) => i.id)).toEqual(["opt.deferred"]);
    expect(result.ineligibleItems.map((i) => i.id)).toEqual([
      "opt.unsupported_hw",
      "opt.unsupported_os",
      "opt.protected",
      "opt.audit",
      "opt.req_admin",
      "opt.unknown",
      "opt.omitted",
    ]);
    expect(result.items.every((i) => i.id === "opt.eligible" ? i.isSelectable : !i.isSelectable)).toBe(true);
  });

  it("fails closed in normalizeApexPlan when candidate eligibility metadata is omitted or protected/optimal", () => {
    const raw = {
      planId: "p1",
      candidates: [
        {
          candidateId: "apex.eligible",
          displayName: "Eligible Item",
          categoryName: "CpuScheduling",
          originProfile: "Pro",
          isEligible: true,
          isProtected: false,
          isAlreadyOptimal: false,
          eligibilityStatus: "ELIGIBLE",
        },
        {
          candidateId: "apex.omitted",
          displayName: "Missing Eligibility Metadata",
          categoryName: "CpuScheduling",
          originProfile: "Pro",
        },
        {
          candidateId: "apex.already",
          displayName: "Already Optimal Item",
          categoryName: "CpuScheduling",
          originProfile: "Pro",
          isEligible: true,
          isAlreadyOptimal: true,
        },
        {
          candidateId: "apex.protected",
          displayName: "Protected Safety Item",
          categoryName: "CpuScheduling",
          originProfile: "Pro",
          isEligible: true,
          isProtected: true,
        },
      ],
    };

    const plan = normalizeApexPlan(raw);
    expect(plan).not.toBeNull();
    const map = new Map(plan!.candidates.map((c) => [c.candidateId, c]));
    expect(map.get("apex.eligible")?.isEligible).toBe(true);
    expect(map.get("apex.eligible")?.eligibilityStatus).toBe("ELIGIBLE");
    expect(map.get("apex.omitted")?.isEligible).toBe(false);
    expect(map.get("apex.omitted")?.eligibilityStatus).toBe("UNKNOWN");
    expect(map.get("apex.already")?.isEligible).toBe(false);
    expect(map.get("apex.already")?.eligibilityStatus).toBe("ALREADY_OPTIMIZED");
    expect(map.get("apex.protected")?.isEligible).toBe(false);
    expect(map.get("apex.protected")?.eligibilityStatus).toBe("BLOCKED_BY_SAFETY");
  });

  it("excludes AlreadyConfigured and DiagnosticOnly GPU/RAM entries from parseRegistryScan eligible counts", () => {
    const scan = parseRegistryScan({
      items: [
        { id: "gpu.hags", displayName: "HAGS", isApplicable: true, canApply: true, status: "Recommended", riskLevel: "Low", restartRequired: true },
        { id: "gpu.done", displayName: "Already Optimal", isApplicable: true, canApply: false, status: "AlreadyConfigured", riskLevel: "Low", restartRequired: false },
        { id: "gpu.diag", displayName: "TDR Delay Diagnostic", isApplicable: true, canApply: false, status: "Recommended", riskLevel: "DiagnosticOnly", category: "Diagnostic", restartRequired: false },
        { id: "gpu.unsup", displayName: "AMD Only Feature", isApplicable: false, canApply: false, status: "NotApplicable", riskLevel: "Unsupported", restartRequired: false },
      ],
    });

    expect(scan.counts.total).toBe(4);
    expect(scan.counts.applicable).toBe(1);
    const byId = new Map(scan.items.map((i) => [i.id, i]));
    expect(byId.get("gpu.hags")?.canApply).toBe(true);
    expect(byId.get("gpu.done")?.alreadyOptimized).toBe(true);
    expect(byId.get("gpu.done")?.canApply).toBe(false);
    expect(byId.get("gpu.diag")?.diagnosticOnly).toBe(true);
    expect(byId.get("gpu.diag")?.canApply).toBe(false);
    expect(byId.get("gpu.unsup")?.applicable).toBe(false);
  });
});
