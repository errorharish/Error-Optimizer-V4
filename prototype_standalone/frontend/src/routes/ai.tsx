import { createFileRoute } from "@tanstack/react-router";
import { AI } from "@/components/optimizer/advanced";
export const Route = createFileRoute("/ai")({
  validateSearch: (raw: Record<string, unknown>): { tab?: string } =>
    typeof raw["tab"] === "string" ? { tab: raw["tab"] } : {},
  head: () => ({
    meta: [
      { title: "AI Optimization | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional ai optimization workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "AI Optimization | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: AI,
});
