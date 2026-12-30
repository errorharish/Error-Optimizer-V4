import { createFileRoute } from "@tanstack/react-router";
import { Tools } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/tools")({
  head: () => ({
    meta: [
      { title: "Tools | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Professional tools workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Tools | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Tools,
});
