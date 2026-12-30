import { createFileRoute } from "@tanstack/react-router";
import { Registry } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/registry")({
  head: () => ({
    meta: [
      { title: "Registry Values | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional registry values workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Registry Values | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Registry,
});
