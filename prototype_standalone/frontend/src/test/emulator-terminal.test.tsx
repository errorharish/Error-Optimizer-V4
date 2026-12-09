import { describe, expect, it, vi, beforeEach } from "vitest";
import { render, screen, fireEvent, waitFor } from "@testing-library/react";
import { EmulatorDebloaterPage } from "@/components/eo/pages/EmulatorDebloaterPage";
import { sendHostRequest } from "@/lib/eo/hostRpc";
import { hasNativeBackend, useIsBackendConnected } from "@/lib/eo/nativeBridge";

vi.mock("@/lib/eo/hostRpc", () => ({
  sendHostRequest: vi.fn(),
  subscribeHostEvents: vi.fn(() => () => {}),
}));

vi.mock("@/lib/eo/nativeBridge", async () => {
  const actual = await vi.importActual<typeof import("@/lib/eo/nativeBridge")>("@/lib/eo/nativeBridge");
  return {
    ...actual,
    isDesktopApp: () => true,
    hasNativeBackend: vi.fn(() => true),
    useIsBackendConnected: vi.fn(() => true),
  };
});

describe("EmulatorDebloaterPage Live Activity Terminal", () => {
  beforeEach(() => {
    vi.mocked(hasNativeBackend).mockReturnValue(true);
    vi.mocked(useIsBackendConnected).mockReturnValue(true);
    vi.mocked(sendHostRequest).mockImplementation(async (action: string) => {
      if (action === "emulator-debloater:connect-scan") {
        return {
          success: true,
          connectionState: 2,
          connectionMessage: "Emulator installed at C:\\Program Files\\BlueStacks_msi5, ADB guest offline.",
          emulatorInstalled: true,
          emulatorRunning: false,
          adbServerRunning: true,
          deviceConnected: false,
          androidGuestReady: false,
          adbResolvedPath: "C:\\Program Files\\BlueStacks_msi5\\HD-Adb.exe",
          adbResolutionSource: "InstallDir",
          detectedEmulators: [],
          activeInstance: {
            emulatorKind: "MSI App Player 5",
            instanceId: "MSI App Player 5:Pie64",
            displayName: "MSI App Player",
            installDir: "C:\\Program Files\\BlueStacks_msi5",
          },
          connectedDevices: [],
          packages: [],
        };
      }
      if (action === "emulator-debloater:detect") {
        return {
          success: true,
          emulatorInstalled: true,
          adbServerRunning: true,
          deviceConnected: false,
          androidGuestReady: false,
          connectionMessage: "Refreshed detection check.",
          detectedEmulators: [],
          activeInstance: {
            emulatorKind: "MSI App Player 5",
            instanceId: "MSI App Player 5:Pie64",
            displayName: "MSI App Player",
          },
          connectedDevices: [],
          packages: [],
        };
      }
      return { entries: [] };
    });
  });

  it("renders genuine backend events in monospace terminal rows and supports Pause/Resume + Clear", async () => {
    render(<EmulatorDebloaterPage />);

    const logEl = await screen.findByRole("log", { name: /Backend activity terminal/i });
    await waitFor(() => {
      expect(logEl.textContent).toContain("[INFO]");
      expect(logEl.textContent).toContain("Emulator detected");
      expect(logEl.textContent).toContain("[SUCCESS]");
      expect(logEl.textContent).toContain("ADB binary resolved");
      expect(logEl.textContent).toContain("ADB server ready");
      expect(logEl.textContent).toContain("[WARNING]");
      expect(logEl.textContent).toContain("Android guest not connected");
    });

    // No card-style list items remain
    expect(document.querySelector(".eo-emd-ev")).toBeNull();
    expect(document.querySelectorAll(".eo-emd-term-row").length).toBeGreaterThanOrEqual(4);

    // Pause auto-scroll, trigger a real backend detect event, verify unread counter appears, then Resume
    const pauseBtn = screen.getByTestId("emd-term-pause");
    fireEvent.click(pauseBtn);
    expect(pauseBtn.getAttribute("aria-pressed")).toBe("true");
    expect(screen.getByText(/Auto-scroll paused/i)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: /Detect Emulator/i }));
    await waitFor(() => {
      expect(screen.getByText(/\+1 new event/i)).toBeTruthy();
    });

    // Resume resets unread pill
    fireEvent.click(pauseBtn);
    expect(pauseBtn.getAttribute("aria-pressed")).toBe("false");
    expect(screen.queryByText(/Auto-scroll paused/i)).toBeNull();

    // Clear resets terminal to clean empty state
    const clearBtn = screen.getByTestId("emd-term-clear");
    fireEvent.click(clearBtn);
    expect(screen.getByText(/Awaiting live emulator, ADB, and optimization backend events/i)).toBeTruthy();
  });

  it("removes Package Selection, Pro Tweaks (83), History & Recovery, Restore Disabled, and Backup JSON UI while preserving Download Config export", async () => {
    vi.mocked(sendHostRequest).mockImplementation(async (action: string) => {
      if (action === "emulator-debloater:connect-scan") {
        return {
          success: true,
          connectionState: 5,
          connectionMessage: "Android 11 guest booted and ready.",
          emulatorInstalled: true,
          emulatorRunning: true,
          adbServerRunning: true,
          deviceConnected: true,
          androidGuestReady: true,
          adbResolvedPath: "C:\\Program Files\\BlueStacks_msi5\\HD-Adb.exe",
          adbResolutionSource: "InstallDir",
          detectedEmulators: [
            {
              emulatorKind: "MSIAppPlayer5",
              instanceId: "msi-pie64",
              displayName: "MSI App Player 5",
              installDir: "C:\\Program Files\\BlueStacks_msi5",
              userDataDir: "C:\\ProgramData\\BlueStacks_msi5",
              adbEndpoint: "127.0.0.1:5555",
              deviceSerial: "127.0.0.1:5555",
              isRunning: true,
              processId: 9120,
              androidVersion: "11",
              identityVerified: true,
            },
          ],
          activeInstance: {
            emulatorKind: "MSIAppPlayer5",
            instanceId: "msi-pie64",
            displayName: "MSI App Player 5",
            installDir: "C:\\Program Files\\BlueStacks_msi5",
            userDataDir: "C:\\ProgramData\\BlueStacks_msi5",
            adbEndpoint: "127.0.0.1:5555",
            deviceSerial: "127.0.0.1:5555",
            isRunning: true,
            processId: 9120,
            androidVersion: "11",
            identityVerified: true,
          },
          connectedDevices: [
            { serial: "127.0.0.1:5555", state: "device", isOnline: true, product: "pie", model: "MSI", deviceName: "pie", transportId: "1", rawLine: "127.0.0.1:5555 device" },
          ],
          packages: [
            {
              packageId: "com.bluestacks.gamecenter",
              applicationName: "BlueStacks Game Center",
              safetyTier: 0,
              safetyTierLabel: "SafeToDisable",
              classificationReason: "Bloatware",
              category: "Bloatware",
              isEnabled: true,
              isSystemApp: true,
              isInstalledForUser0: true,
            },
            {
              packageId: "com.example.game",
              applicationName: "User Game",
              safetyTier: 1,
              safetyTierLabel: "ReviewRequired",
              classificationReason: "User app",
              category: "Game",
              isEnabled: true,
              isSystemApp: false,
              isInstalledForUser0: true,
            },
          ],
          totalCount: 2,
          safeToDisableCount: 1,
          reviewRequiredCount: 1,
          protectedCount: 0,
          disabledCount: 0,
          uninstalledCount: 0,
          userInstalledCount: 1,
          systemAppsCount: 1,
          lastScannedUtc: new Date().toISOString(),
        };
      }
      if (action === "emulator-debloater:perf-inspect") {
        return {
          success: true,
          instanceId: "msi-pie64",
          deviceSerial: "127.0.0.1:5555",
          adbExecutablePath: "C:\\Program Files\\BlueStacks_msi5\\HD-Adb.exe",
          message: "Inspected 3 tweaks",
          hasRootForProperties: false,
          totalCount: 3,
          appliedCount: 0,
          alreadyOptimalCount: 1,
          notAppliedCount: 1,
          unsupportedCount: 0,
          requiresPermissionCount: 1,
          compatibleCount: 2,
          tweaks: [
            {
              tweakId: "tweak_01_window_animation_scale",
              originalOrder: 1,
              key: "window_animation_scale",
              recommendedValue: "0",
              mechanism: 2,
              namespace: "global",
              category: "Animations",
              description: "Disable window animation",
              requiresRestart: false,
              reversible: true,
              compatibleWithGuest: true,
              compatibilityNote: "Already optimal",
              requiredPermission: "Standard ADB Shell",
              operationCommand: "adb shell settings put global window_animation_scale 0",
              rollbackCommand: "adb shell settings put global window_animation_scale 1.0",
              currentValue: "0.0",
              isUnset: false,
              status: 5,
              classificationLabel: "ALREADY_OPTIMAL",
              statusMessage: "Already at target value",
            },
            {
              tweakId: "tweak_02_transition_animation_scale",
              originalOrder: 2,
              key: "transition_animation_scale",
              recommendedValue: "0",
              mechanism: 2,
              namespace: "global",
              category: "Animations",
              description: "Disable transition animation",
              requiresRestart: false,
              reversible: true,
              compatibleWithGuest: true,
              compatibilityNote: "Applicable",
              requiredPermission: "Standard ADB Shell",
              operationCommand: "adb shell settings put global transition_animation_scale 0",
              rollbackCommand: "adb shell settings put global transition_animation_scale 1.0",
              currentValue: "1.0",
              isUnset: false,
              status: 0,
              classificationLabel: "APPLICABLE",
              statusMessage: "Pending",
            },
            {
              tweakId: "tweak_04_windowsmgr.max_events_per_sec",
              originalOrder: 4,
              key: "windowsmgr.max_events_per_sec",
              recommendedValue: "180",
              mechanism: 3,
              namespace: "prop",
              category: "Input",
              description: "Increase input events",
              requiresRestart: true,
              reversible: true,
              compatibleWithGuest: false,
              compatibilityNote: "Root required for setprop",
              requiredPermission: "Root (uid=0)",
              operationCommand: "adb shell setprop windowsmgr.max_events_per_sec 180",
              rollbackCommand: "",
              currentValue: "",
              isUnset: true,
              status: 6,
              eligibilityCategory: "INELIGIBLE_ROOT_REQUIRED",
              eligibilityCategoryName: "INELIGIBLE_ROOT_REQUIRED",
              classificationLabel: "REQUIRES_PERMISSION",
              statusMessage: "Root required",
            },
          ],
          guestCapability: {
            probed: true,
            shellIdentity: "uid=2000(shell)",
            isShellRoot: false,
            adbRootSupported: false,
            adbRootResponse: "Blocked: user build",
            suAvailable: false,
            suRootGranted: false,
            suResponse: "not found",
            rootAvailable: false,
            rootMethod: "None",
            rootStatusLabel: "Root Unavailable",
            buildType: "user",
            isDebuggable: false,
            androidVersion: "9",
            androidSdkLevel: 28,
            deviceManufacturer: "MSI",
            deviceModel: "MSI App Player",
            emulatorRootConfigSupported: true,
            emulatorRootConfigEnabled: false,
            optionalRootExplanation: "Optional guest root toggle available in emulator preferences.",
          },
          scannedAtUtc: new Date().toISOString(),
        };
      }
      if (action === "emulator-debloater:export-config") {
        return {
          success: true,
          cancelled: false,
          isCompleteBackup: true,
          instanceId: "msi-pie64",
          emulatorKind: "MSIAppPlayer5",
          outputZipPath: "C:\\Users\\test\\Documents\\ERROR_OPTIMIZER_Emulator_Config_20261206_020000.zip",
          fileName: "ERROR_OPTIMIZER_Emulator_Config_20261206_020000.zip",
          zipSizeBytes: 2048,
          exportedFilesCount: 4,
          skippedFilesCount: 0,
          redactedSecretsCount: 1,
          message: "Exported 4 emulator config file(s) to ERROR_OPTIMIZER_Emulator_Config_20261206_020000.zip (1 secret(s) sanitized).",
        };
      }
      return { entries: [] };
    });

    render(<EmulatorDebloaterPage />);

    // Page ends cleanly after compact equal-height optimization cards (no inline facts clutter or Package Selection UI)
    await waitFor(() => {
      expect(screen.getByText(/ONE-CLICK BULK DISABLE/i)).toBeTruthy();
      expect(screen.getByText(/ONE-CLICK BULK UNINSTALL/i)).toBeTruthy();
      expect(screen.getByText(/80\+ PRO PERFORMANCE TWEAKS/i)).toBeTruthy();
      expect(screen.getByRole("button", { name: /^Disable Bloatware$/i })).toBeTruthy();
      expect(screen.getByRole("button", { name: /^Uninstall Bloatware$/i })).toBeTruthy();
      expect(screen.getByRole("button", { name: /^Apply Performance Tweaks$/i })).toBeTruthy();
      expect(screen.getAllByText(/Root Unavailable/i).length).toBeGreaterThanOrEqual(1);
      expect(screen.getAllByText(/ADB Connected/i).length).toBeGreaterThanOrEqual(1);
      expect(screen.getAllByText(/Android Guest Ready/i).length).toBeGreaterThanOrEqual(1);
    });

    expect(document.querySelector(".eo-emd-act-facts")).toBeNull();
    expect(screen.queryByText(/Eligible packages/i)).toBeNull();
    expect(screen.queryByText(/Protected excluded/i)).toBeNull();
    expect(screen.queryByText(/Already disabled/i)).toBeNull();
    expect(screen.queryByText(/Already removed/i)).toBeNull();

    expect(screen.queryByText(/Package selection & protection/i)).toBeNull();
    expect(screen.queryByRole("table", { name: /Installed packages/i })).toBeNull();
    expect(screen.queryByPlaceholderText(/Search by app name or package ID/i)).toBeNull();
    expect(screen.queryByText("Safe Bloatware")).toBeNull();

    // Download Config button invokes backend export IPC and logs result in Live Activity
    const downloadBtn = await screen.findByRole("button", { name: /Download Config/i });
    expect((downloadBtn as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(downloadBtn);

    await waitFor(() => {
      expect(sendHostRequest).toHaveBeenCalledWith("emulator-debloater:export-config", { instanceId: "msi-pie64" }, 120000);
      const logEl = screen.getByRole("log", { name: /Backend activity terminal/i });
      expect(logEl.textContent).toContain("ERROR_OPTIMIZER_Emulator_Config_20261206_020000.zip");
      expect(logEl.textContent).toContain("4 exported, 0 skipped, 1 secret(s) sanitized");
    });

    // Confirm strict Phase 1 removal of Pro Tweaks (83), History & Recovery, Restore Disabled, and Backup JSON
    expect(screen.queryByRole("button", { name: /Pro Tweaks \(83\)/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /History & Recovery/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /Restore Disabled/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /Backup JSON/i })).toBeNull();
    expect(screen.queryByLabelText(/Emulator review panels/i)).toBeNull();
    expect(sendHostRequest).not.toHaveBeenCalledWith("emulator-debloater:history", undefined, expect.anything());
    expect(sendHostRequest).not.toHaveBeenCalledWith("emulator-debloater:perf-history", undefined, expect.anything());
  });
});
