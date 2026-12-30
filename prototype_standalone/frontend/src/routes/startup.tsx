import { createFileRoute } from "@tanstack/react-router";
import { Startup } from "@/components/optimizer/workspaces";
export const Route = createFileRoute("/startup")({
  head: () => ({
    meta: [
      { title: "Startup Manager | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional startup manager workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Startup Manager | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Startup,
});
