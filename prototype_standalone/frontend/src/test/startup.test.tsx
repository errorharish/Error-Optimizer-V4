import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ReactNode } from "react";

vi.mock("@tanstack/react-router", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@tanstack/react-router")>()),
  Outlet: () => <h1>Dashboard</h1>,
  useRouterState: () => "/dashboard",
}));
vi.mock("@/components/optimizer/shared", () => ({
  Logo: () => <span>Logo</span>,
  Shell: ({ children }: { children: ReactNode }) => (
    <>
      <nav aria-label="Primary navigation" />
      {children}
    </>
  ),
}));
import { QueryClient } from "@tanstack/react-query";
import { Route } from "@/routes/__root";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});
describe("Ungated application startup", () => {
  it("preserves the demo workspace when no desktop licensing host exists", async () => {
    localStorage.clear();
    vi.spyOn(Route, "useRouteContext").mockReturnValue({ queryClient: new QueryClient() });
    const Root = Route.options.component!;
    render(<Root />);
    expect(await screen.findByRole("heading", { name: "Dashboard" })).toBeVisible();
    expect(screen.getByRole("navigation", { name: "Primary navigation" })).toBeInTheDocument();
    expect(screen.queryByLabelText("License Key")).not.toBeInTheDocument();
    expect(screen.queryByText(/Verifying your license|License Activation/)).not.toBeInTheDocument();
  });
});
