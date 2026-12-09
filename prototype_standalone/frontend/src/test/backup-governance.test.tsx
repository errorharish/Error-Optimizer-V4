import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { RunModal } from "@/components/eo/RunModal";
import { OptimizationModalHost } from "@/components/eo/OptimizationModalFrame";
import { normalizeBackupCapability } from "@/lib/eo/backupCapability";

const mockSendHostRequest = vi.fn();

vi.mock("@/lib/eo/nativeBridge", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/nativeBridge")>()),
  hasNativeBackend: () => true,
  isDesktopApp: () => true,
  useIsBackendConnected: () => true,
}));
vi.mock("@/lib/eo/hostRpc", async (orig) => ({
  ...(await orig<typeof import("@/lib/eo/hostRpc")>()),
  sendHostRequest: (...args: unknown[]) => mockSendHostRequest(...args),
  subscribeHostEvent: () => () => {},
}));

describe("Scenario 20: Intelligent Backup Confirmation Governance", () => {
  beforeEach(() => {
    mockSendHostRequest.mockReset();
  });

  it("normalizes PascalCase and camelCase backend DTOs accurately", () => {
    const dto = normalizeBackupCapability({
      SupportsBackup: true,
      BackupType: "InputUserHiveRegistry",
      BackupDescription: "Captures HKEY_USERS\\{SID}",
      RestoreSupported: true,
      VerificationMethod: "Sha256ReadBack",
      BackupLocation: "C:\\Vault\\Input",
      TotalSelectedCount: 3,
      BackupSupportedCount: 2,
    });
    expect(dto).not.toBeNull();
    expect(dto?.supportsBackup).toBe(true);
    expect(dto?.backupType).toBe("InputUserHiveRegistry");
    expect(dto?.backupLocation).toBe("C:\\Vault\\Input");
    expect(dto?.totalSelectedCount).toBe(3);
    expect(dto?.backupSupportedCount).toBe(2);
  });

  it("Case A: renders backup checkbox + real details when backend reports real backup support and verifies storage before execution", async () => {
    const executedRoutes: string[] = [];
    mockSendHostRequest.mockImplementation(async (action: string) => {
      executedRoutes.push(action);
      if (action === "backup:resolve-capabilities") {
        return {
          supportsBackup: true,
          backupType: "InputUserHiveRegistry",
          backupDescription: "Captures interactive user SID registry values.",
          restoreSupported: true,
          verificationMethod: "Sha256ReadBack",
          backupLocation: "C:\\ProgramData\\ErrorOptimizer\\Backups\\Input",
          backupStorageWritable: true,
          totalSelectedCount: 1,
          backupSupportedCount: 1,
        };
      }
      if (action === "backup:verify-storage") return { valid: true };
      if (action === "input:apply") {
        return { overallSuccess: true, appliedCount: 1, completedActions: [{ id: "mouse.accel.disable", title: "Disable Acceleration", status: "Verified" }] };
      }
      return null;
    });

    render(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={() => {}}
          profile="Input Latency"
          progressKey="input"
          count={1}
          items={[{ id: "mouse.accel.disable", title: "Disable Mouse Acceleration", risk: "SAFE" }]}
        />
      </>,
    );

    await waitFor(() => {
      expect(screen.getByText(/Create and verify a backup before optimization/i)).toBeInTheDocument();
    });
    expect(screen.getByText(/Captures interactive user SID registry values/i)).toBeInTheDocument();
    expect(screen.getByText(/Restore: Automatic rollback supported/i)).toBeInTheDocument();
    expect(screen.getByText(/Verification: Sha256ReadBack/i)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: /CONFIRM & OPTIMIZE/i }));
    await waitFor(() => {
      expect(executedRoutes).toContain("backup:verify-storage");
      expect(executedRoutes).toContain("input:apply");
    });
    expect(executedRoutes).not.toContain("backup:create");
  });

  it("Case B: hides entire backup section for Win32 uninstall / storage / permanent operations when backend reports SupportsBackup=false", async () => {
    const executedRoutes: string[] = [];
    mockSendHostRequest.mockImplementation(async (action: string) => {
      executedRoutes.push(action);
      if (action === "backup:resolve-capabilities") {
        return {
          supportsBackup: false,
          backupType: "None",
          backupDescription: "Runs the registered Windows uninstaller directly without creating an application backup.",
          restoreSupported: false,
          verificationMethod: "None",
          backupLocation: "",
          backupStorageWritable: false,
          totalSelectedCount: 1,
          backupSupportedCount: 0,
        };
      }
      if (action === "debloat:apps-uninstall") {
        return { overallSuccess: true, completedActions: [{ id: "win32.test", title: "Sample App", status: "Verified" }] };
      }
      return null;
    });

    render(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={() => {}}
          profile="Installed Applications"
          confirmTitle="Permanent Application Removal"
          progressKey="debloat"
          count={1}
          items={[{ id: "win32.test", title: "Sample App", risk: "HIGH" }]}
          emulatorRequest={{ route: "debloat:apps-uninstall", payload: { appKeys: ["win32.test"], confirmed: true } }}
        />
      </>,
    );

    await waitFor(() => {
      expect(screen.getByText(/Runs the registered Windows uninstaller directly/i)).toBeInTheDocument();
    });

    expect(screen.queryByText(/Create and verify/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Backup & Restore/i)).not.toBeInTheDocument();

    // High-risk ack is required before uninstalling
    fireEvent.click(screen.getByRole("checkbox"));
    fireEvent.click(screen.getByRole("button", { name: /CONFIRM & OPTIMIZE/i }));

    await waitFor(() => {
      expect(executedRoutes).toContain("debloat:apps-uninstall");
    });
    expect(executedRoutes).not.toContain("backup:create");
    expect(executedRoutes).not.toContain("backup:verify-storage");
  });

  it("Case C: aborts execution with BACKUP_FAILED when pre-flight backup verification fails and never calls execution route", async () => {
    const executedRoutes: string[] = [];
    mockSendHostRequest.mockImplementation(async (action: string) => {
      executedRoutes.push(action);
      if (action === "backup:resolve-capabilities") {
        return {
          supportsBackup: true,
          backupType: "PerOperationTransactions",
          backupDescription: "Captures registry values.",
          restoreSupported: true,
          verificationMethod: "Sha256ReadBack",
          backupLocation: "C:\\ProgramData\\ErrorOptimizer\\Backups",
          backupStorageWritable: false,
          totalSelectedCount: 1,
          backupSupportedCount: 1,
        };
      }
      if (action === "backup:verify-storage") {
        return { valid: false, reason: "Access denied writing backup vault." };
      }
      return null;
    });

    render(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={() => {}}
          profile="1-Click"
          progressKey="one-click"
          count={1}
          items={[{ id: "visual-tweaks", title: "Visual Responsiveness", risk: "SAFE" }]}
        />
      </>,
    );

    await waitFor(() => {
      expect(screen.getByText(/Create and verify a backup before optimization/i)).toBeInTheDocument();
    });

    fireEvent.click(screen.getByRole("button", { name: /CONFIRM & OPTIMIZE/i }));

    await waitFor(() => {
      expect(screen.getAllByText(/BACKUP_FAILED|Access denied writing backup vault/i).length).toBeGreaterThan(0);
    });
    expect(executedRoutes).toContain("backup:verify-storage");
    expect(executedRoutes).not.toContain("oneclick:execute");
  });

  it("Apex Mixed Batch: renders total, supported count, excluded count, supported IDs, and excluded IDs", async () => {
    mockSendHostRequest.mockImplementation(async (action: string) => {
      if (action === "backup:resolve-capabilities") {
        return {
          supportsBackup: true,
          backupType: "MultiOperationVault",
          backupDescription: "Captures registry & service states for supported items.",
          restoreSupported: true,
          verificationMethod: "Sha256ReadBack",
          backupLocation: "C:\\ProgramData\\ErrorOptimizer\\Backups",
          backupStorageWritable: true,
          totalSelectedCount: 3,
          backupSupportedCount: 2,
          backupUnsupportedCount: 1,
          supportedOperationIds: ["apex.reg.menu", "apex.svc.diag"],
          unsupportedOperationIds: ["apex.proc.prio"],
        };
      }
      return null;
    });

    render(
      <>
        <OptimizationModalHost />
        <RunModal
          open={true}
          onClose={() => {}}
          profile="APEX Optimization"
          progressKey="apex"
          count={3}
          items={[
            { id: "apex.reg.menu", title: "Menu Delay", risk: "SAFE", action: "SetRegistryValue", target: "HKCU\\Control Panel\\Desktop\\MenuShowDelay" },
            { id: "apex.svc.diag", title: "DiagTrack Service", risk: "LOW", action: "SetServiceStartup", target: "DiagTrack" },
            { id: "apex.proc.prio", title: "Process Priority", risk: "MEDIUM", action: "SetProcessPriority", target: "dwm.exe" },
          ]}
        />
      </>,
    );

    await waitFor(() => {
      expect(screen.getByText(/Total selected: 3/i)).toBeInTheDocument();
    });
    expect(screen.getByText(/Backup-supported: 2/i)).toBeInTheDocument();
    expect(screen.getByText(/Backup-excluded: 1/i)).toBeInTheDocument();
    expect(screen.getByText(/Supported IDs: apex\.reg\.menu, apex\.svc\.diag/i)).toBeInTheDocument();
    expect(screen.getByText(/Excluded IDs: apex\.proc\.prio/i)).toBeInTheDocument();
  });
});
