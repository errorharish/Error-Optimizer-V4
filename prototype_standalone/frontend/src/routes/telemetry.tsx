import { createFileRoute } from "@tanstack/react-router";
import { Telemetry } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/telemetry")({
  head: () => ({
    meta: [
      { title: "System Telemetry | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional system telemetry workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "System Telemetry | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Telemetry,
});
