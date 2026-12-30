import { createFileRoute } from "@tanstack/react-router";
import { Nexus } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/nexus")({
  head: () => ({
    meta: [
      { title: "NEXUS | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Professional nexus workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "NEXUS | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Nexus,
});
