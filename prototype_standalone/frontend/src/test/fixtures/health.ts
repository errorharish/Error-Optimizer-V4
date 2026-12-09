import type { HealthCategory } from "@/lib/eo/health";

/** Test fixture: complete health readings for scoring rules. Never shown in the app. */
export const SAMPLE_HEALTH: HealthCategory[] = [
  {
    key: "cpu",
    label: "CPU",
    weight: 0.25,
    metrics: [
      { key: "cpu-load", label: "CPU load", kind: "utilization", value: 18, unit: "%" },
      {
        key: "cpu-temp",
        label: "CPU temperature",
        kind: "thermal",
        value: 42,
        unit: "°C",
        warn: 80,
        crit: 95,
      },
    ],
  },
  {
    key: "memory",
    label: "Memory",
    weight: 0.2,
    metrics: [
      { key: "mem-used", label: "Memory in use", kind: "utilization", value: 38, unit: "%" },
      { key: "mem-commit", label: "Commit charge", kind: "utilization", value: 71, unit: "%" },
    ],
  },
  {
    key: "gpu",
    label: "GPU",
    weight: 0.2,
    metrics: [
      { key: "gpu-load", label: "GPU load", kind: "utilization", value: 14, unit: "%" },
      {
        key: "gpu-temp",
        label: "GPU temperature",
        kind: "thermal",
        value: 44,
        unit: "°C",
        warn: 83,
        crit: 95,
      },
    ],
  },
  {
    key: "storage",
    label: "Storage",
    weight: 0.2,
    metrics: [
      { key: "disk-used", label: "System drive used", kind: "capacity", value: 46, unit: "%" },
      {
        key: "disk-temp",
        label: "Drive temperature",
        kind: "thermal",
        value: 61,
        unit: "°C",
        warn: 55,
        crit: 70,
      },
      { key: "disk-health", label: "Drive health (SMART)", kind: "hardware", value: 99, unit: "%" },
    ],
  },
  {
    key: "responsiveness",
    label: "Responsiveness",
    weight: 0.15,
    metrics: [
      {
        key: "dpc",
        label: "DPC latency",
        kind: "utilization",
        value: null,
        unit: " µs",
        missingReason:
          "Needs a native latency trace; excluded from the score instead of counted as perfect.",
      },
    ],
  },
];
