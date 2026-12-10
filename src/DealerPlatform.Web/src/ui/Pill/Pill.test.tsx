import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { contrastRatio } from "../contrast";
import { palette, pillPairs, tones } from "../palette";
import { Pill } from "./Pill";

describe("Pill", () => {
  it.each(tones)("renders the %s tone with its text", (tone) => {
    render(<Pill tone={tone}>Waiting on carrier</Pill>);
    const pill = screen.getByText("Waiting on carrier");
    expect(pill.className).toMatch(new RegExp(tone));
  });

  it("is plain text, not a control, so the words carry the meaning", () => {
    render(<Pill tone="bad">Needs action</Pill>);
    const pill = screen.getByText("Needs action");
    expect(pill.tagName).toBe("SPAN");
    expect(pill).not.toHaveAttribute("role");
    expect(pill).not.toHaveAttribute("tabindex");
  });

  it("Pill_tones_meet_contrast", () => {
    expect(pillPairs.map((pair) => pair.name)).toEqual(tones.map((tone) => `pill ${tone}`));
    for (const pair of pillPairs) {
      const ratio = contrastRatio(palette[pair.foreground], palette[pair.background]);
      expect(ratio, `${pair.name}: ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5);
    }
  });

  it("has no axe violations", async () => {
    const { container } = render(
      <p>
        {tones.map((tone) => (
          <Pill key={tone} tone={tone}>
            {tone}
          </Pill>
        ))}
      </p>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
