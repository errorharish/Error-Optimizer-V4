// Routes an execution to System A (universal compact popup) or System B (category-specific
// progress) through the central map in progressRouting.ts. Use this at every call site.
import type { ProgressModalProps } from "./UniversalOptimizationProgressModal";
import { UniversalOptimizationExperience } from "./UniversalOptimizationExperience";
import { CategoryOptimizationProgressModal } from "./CategoryOptimizationProgressModal";
import { resolveProgressRoute } from "@/lib/eo/progressRouting";

export function OptimizationProgressModal({ progressKey, ...props }: ProgressModalProps & { progressKey: string }) {
  const route = resolveProgressRoute(progressKey);
  if (route.kind === "universal") return <UniversalOptimizationExperience category={route.key} {...props} />;
  return <CategoryOptimizationProgressModal {...props} pattern={route.pattern ?? "batch"} categoryLabel={route.label} />;
}
