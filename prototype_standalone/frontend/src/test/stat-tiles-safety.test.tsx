import { describe, it, expect } from "vitest";
import React from "react";
import { render } from "@testing-library/react";
import { StatTiles, Chips, Stepper } from "../components/eo/kit";

describe("StatTiles & Kit Collection Safety Tests", () => {
  it("renders correctly when items is provided normally", () => {
    const { container } = render(
      <StatTiles
        items={[
          { label: "CPU", value: "8 Cores", tone: "primary" },
          { label: "RAM", value: "32 GB", tone: "cyan" },
        ]}
      />
    );
    expect(container.textContent).toContain("CPU");
    expect(container.textContent).toContain("8 Cores");
    expect(container.textContent).toContain("RAM");
    expect(container.textContent).toContain("32 GB");
  });

  // Critical Bug Reproduction & Fix Verification: tiles prop passed instead of items
  it("safely handles tiles prop without throwing Cannot read properties of undefined (reading 'map')", () => {
    const { container } = render(
      <StatTiles
        tiles={[
          {
            label: "Mapped Capabilities",
            value: "373",
            sub: "Unified across all 4 legacy modes",
            variant: "accent",
          },
          {
            label: "Eligible Actions",
            value: "286",
            sub: "Tailored to active hardware",
            variant: "default",
          },
        ]}
      />
    );
    expect(container.textContent).toContain("Mapped Capabilities");
    expect(container.textContent).toContain("373");
    expect(container.textContent).toContain("Eligible Actions");
    expect(container.textContent).toContain("286");
  });

  it("safely handles undefined items prop without throwing", () => {
    // @ts-expect-error Testing undefined prop runtime defense
    const { container } = render(<StatTiles items={undefined} />);
    expect(container.querySelector(".eo-metrics")).not.toBeNull();
  });

  it("safely handles null items prop without throwing", () => {
    // @ts-expect-error Testing null prop runtime defense
    const { container } = render(<StatTiles items={null} />);
    expect(container.querySelector(".eo-metrics")).not.toBeNull();
  });

  it("safely handles empty props object without throwing", () => {
    // @ts-expect-error Testing missing props runtime defense
    const { container } = render(<StatTiles />);
    expect(container.querySelector(".eo-metrics")).not.toBeNull();
  });

  it("safely handles Chips with undefined options", () => {
    // @ts-expect-error Testing undefined options runtime defense
    const { container } = render(<Chips options={undefined} value="any" onChange={() => {}} />);
    expect(container).not.toBeNull();
  });

  it("safely handles Stepper with undefined steps", () => {
    // @ts-expect-error Testing undefined steps runtime defense
    const { container } = render(<Stepper steps={undefined} current={0} />);
    expect(container).not.toBeNull();
  });
});
