import { cleanup, fireEvent, render, screen, waitFor, act } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { LicensingProvider, useLicense } from "@/components/optimizer/licensing";
import { licenseKeyError, parseLicenseResult } from "@/lib/licensing";
function Probe() {
  const license = useLicense();
  return (
    <>
      <output>{license.phase}</output>
      <p>{license.error}</p>
      <button
        disabled={license.busy}
        onClick={() => {
          license.activate("  arbitrary/key  ");
          license.activate("duplicate");
        }}
      >
        Activate
      </button>
      <button onClick={license.check}>Check</button>
    </>
  );
}
afterEach(() => {
  cleanup();
  delete window.errorOptimizerLicensing;
  vi.useRealTimers();
});
describe("Licensing integrity", () => {
  it("keeps cn's utility contract string-valued", async () => {
    const { cn } = await import("@/lib/utils");
    expect(cn("p-2", false, "p-4")).toBe("p-4");
    expect(typeof cn()).toBe("string");
  });
  it("requires a nonempty key without inventing a format", () => {
    expect(licenseKeyError(" ")).toBe("Enter your license key to continue.");
    expect(licenseKeyError("arbitrary/key")).toBeNull();
  });
  it("rejects unsupported service responses", () => {
    expect(() => parseLicenseResult({ status: "active" })).toThrow();
    expect(() => parseLicenseResult(null)).toThrow();
  });
  it("does not grant access when no service is connected", async () => {
    render(
      <LicensingProvider>
        <Probe />
      </LicensingProvider>,
    );
    expect(await screen.findByText("unavailable")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /^Activate$/ }));
    expect(screen.getByText(/Activation is unavailable/)).toBeInTheDocument();
    expect(screen.queryByText("valid")).not.toBeInTheDocument();
  });
  it("prevents duplicate activation and requires separate validation", async () => {
    let finish!: () => void;
    const activate = vi.fn(
      (_key: string, _signal: AbortSignal) =>
        new Promise<void>((resolve) => {
          finish = resolve;
        }),
    );
    const validate = vi.fn(async () => ({ status: "expired" as const }));
    window.errorOptimizerLicensing = {
      check: async () => ({ status: "not-found" }),
      activate,
      validate,
    };
    render(
      <LicensingProvider>
        <Probe />
      </LicensingProvider>,
    );
    await screen.findByText("not-found");
    fireEvent.click(screen.getByRole("button", { name: /^Activate$/ }));
    expect(activate).toHaveBeenCalledTimes(1);
    expect(activate.mock.calls[0]?.[0]).toBe("arbitrary/key");
    expect(screen.getByText("activating")).toBeInTheDocument();
    await act(async () => finish());
    expect(await screen.findByText("expired")).toBeInTheDocument();
    expect(validate).toHaveBeenCalledTimes(1);
    expect(screen.queryByText("valid")).not.toBeInTheDocument();
  });
  it.each(["invalid", "expired", "revoked", "not-found", "valid"] as const)(
    "preserves real %s responses",
    async (status) => {
      window.errorOptimizerLicensing = {
        check: async () => ({ status: "not-found" }),
        activate: async () => {},
        validate: async () => ({ status }),
      };
      render(
        <LicensingProvider>
          <Probe />
        </LicensingProvider>,
      );
      await screen.findByText("not-found");
      fireEvent.click(screen.getByRole("button", { name: /^Activate$/ }));
      await waitFor(() => expect(screen.getByRole("status")).toHaveTextContent(status));
    },
  );
  it("revalidates an existing valid license before granting access", async () => {
    const validate = vi.fn(async () => ({ status: "revoked" as const }));
    window.errorOptimizerLicensing = {
      check: async () => ({ status: "valid" }),
      activate: async () => {},
      validate,
    };
    render(
      <LicensingProvider>
        <Probe />
      </LicensingProvider>,
    );
    expect(await screen.findByText("revoked")).toBeInTheDocument();
    expect(validate).toHaveBeenCalledTimes(1);
  });
  it("handles connection failures without granting access", async () => {
    window.errorOptimizerLicensing = {
      check: async () => {
        throw new Error("offline");
      },
      activate: async () => {},
      validate: async () => ({ status: "valid" }),
    };
    render(
      <LicensingProvider>
        <Probe />
      </LicensingProvider>,
    );
    expect(await screen.findByText("connection-failed")).toBeInTheDocument();
  });
  it("ends a stalled operation even when the host ignores cancellation", async () => {
    vi.useFakeTimers();
    window.errorOptimizerLicensing = {
      check: () => new Promise(() => {}),
      activate: async () => {},
      validate: async () => ({ status: "valid" }),
    };
    render(
      <LicensingProvider>
        <Probe />
      </LicensingProvider>,
    );
    await act(async () => {
      await vi.advanceTimersByTimeAsync(20000);
    });
    expect(screen.getByText("connection-failed")).toBeInTheDocument();
  });
});
