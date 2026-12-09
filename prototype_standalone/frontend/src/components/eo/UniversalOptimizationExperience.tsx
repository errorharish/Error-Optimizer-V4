// One presentation controller; existing stores/RPC owners retain execution and listener lifetimes.
import { isTerminal } from "@/lib/eo/progressModel";
import { experiencePercent } from "@/lib/eo/optimizationExperience";
import { OptimizationCategoryIcon } from "./OptimizationCategoryIcon";
import { UniversalOptimizationProgressModal, type ProgressModalProps } from "./UniversalOptimizationProgressModal";
import { UniversalOptimizationResultModal } from "./UniversalOptimizationResultModal";

export function UniversalOptimizationExperience({ category, ...props }: ProgressModalProps & { category: string }) {
  const shared = { ...props, icon: <OptimizationCategoryIcon category={category} />, percent: experiencePercent(props.percent, props.status) };
  return isTerminal(props.status) ? <UniversalOptimizationResultModal {...shared} /> : <UniversalOptimizationProgressModal {...shared} />;
}