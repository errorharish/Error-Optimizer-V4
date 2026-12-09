import type { ScanReadings } from "@/lib/eo/dashboardScan";

/** Test fixture: a complete readings object for scoring rules. Never shown in the app. */
export const SAMPLE_READINGS: ScanReadings = {
  cpu: { model: "AMD Ryzen 7 7800X3D", cores: 8, threads: 16, loadPct: 18, tempC: 42 },
  ram: { totalGb: 32, usedGb: 12.2, spec: "DDR5-6000 CL30" },
  gpu: { model: "RTX 4080 Super", loadPct: 14, tempC: 44, vramUsedGb: 1.4, vramTotalGb: 16 },
  storage: { model: "Samsung 990 PRO", usedGb: 920, totalGb: 2000, healthPct: 100 },
  latency: { dpcUs: 22, timerMs: 0.5 },
  backgroundProcesses: 142,
};
