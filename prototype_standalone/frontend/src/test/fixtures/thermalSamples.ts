// Test fixture for thermal-rules.test.ts only: a fixed, repeatable temperature series.
import type { ThermalSample } from "@/lib/eo/thermals";

export function seedSimHistory(n: number): ThermalSample[] {
  return Array.from({ length: n }, (_, i) => ({ cpu: 40 + (i % 5), gpu: 38 + (i % 4), gpuHotspot: 48 + (i % 4), ssd: 36 }));
}
