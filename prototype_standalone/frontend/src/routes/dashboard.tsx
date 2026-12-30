import { createFileRoute } from "@tanstack/react-router";
import { Dashboard } from "@/components/optimizer/dashboard";
export const Route = createFileRoute("/dashboard")({
  head: () => ({
    meta: [
      { title: "Dashboard | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Professional dashboard workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Dashboard | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Dashboard,
});
