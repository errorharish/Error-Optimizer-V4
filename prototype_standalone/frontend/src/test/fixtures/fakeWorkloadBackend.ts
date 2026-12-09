// Test double for workload rules: records plans and emits process events in memory.
// Never used by the app; the app uses WebView2WorkloadBackend or DisconnectedWorkloadBackend.
import type { WorkloadBackend } from "@/lib/eo/workload/backend";
import type { EligibleApp, OptimizationPlan, ProcessEvent } from "@/lib/eo/workload/types";

export class FakeWorkloadBackend implements WorkloadBackend {
  readonly mode = "NATIVE" as const;
  readonly applied = new Map<number, OptimizationPlan>();
  private handlers = new Set<(e: ProcessEvent) => void>();
  private live = new Set<number>();
  private nextPid = 1000;
  async discoverInstalledApps(): Promise<EligibleApp[]> {
    return [];
  }
  async launch(app: EligibleApp) {
    const pid = (this.nextPid += 4);
    this.live.add(pid);
    this.emit({ type: "process-start", pid, exe: app.exe, path: app.path, origin: "EO_LAUNCH", at: Date.now() });
    return { pid };
  }
  async applyPlan(pid: number, plan: OptimizationPlan) {
    this.applied.set(pid, plan);
    return [...plan.actions];
  }
  async revertPlan(pid: number) {
    this.applied.delete(pid);
  }
  async focus(pid: number) {
    if (this.live.has(pid)) this.emit({ type: "foreground-change", pid, at: Date.now() });
  }
  async pickExecutable() {
    return null;
  }
  subscribe(h: (e: ProcessEvent) => void) {
    this.handlers.add(h);
    return () => {
      this.handlers.delete(h);
    };
  }
  private emit(e: ProcessEvent) {
    this.handlers.forEach((h) => h(e));
  }
}
