import { createFileRoute } from "@tanstack/react-router";
import { Emulator } from "@/components/optimizer/advanced";
export const Route = createFileRoute("/emulator")({
  head: () => ({
    meta: [
      { title: "Emulator Debloater | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content:
          "Professional emulator debloater workspace with safe, simulated optimization and recovery.",
      },
      { property: "og:title", content: "Emulator Debloater | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "A professional Windows optimization frontend demo. No real system changes.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: Emulator,
});
