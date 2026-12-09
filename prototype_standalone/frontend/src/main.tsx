import ReactDOM from "react-dom/client";
import { RouterProvider } from "@tanstack/react-router";
import { getRouter } from "./router";
import "@fontsource-variable/geist";
import "@fontsource-variable/geist-mono";
import "./styles.css";
import { initTheme } from "./components/eo/themeStore";
import { SETTINGS_KEY } from "./components/eo/settingsStore";
import { sanitizeSettings } from "./lib/eo/settings";
import { effectiveMotion, motionModeOf } from "./lib/eo/quickSettings";

try {
  initTheme();
  const saved = JSON.parse(window.localStorage.getItem(SETTINGS_KEY) ?? "null");
  const sysReduced = typeof window.matchMedia === "function" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  const s = sanitizeSettings(saved);
  const root = document.documentElement;
  root.dataset["motion"] = effectiveMotion(motionModeOf(s), sysReduced).toLowerCase();
  root.dataset["transitions"] = s.pageTransitions ? "on" : "off";
  root.dataset["depth"] = s.depth.startsWith("LOW") ? "flat" : s.depth.startsWith("HIGH") ? "deep" : "subtle";
  root.dataset["eoLite"] = s.lightweight ? "on" : "off";
} catch {
  // Ignore when browser storage is unavailable
}

const router = getRouter();

declare module "@tanstack/react-router" {
  interface Register {
    router: typeof router;
  }
}

const rootElement = document.getElementById("root");
if (rootElement) {
  ReactDOM.createRoot(rootElement).render(<RouterProvider router={router} />);
}
