import { createFileRoute } from "@tanstack/react-router";
import { Utilities } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/utilities")({
  head: () => ({
    meta: [
      { title: "System Utilities | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional system utilities workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "System Utilities | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Utilities,
});
