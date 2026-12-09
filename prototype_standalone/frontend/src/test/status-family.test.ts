// Existing states retain their meanings; unavailable values are visually neutral.
import { describe, expect, it } from "vitest";
import { statusFamily, type StatusTone } from "@/components/eo/StatusIndicator";

describe("status colour families", () => {
  it("connected / running is green", () => expect(statusFamily("pos")).toBe("pos"));
  it("connecting / detecting is yellow", () => expect(statusFamily("warn")).toBe("warn"));
  it("disconnected / offline is red", () => expect(statusFamily("neg")).toBe("neg"));
  it("errors stay in the red family", () => expect(statusFamily("err")).toBe("neg"));
  it("unknown and unavailable use a neutral family, not failure red", () => {
    expect(statusFamily("muted")).toBe("neutral");
    const all: StatusTone[] = ["pos", "warn", "neg", "err", "info", "muted"];
    expect(new Set(all.map(statusFamily))).toEqual(new Set(["pos", "warn", "neg", "neutral"]));
  });
});
