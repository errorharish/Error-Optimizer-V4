import { describe, it, expect } from "vitest";
import { ramThreshold, countdownParts } from "@/lib/demo";
import { cn } from "@/lib/utils";
describe("RAM screenshot configuration", () => {
  it("uses physical RAM GB × 1024 × 1024", () => {
    expect(ramThreshold(16)).toEqual({ kb: 16777216, hex: "0x01000000" });
    expect(ramThreshold(32)).toEqual({ kb: 33554432, hex: "0x02000000" });
  });
  it("rejects unsupported RAM tiers", () => {
    expect(() => ramThreshold(0)).toThrow();
    expect(() => ramThreshold(1.5)).toThrow();
  });
});
describe("Auto Optimize countdown", () => {
  it("renders days hours minutes seconds", () =>
    expect(countdownParts(93784)).toEqual([1, 2, 3, 4]));
  it("never displays negative remaining time", () =>
    expect(countdownParts(-5)).toEqual([0, 0, 0, 0]));
});
describe("Class name string contract", () => {
  it("returns a string even with numeric class inputs", () => {
    const value: string = cn("p-2", 4, { "text-sm": true }, "p-4");
    expect(typeof value).toBe("string");
    expect(value).toContain("p-4");
    expect(value).not.toContain("p-2");
  });
});
