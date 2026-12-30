import { createFileRoute } from "@tanstack/react-router";
import { Backup } from "@/components/optimizer/advanced";
export const Route = createFileRoute("/backup")({
  head: () => ({
    meta: [
      { title: "Backup | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Professional backup workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Backup | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Backup,
});
