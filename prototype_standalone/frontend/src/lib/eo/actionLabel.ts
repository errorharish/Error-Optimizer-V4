// Contextual names for optimization action buttons: one item → its own action name, a group →
// "Optimize Selected", restore → "Restore <name>". Pure; labels only, never execution.
const VERBS = /^(apply|disable|enable|run|remove|clear|set|turn|reduce|maximize|minimum|minimize|increase|optimize|restore|uninstall|stop|flush|reset|limit|lower|raise|use|prefer|force|clean|delete|block|allow|boost|tune)\b/i;

const title = (s: string) =>
  s.trim().replace(/\s+/g, " ").split(" ").map((w) => (w === w.toUpperCase() && w.length > 1 ? w : w.charAt(0).toUpperCase() + w.slice(1))).join(" ");

/** The action name for one optimization: names that start with a verb are used as-is, others get "Apply". */
export function singleActionLabel(name: string, verb = "Apply"): string {
  const t = title(name);
  return VERBS.test(t) ? t : `${verb} ${t}`;
}

/** Button label for the items a run will execute. */
export function optimizationActionLabel(names: readonly string[], group = "Optimize Selected"): string {
  return names.length === 1 ? singleActionLabel(names[0]!) : group;
}

export const restoreActionLabel = (name: string) => `Restore ${title(name)}`;

/** Short page-level run label: "Apex Optimization" → "Run Apex", "Input Optimizer" → "Run Input". */
export function runLabel(pageName: string): string {
  const short = pageName.trim().replace(/\s+(optimization|optimizer|optimize|intelligence|center|manager)$/i, "").trim();
  return `Run ${short || pageName.trim()}`;
}
