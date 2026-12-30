import { createFileRoute } from "@tanstack/react-router";
import { Settings } from "@/components/optimizer/advanced";
export const Route = createFileRoute("/settings")({
  head: () => ({
    meta: [
      { title: "Settings | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Professional settings workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Settings | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Settings,
});
