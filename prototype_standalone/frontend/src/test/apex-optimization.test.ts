import { describe, it, expect } from "vitest";
import { normalizeApexPlan, normalizeApexHardwareProfile } from "../components/eo/pages/ApexOptimization";
import { normalizeBackendExecutionResult } from "../lib/eo/hostRpc";

describe("APEX Optimization Data Normalization & Contract Tests", () => {
  // Scenario 1: APEX returns a valid non-empty catalog
  it("Scenario 1: normalizes a valid non-empty plan and hardware profile correctly", () => {
    const raw = {
      planId: "plan-12345",
      workloadFocus: "Gaming",
      hardwareProfile: {
        cpuName: "AMD Ryzen 7 7800X3D",
        physicalCores: 8,
        logicalProcessors: 16,
        isAmdX3D: true,
        gpuName: "NVIDIA GeForce RTX 4080",
        vramGb: 16,
        totalRamGb: 32,
        hasNvmeStorage: true,
        isOnAcPower: true,
      },
      candidates: [
        {
          candidateId: "cpu-01",
          displayName: "X3D Cache Optimization",
          description: "Lock gaming thread affinity to 3D V-Cache CCD",
          category: 0,
          categoryName: "CpuScheduling",
          originProfile: "Apex",
          target: "CoreAffinity",
          actionType: "ProcessAffinity",
          risk: "Safe",
          isSelected: true,
          isEligible: true,
          isAlreadyOptimal: false,
          isProtected: false,
        },
      ],
      totalCandidates: 1,
      eligibleCount: 1,
      categoryCounts: {
        CpuScheduling: 1,
      },
    };

    const plan = normalizeApexPlan(raw);
    expect(plan).not.toBeNull();
    expect(plan?.planId).toBe("plan-12345");
    expect(plan?.workloadFocus).toBe("Gaming");
    expect(plan?.hardwareProfile.cpuName).toBe("AMD Ryzen 7 7800X3D");
    expect(plan?.hardwareProfile.isAmdX3D).toBe(true);
    expect(plan?.candidates).toHaveLength(1);
    expect(plan?.candidates[0]?.candidateId).toBe("cpu-01");
    expect(plan?.candidates[0]?.displayName).toBe("X3D Cache Optimization");
    expect(plan?.categoryCounts["CpuScheduling"]).toBe(1);
  });

  // Scenario 2: APEX returns an empty catalog
  it("Scenario 2: safely handles an empty catalog with 0 candidates", () => {
    const raw = {
      planId: "empty-plan",
      workloadFocus: "Universal",
      candidates: [],
      totalCandidates: 0,
      eligibleCount: 0,
      categoryCounts: {},
    };

    const plan = normalizeApexPlan(raw);
    expect(plan).not.toBeNull();
    expect(plan?.candidates).toEqual([]);
    expect(plan?.totalCandidates).toBe(0);
    expect(plan?.eligibleCount).toBe(0);
    expect(plan?.categoryCounts).toEqual({});
  });

  // Scenario 3: APEX returns a null optional collection
  it("Scenario 3: safely handles null optional collections without throwing", () => {
    const raw = {
      planId: "null-collections-plan",
      workloadFocus: "Universal",
      candidates: null,
      mergedProfileCounts: null,
      categoryCounts: null,
      hardwareProfile: null,
    };

    const plan = normalizeApexPlan(raw);
    expect(plan).not.toBeNull();
    expect(Array.isArray(plan?.candidates)).toBe(true);
    expect(plan?.candidates).toEqual([]);
    expect(typeof plan?.mergedProfileCounts).toBe("object");
    expect(typeof plan?.categoryCounts).toBe("object");
    expect(plan?.hardwareProfile.cpuName).toBe("Detecting CPU...");
  });

  // Scenario 4: APEX response is missing required collections entirely
  it("Scenario 4: provides fail-safe defaults when fields are completely missing", () => {
    const raw = {};
    const plan = normalizeApexPlan(raw);
    expect(plan).not.toBeNull();
    expect(plan?.planId).toBe("");
    expect(plan?.workloadFocus).toBe("Universal");
    expect(plan?.candidates).toEqual([]);
    expect(plan?.totalCandidates).toBe(0);
    expect(plan?.eligibleCount).toBe(0);
    expect(plan?.deduplicatedCount).toBe(0);
    expect(plan?.blockedBySafetyCount).toBe(0);
  });

  // Scenario 5: IPC request fails or returns non-object/null
  it("Scenario 5: returns null when raw input is null, undefined, or primitive", () => {
    expect(normalizeApexPlan(null)).toBeNull();
    expect(normalizeApexPlan(undefined)).toBeNull();
    expect(normalizeApexPlan("error string")).toBeNull();
    expect(normalizeApexPlan(12345)).toBeNull();
  });

  // Scenario 6: Hardware Profile normalization with PascalCase or camelCase
  it("Scenario 6: normalizes PascalCase and camelCase DTO properties interchangeably", () => {
    const pascalRaw = {
      CpuName: "Intel Core i9-14900K",
      PhysicalCores: 24,
      LogicalProcessors: 32,
      IsHybridCpu: true,
      PCoreCount: 8,
      ECoreCount: 16,
      GpuName: "NVIDIA GeForce RTX 4090",
      VramGb: 24,
      SupportsHags: true,
      TotalRamGb: 64,
      HasNvmeStorage: true,
      IsOnAcPower: true,
    };

    const hw = normalizeApexHardwareProfile(pascalRaw);
    expect(hw).not.toBeNull();
    expect(hw?.cpuName).toBe("Intel Core i9-14900K");
    expect(hw?.physicalCores).toBe(24);
    expect(hw?.logicalProcessors).toBe(32);
    expect(hw?.isHybridCpu).toBe(true);
    expect(hw?.pCoreCount).toBe(8);
    expect(hw?.eCoreCount).toBe(16);
    expect(hw?.gpuName).toBe("NVIDIA GeForce RTX 4090");
    expect(hw?.vramGb).toBe(24);
    expect(hw?.supportsHags).toBe(true);
    expect(hw?.totalRamGb).toBe(64);
    expect(hw?.hasNvmeStorage).toBe(true);
  });

  // Scenario 7: Candidate collection normalization protects against malformed entries
  it("Scenario 7: safely sanitizes malformed candidate entries", () => {
    const raw = {
      candidates: [
        {
          candidateId: "valid-1",
          displayName: "Valid Action",
          isSelected: true,
          isEligible: true,
        },
        {
          // Completely missing candidateId and displayName
          actionType: "SetRegistry",
          risk: "Safe",
        },
      ],
    };

    const plan = normalizeApexPlan(raw);
    expect(plan?.candidates).toHaveLength(2);
    expect(plan?.candidates[0]?.candidateId).toBe("valid-1");
    expect(plan?.candidates[0]?.displayName).toBe("Valid Action");
    expect(plan?.candidates[1]?.candidateId).toBe("");
    expect(plan?.candidates[1]?.displayName).toBe("");
  });

  // Scenario 8: Normalizes verified, already-optimized, skipped, and protected APEX operations for ExecutionResultPanel
  it("Scenario 8: normalizes real APEX execution outcomes for RunModal & ExecutionResultPanel", () => {
    const rawResult = {
      executionId: "exec-1",
      success: true,
      status: "COMPLETED",
      actionsPlanned: 4,
      actionsExecuted: 1,
      actionsVerified: 1,
      actionsAlreadyOptimal: 1,
      actionsSkipped: 1,
      actionsProtected: 1,
      operations: [
        {
          id: "APEX_CPU_TIMER_RESOLUTION",
          title: "High-Resolution Multimedia Timer (0.5ms)",
          status: "applied",
          outcome: "Verified",
          verified: true,
          verification: "Verified (Read-Back)",
        },
        {
          id: "APEX_NET_TCP_AUTOTUNING",
          title: "TCP Window Auto-Tuning",
          status: "already_optimized",
          outcome: "Already Optimized",
          alreadyOptimized: true,
        },
        {
          id: "APEX_STORAGE_DIRECTSTORAGE_BYPASSIO",
          title: "DirectStorage BypassIO",
          status: "skipped",
          outcome: "Skipped",
          skippedReason: "Requires NVMe controller",
        },
        {
          id: "APEX_REG_UNVERIFIED",
          title: "Unconfirmed Registry Write",
          status: "unverified",
          canonicalStatus: "UNVERIFIED",
          outcome: "Unverified",
          succeeded: false,
          verified: false,
          verification: "Read-back mismatch",
        },
      ],
    };

    const normalized = normalizeBackendExecutionResult(rawResult, "APEX Optimization", "APEX Optimization", [], 420);
    expect(normalized.operations).toHaveLength(4);
    expect(normalized.operations[0]?.status).toBe("succeeded");
    expect(normalized.operations[1]?.isAlreadyOptimized).toBe(true);
    expect(normalized.operations[2]?.status).toBe("skipped");
    expect(normalized.operations[3]?.status).toBe("unverified");
  });
});
