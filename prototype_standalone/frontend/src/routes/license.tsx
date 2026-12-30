import { createFileRoute } from "@tanstack/react-router";
import { LicenseScreen } from "@/components/optimizer/licensing";
export const Route = createFileRoute("/license")({
  head: () => ({
    meta: [
      { title: "License Activation | ERROR OPTIMIZER V4" },
      {
        name: "description",
        content: "Activate and validate your ERROR OPTIMIZER V4 product license.",
      },
      { property: "og:title", content: "License Activation | ERROR OPTIMIZER V4" },
      {
        property: "og:description",
        content: "License activation for the ERROR OPTIMIZER V4 workspace.",
      },
      { property: "og:type", content: "website" },
      { name: "twitter:card", content: "summary_large_image" },
    ],
  }),
  component: LicenseScreen,
});
