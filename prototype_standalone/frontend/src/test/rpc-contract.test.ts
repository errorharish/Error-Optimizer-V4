import fs from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";

describe("Frontend-to-Backend RPC contract", () => {
  it("maps every OP_COMMAND_MAP command in engine.tsx to a registered OperationsBridgeHandler case", () => {
    const enginePath = path.resolve(__dirname, "../components/optimizer/engine.tsx");
    const handlerPath = path.resolve(
      __dirname,
      "../../../host/Services/OperationsBridgeHandler.cs",
    );

    const engineSource = fs.readFileSync(enginePath, "utf8");
    const handlerSource = fs.readFileSync(handlerPath, "utf8");

    const mappedCommands = Array.from(engineSource.matchAll(/command:\s*"([^"]+)"/g)).map(
      (m) => m[1]!,
    );
    const handlerCases = new Set(
      Array.from(handlerSource.matchAll(/case\s+"([^"]+)"\s*:/g)).map((m) => m[1]!),
    );

    expect(mappedCommands.length).toBeGreaterThan(30);
    const missing = mappedCommands.filter((cmd) => !handlerCases.has(cmd));
    expect(missing).toEqual([]);
  });

  it("uses valid StorageCleanerEngine category IDs in OP_COMMAND_MAP", () => {
    const enginePath = path.resolve(__dirname, "../components/optimizer/engine.tsx");
    const cleanerPath = path.resolve(
      __dirname,
      "../../../../src/BiosOptimizer.Core/Implementations/Cleaners/StorageCleanerEngine.cs",
    );

    const engineSource = fs.readFileSync(enginePath, "utf8");
    const cleanerSource = fs.readFileSync(cleanerPath, "utf8");
    const validIds = new Set(
      Array.from(cleanerSource.matchAll(/Id\s*=\s*"([^"]+)"/g)).map((m) => m[1]!),
    );

    for (const m of engineSource.matchAll(/command:\s*"storage:run-cleanup"[^}]*categoryIds:\s*\[([^\]]+)\]/g)) {
      const ids = Array.from(m[1]!.matchAll(/"([^"]+)"/g)).map((x) => x[1]!);
      expect(ids.length).toBeGreaterThan(0);
      for (const id of ids) {
        expect(validIds.has(id)).toBe(true);
      }
    }
    expect(engineSource).not.toContain('categories: ["memory"]');
    expect(engineSource).not.toContain('categories: ["temp"]');
    expect(engineSource).not.toContain('categories: ["cache"]');
  });

  it("uses valid AutoOptimizeTaskIds and avoids missing auto:resume / legacy toggle commands", () => {
    const autoConfigSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/auto-config.tsx"),
      "utf8",
    );
    const dashboardSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/dashboard.tsx"),
      "utf8",
    );
    const advancedSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/advanced.tsx"),
      "utf8",
    );
    const engineSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/engine.tsx"),
      "utf8",
    );
    const modelsSource = fs.readFileSync(
      path.resolve(
        __dirname,
        "../../../../src/BiosOptimizer.Core/Implementations/Automation/AutoOptimizeModels.cs",
      ),
      "utf8",
    );
    const toolsSource = fs.readFileSync(
      path.resolve(
        __dirname,
        "../../../../src/BiosOptimizer.Core/Implementations/Tools/SystemToolsOrchestrator.cs",
      ),
      "utf8",
    );

    const validTaskIds = new Set(
      Array.from(modelsSource.matchAll(/public const string \w+ = "([^"]+)";/g)).map((m) => m[1]!),
    );
    const taskMapMatch = autoConfigSource.match(/const TASK_TO_ID[^=]*=\s*\{([\s\S]*?)\};/);
    expect(taskMapMatch).not.toBeNull();
    const mappedTaskIds = Array.from(taskMapMatch![1]!.matchAll(/:\s*"([^"]+)"/g)).map((m) => m[1]!);
    expect(mappedTaskIds.length).toBe(3);
    for (const id of mappedTaskIds) {
      expect(validTaskIds.has(id)).toBe(true);
    }

    expect(dashboardSource).not.toContain('"auto:resume"');
    expect(dashboardSource).toContain('"auto:pause"');
    expect(advancedSource).not.toContain('"global-config:toggle-auto-opt"');

    expect(engineSource).toContain('toolId: "standby-memory"');
    expect(engineSource).not.toContain('toolId: "Clean Standby Memory"');
    expect(toolsSource).toContain('"standby-memory"');
  });

  it("enforces desktop WebView2 swipe lock and StorageModels DTO parity", () => {
    const mainWindowSource = fs.readFileSync(
      path.resolve(__dirname, "../../../host/MainWindow.xaml.cs"),
      "utf8",
    );
    const storageSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/storage.tsx"),
      "utf8",
    );
    const explorerSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/file-explorer.tsx"),
      "utf8",
    );
    const modelsSource = fs.readFileSync(
      path.resolve(
        __dirname,
        "../../../../src/BiosOptimizer.Core/Implementations/Storage/StorageModels.cs",
      ),
      "utf8",
    );

    expect(mainWindowSource).toContain("core.Settings.IsSwipeNavigationEnabled = false;");
    expect(mainWindowSource).toContain("AppWebView.AllowExternalDrop = false;");
    expect(mainWindowSource).toContain("e.button === 3 || e.button === 4");
    expect(storageSource).toContain('"storage:scan-cleanup"');
    expect(storageSource).toContain("volumeLabel");
    expect(modelsSource).toContain("public string VolumeLabel");

    expect(explorerSource).toContain("fullPath");
    expect(explorerSource).toContain("fileName");
    expect(explorerSource).toContain("driveLetter");
    expect(modelsSource).toContain("public string FullPath");
    expect(modelsSource).toContain("public string FileName");
    expect(modelsSource).toContain("public string DriveLetter");
  });

  it("uses CamelCaseJsonOptions in NamedPipeServer.GetStorage and unwraps object/array scan responses in storage.tsx", () => {
    const pipeServer = fs.readFileSync(
      path.resolve(__dirname, "../../../../src/BiosOptimizer.Service/NamedPipeServer.cs"),
      "utf8",
    );
    const storageSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/storage.tsx"),
      "utf8",
    );
    const explorerSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/file-explorer.tsx"),
      "utf8",
    );

    expect(pipeServer).toContain("JsonSerializer.Serialize(drives, CamelCaseJsonOptions)");
    expect(pipeServer).toContain('TryGetProperty("drive", out dl)');
    expect(pipeServer).toContain('TryGetProperty("minSizeMb", out ms)');
    expect(storageSource).toContain("normalizeDriveRow");
    expect(storageSource).toContain('rawObj?.["categories"]');
    expect(explorerSource).toContain("driveLetter");
  });

  it("maps power:apply GUIDs to PowerPlanEngine constants and renders live health categories", () => {
    const engineSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/engine.tsx"),
      "utf8",
    );
    const powerEngineSource = fs.readFileSync(
      path.resolve(
        __dirname,
        "../../../../src/BiosOptimizer.Core/Implementations/Power/PowerPlanEngine.cs",
      ),
      "utf8",
    );
    const workspacesSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/workspaces.tsx"),
      "utf8",
    );

    expect(engineSource).toContain("381b4222-f694-41f0-9685-ff5bb260df2e");
    expect(engineSource).toContain("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    expect(engineSource).toContain("e9a42b02-d5df-448d-aa00-03f14749eb61");
    expect(engineSource).toContain("a1841308-3541-4fab-bc81-f71556f20b4a");
    expect(powerEngineSource).toContain("381b4222-f694-41f0-9685-ff5bb260df2e");
    expect(powerEngineSource).toContain("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    expect(workspacesSource).toContain("desktop.health.categories");
  });

  it("maps AIProcessKillerStatusSnapshot fields in process-killer.tsx", () => {
    const pkSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/process-killer.tsx"),
      "utf8",
    );
    const pkModelsSource = fs.readFileSync(
      path.resolve(
        __dirname,
        "../../../../src/BiosOptimizer.Core/V4/AIProcessKiller/AIProcessKillerModels.cs",
      ),
      "utf8",
    );

    expect(pkSource).toContain("discoveredComponents");
    expect(pkSource).toContain("protectedComponents");
    expect(pkSource).toContain("cleanupCandidates");
    expect(pkModelsSource).toContain("DiscoveredComponents");
    expect(pkModelsSource).toContain("ProtectedComponents");
    expect(pkModelsSource).toContain("CleanupCandidates");
  });

  it("keeps System Health compact by default with expandable details and wires non-blocking Emulator Debloater discovery", () => {
    const workspacesSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/workspaces.tsx"),
      "utf8",
    );
    const advancedSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/advanced.tsx"),
      "utf8",
    );
    const fpsSource = fs.readFileSync(
      path.resolve(__dirname, "../components/optimizer/fps-boost.tsx"),
      "utf8",
    );

    expect(workspacesSource).toContain("health-summary");
    expect(workspacesSource).toContain("health-categories");
    expect(workspacesSource).not.toContain("health-compact-grid");
    expect(advancedSource).toContain("emulator-debloater:detect");
    expect(advancedSource).toContain("expectedDeviceSerial: liveSerial");
    expect(advancedSource).toContain("No Android emulator detected");
    expect(advancedSource).toContain("ADB is not installed or could not be located");
    expect(advancedSource).toContain("No Android devices connected");
    expect(fpsSource).toContain("emulator-debloater:ff-boost-inspect");
    expect(fpsSource).toContain("targetName: target");
    expect(fpsSource).toContain("confirmed: true");
  });
});
