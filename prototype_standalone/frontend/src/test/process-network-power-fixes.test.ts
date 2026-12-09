import { describe, it, expect } from "vitest";
import { normalizeComponent, normalizeProcessKillerStatus } from "@/lib/eo/aiOptimizationNormalizer";
import { deriveIntelState } from "@/components/eo/AiProcessKillerPanel";
import { normalizeNetworkTargetState, networkStateBadgeTone } from "@/components/eo/pages/ManagerPages";

describe("Network state normalization & tone mapping", () => {
  it("preserves all 7 canonical states without flattening failures into OPTIMIZED or PENDING", () => {
    expect(normalizeNetworkTargetState("OPTIMIZED")).toBe("OPTIMIZED");
    expect(normalizeNetworkTargetState("ALREADY_OPTIMAL")).toBe("ALREADY_OPTIMAL");
    expect(normalizeNetworkTargetState("READY")).toBe("READY");
    expect(normalizeNetworkTargetState("PENDING")).toBe("PENDING");
    expect(normalizeNetworkTargetState("FAILED")).toBe("FAILED");
    expect(normalizeNetworkTargetState("REQUIRES_ADMIN")).toBe("REQUIRES_ADMIN");
    expect(normalizeNetworkTargetState("PENDING", { supported: false })).toBe("UNSUPPORTED");
    expect(normalizeNetworkTargetState("NOT APPLICABLE")).toBe("UNSUPPORTED");

    expect(networkStateBadgeTone("OPTIMIZED")).toBe("success");
    expect(networkStateBadgeTone("ALREADY_OPTIMAL")).toBe("success");
    expect(networkStateBadgeTone("READY")).toBe("cyan");
    expect(networkStateBadgeTone("PENDING")).toBe("muted");
    expect(networkStateBadgeTone("FAILED")).toBe("danger");
    expect(networkStateBadgeTone("REQUIRES_ADMIN")).toBe("danger");
    expect(networkStateBadgeTone("UNSUPPORTED")).toBe("warning");
  });
});

describe("AI Process Killer 15-category canonical taxonomy mapping", () => {
  const mkComp = (canonicalCategory: string, extra?: Record<string, unknown>) =>
    normalizeComponent({
      Id: `id:${canonicalCategory}`,
      Name: "TestComponent",
      DisplayName: "TestComponent",
      Type: "StartupEntry",
      AppId: "TestApp",
      Classification: "Unknown",
      CanonicalCategory: canonicalCategory,
      CurrentRunningState: "Stopped",
      CurrentStartupType: "Automatic",
      OriginalStartupType: "Automatic",
      ...extra,
    });

  it("maps protected system, vendor drivers, licensing, active user apps, startup candidates, and unknown review cleanly", () => {
    for (const cat of [
      "WINDOWS_CRITICAL",
      "MICROSOFT_SYSTEM",
      "INTEL_DRIVER_OR_SERVICE",
      "AMD_DRIVER_OR_SERVICE",
      "NVIDIA_DRIVER_OR_SERVICE",
      "HARDWARE_DRIVER",
      "SECURITY_PROTECTED",
      "THIRD_PARTY_AUTO_START",
      "THIRD_PARTY_SERVICE",
    ]) {
      expect(deriveIntelState(mkComp(cat))).toBe("Protected");
    }

    for (const cat of [
      "USER_ACTIVE_APPLICATION",
      "USER_MINIMIZED_APPLICATION",
      "USER_TRAY_APPLICATION",
      "ACTIVE_BACKGROUND_TASK",
    ]) {
      expect(deriveIntelState(mkComp(cat))).toBe("Active");
    }

    expect(deriveIntelState(mkComp("UNWANTED_AUTO_START_CANDIDATE"))).toBe("Unwanted Background");
    expect(deriveIntelState(mkComp("UNKNOWN_NEEDS_REVIEW"))).toBe("Unknown");
  });

  it("normalizes startup governance fields from backend status payload", () => {
    const status = normalizeProcessKillerStatus({
      IsEnabled: true,
      ManagedApplications: [
        {
          Id: "UltraViewer",
          DisplayName: "UltraViewer",
          Components: [
            {
              Id: "svc:UltraViewService",
              Name: "UltraViewService",
              DisplayName: "UltraViewer Service",
              Type: "WindowsService",
              Classification: "Inactive",
              CanonicalCategory: "UNWANTED_AUTO_START_CANDIDATE",
              StartupOrigin: "Windows Service (Automatic)",
              IsProtected: false,
              CanRestore: true,
            },
          ],
        },
      ],
    });
    const comp = status.managedApplications[0]?.components[0];
    expect(comp?.canonicalCategory).toBe("UNWANTED_AUTO_START_CANDIDATE");
    expect(comp?.startupOrigin).toBe("Windows Service (Automatic)");
    expect(comp?.isProtected).toBe(false);
    expect(comp?.canRestore).toBe(true);
  });

  it("preserves publisher, protectionReason, and recommendedAction metadata for third-party services", () => {
    const comp = normalizeComponent({
      Id: "svc:Red Giant Service",
      Name: "Red Giant Service",
      DisplayName: "Red Giant Service",
      Type: "WindowsService",
      AppId: "Maxon Computer GmbH",
      Publisher: "Maxon Computer GmbH",
      ExecutablePath: "C:\\Program Files\\Red Giant\\Services\\Red Giant Service.exe",
      Classification: "Inactive",
      CanonicalCategory: "UNWANTED_AUTO_START_CANDIDATE",
      CurrentRunningState: "Running",
      CurrentStartupType: "Automatic",
      OriginalStartupType: "Automatic",
      ClassificationReason: "Closed-app third-party common service safe to set Manual.",
      ProtectionReason: "Safe when Maxon / Red Giant / creative host apps are closed.",
      RecommendedAction: "Stop Service & Set Manual",
      IsProtected: false,
      CanRestore: true,
    });
    expect(comp.publisher).toBe("Maxon Computer GmbH");
    expect(comp.protectionReason).toBe("Safe when Maxon / Red Giant / creative host apps are closed.");
    expect(comp.recommendedAction).toBe("Stop Service & Set Manual");
  });

  it("normalizes global startup governance telemetry, newly discovered badges, signature state, and reconciliation status", () => {
    const status = normalizeProcessKillerStatus({
      IsEnabled: true,
      TotalStartupEntriesDiscovered: 18,
      ThirdPartyStartupEntriesCount: 9,
      EligibleGovernanceCandidatesCount: 4,
      ProtectedStartupEntriesCount: 11,
      UnknownStartupEntriesCount: 2,
      NewlyDiscoveredStartupCount: 1,
      DeferredActiveAppsCount: 1,
      GovernedStartupSuccessCount: 3,
      GovernedStartupFailureCount: 0,
      LastReconciliationUtc: "2026-12-05T19:00:00Z",
      NextReconciliationStatus: "Event-driven watch · next fallback check in 30s",
      EventWatcherActive: true,
      ManagedApplications: [
        {
          Id: "AcmeApp",
          DisplayName: "Acme App",
          Publisher: "Acme Inc.",
          Components: [
            {
              Id: "RegistryRun:HKCU\\Run|AcmeHelper",
              Name: "AcmeHelper",
              DisplayName: "AcmeHelper",
              Type: "StartupEntry",
              CanonicalCategory: "UNWANTED_AUTO_START_CANDIDATE",
              IsNewlyDiscovered: true,
              GovernanceState: "GovernedDisabled",
              IsSignatureValid: true,
              SignerSubject: "Acme Inc.",
              IsProtected: false,
              CanRestore: true,
            },
          ],
        },
      ],
    });

    expect(status.totalStartupEntriesDiscovered).toBe(18);
    expect(status.thirdPartyStartupEntriesCount).toBe(9);
    expect(status.eligibleGovernanceCandidatesCount).toBe(4);
    expect(status.protectedStartupEntriesCount).toBe(11);
    expect(status.unknownStartupEntriesCount).toBe(2);
    expect(status.newlyDiscoveredStartupCount).toBe(1);
    expect(status.deferredActiveAppsCount).toBe(1);
    expect(status.governedStartupSuccessCount).toBe(3);
    expect(status.governedStartupFailureCount).toBe(0);
    expect(status.eventWatcherActive).toBe(true);
    expect(status.nextReconciliationStatus).toContain("Event-driven");

    const comp = status.managedApplications[0]?.components[0];
    expect(comp?.isNewlyDiscovered).toBe(true);
    expect(comp?.governanceState).toBe("GovernedDisabled");
    expect(comp?.isSignatureValid).toBe(true);
    expect(comp?.signerSubject).toBe("Acme Inc.");
  });
});
