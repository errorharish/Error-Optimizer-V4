import { afterEach, describe, expect, it, vi } from "vitest";
import { renderHook, act } from "@testing-library/react";
import { createWorkloadBackend } from "@/lib/eo/workload/backend";
import { autoOptimize, useAutoOptimize } from "@/components/eo/autoOptimizeStore";
import { APEX_PROFILE_IDS, TIERS } from "@/lib/eo/data";

describe("Production desktop mode guards", () => {
  const originalChrome = Reflect.get(window, "chrome");

  afterEach(() => {
    if (originalChrome === undefined) {
      Reflect.deleteProperty(window, "chrome");
    } else {
      Reflect.set(window, "chrome", originalChrome);
    }
    vi.restoreAllMocks();
  });

  it("never falls back to SimulatedWorkloadBackend when running inside WebView2 without an active handshake", async () => {
    Reflect.set(window, "chrome", {
      webview: {
        postMessage: vi.fn(),
      },
    });

    const backend = createWorkloadBackend();
    expect(backend.mode).toBe("NATIVE");
    expect(await backend.discoverInstalledApps()).toEqual([]);
    await expect(
      backend.launch({
        id: "test-app",
        name: "Test App",
        exe: "test.exe",
        path: "C:\\Games\\test.exe",
        category: "GAMES",
        source: "REGISTRY",
      }),
    ).rejects.toThrow(/disconnected/i);
  });

  it("preserves SimulatedWorkloadBackend when running in standalone browser preview", () => {
    Reflect.deleteProperty(window, "chrome");
    const backend = createWorkloadBackend();
    expect(backend.mode).toBe("SIMULATED");
  });

  it("disables prototype browser/lifecycle simulation helpers inside WebView2 desktop mode", () => {
    Reflect.set(window, "chrome", {
      webview: {
        postMessage: vi.fn(),
      },
    });

    const { result } = renderHook(() => useAutoOptimize());
    const beforeBrowsers = result.current.openBrowsers;
    const beforePower = result.current.power;

    act(() => {
      autoOptimize.setOpenBrowsers(["chrome.exe", "firefox.exe"]);
      autoOptimize.simulateClose();
      autoOptimize.simulateWindowsStartup();
      autoOptimize.simulateShutdown();
      autoOptimize.simulateLaunch();
    });

    expect(result.current.openBrowsers).toEqual(beforeBrowsers);
    expect(result.current.power).toBe(beforePower);
  });

  it("unifies the four optimization profiles under APEX without standalone tier duplicates", () => {
    expect(APEX_PROFILE_IDS).toEqual(["Normal", "Pro", "Ultimate", "MaximumPerformance"]);
    expect(TIERS["normal"]).toBeUndefined();
    expect(TIERS["pro"]).toBeUndefined();
    expect(TIERS["ultimate"]).toBeUndefined();
    expect(TIERS["max-performance"]).toBeUndefined();
    expect(TIERS["debloat"]).toBeDefined();
    expect(TIERS["bios-safe"]).toBeDefined();
  });
});
