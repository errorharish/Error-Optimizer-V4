import { createFileRoute } from "@tanstack/react-router";
import { Storage } from "@/components/optimizer/storage";
export const Route = createFileRoute("/storage")({
  validateSearch: (
    raw: Record<string, unknown>,
  ): { q?: string; drive?: string; type?: string; sort?: string; dir?: string } => ({
    ...(typeof raw["q"] === "string" ? { q: raw["q"] } : {}),
    ...(typeof raw["drive"] === "string" ? { drive: raw["drive"] } : {}),
    ...(typeof raw["type"] === "string" ? { type: raw["type"] } : {}),
    ...(typeof raw["sort"] === "string" ? { sort: raw["sort"] } : {}),
    ...(typeof raw["dir"] === "string" ? { dir: raw["dir"] } : {}),
  }),
  head: () => ({
    meta: [
      { title: "Storage Optimizer | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional storage optimizer workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Storage Optimizer | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Storage,
});
