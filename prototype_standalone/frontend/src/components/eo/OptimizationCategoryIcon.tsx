import { Cpu, HardDrive, Keyboard, ListChecks, ScanSearch, ShieldCheck, Trash2, Zap } from "lucide-react";
import { resolveProgressRoute, type UniversalKey } from "@/lib/eo/progressRouting";
const ICONS = { "one-click": ListChecks, "input-optimizer": Keyboard, "registry-intelligence": ScanSearch, apex: Zap, "registry-values": Cpu, storage: HardDrive, debloat: Trash2, bios: ShieldCheck } satisfies Record<UniversalKey, typeof Zap>;
export function OptimizationCategoryIcon({ category }: { category: string }) {
  const route = resolveProgressRoute(category);
  const iconMap = ICONS as Record<string, typeof Zap>;
  const Icon = route.kind === "universal" ? (iconMap[route.key] ?? Zap) : Zap;
  return <Icon />;
}