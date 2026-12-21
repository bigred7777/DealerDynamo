import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { ProgressBar } from "./ProgressBar";

describe("ProgressBar", () => {
  it("is a native progress element named by its label, with no inline width", () => {
    render(<ProgressBar value={8214} max={10000} label="Texts used this month" />);
    const bar = screen.getByRole("progressbar", { name: "Texts used this month" });
    expect(bar.tagName).toBe("PROGRESS");
    expect(bar).toHaveAttribute("value", "8214");
    expect(bar).toHaveAttribute("max", "10000");
    expect(bar).not.toHaveAttribute("style");
  });

  it("shows and announces the value in words when given", () => {
    render(<ProgressBar value={8214} max={10000} label="Texts used this month" valueText="8,214 used, 82%" />);
    const bar = screen.getByRole("progressbar", { name: "Texts used this month" });
    expect(bar).toHaveAttribute("aria-valuetext", "8,214 used, 82%");
    expect(screen.getByText("8,214 used, 82%")).toBeVisible();
  });

  // Task 16 review m2: a page that shows the value large elsewhere shows only the rest beside the bar; the bar still announces it all.
  it("shows shorter words beside the bar when given, and announces the whole value", () => {
    render(<ProgressBar value={81.8} max={100} label="Within the response time" valueText="81.8%, of 55 answered" shownText="of 55 answered" />);
    const bar = screen.getByRole("progressbar", { name: "Within the response time" });
    expect(bar).toHaveAttribute("aria-valuetext", "81.8%, of 55 answered");
    expect(screen.getByText("of 55 answered")).toBeVisible();
    expect(screen.queryByText("81.8%, of 55 answered")).not.toBeInTheDocument();
  });

  it("falls back to a percentage as the element's text", () => {
    render(<ProgressBar value={41} max={100} label="Emails used this month" />);
    expect(screen.getByRole("progressbar")).toHaveTextContent("41%");
  });

  it("clamps values outside 0 to max and copes with max of 0", () => {
    const { rerender } = render(<ProgressBar value={120} max={100} label="Used" />);
    expect(screen.getByRole("progressbar")).toHaveAttribute("value", "100");
    rerender(<ProgressBar value={-5} max={100} label="Used" />);
    expect(screen.getByRole("progressbar")).toHaveAttribute("value", "0");
    rerender(<ProgressBar value={3} max={0} label="Used" />);
    expect(screen.getByRole("progressbar")).toHaveTextContent("0%");
  });

  it("has no axe violations", async () => {
    const { container } = render(
      <div>
        <ProgressBar value={8214} max={10000} label="Texts used this month" valueText="8,214 used, 82%" tone="warn" />
        <ProgressBar value={41} max={100} label="Emails used this month" />
      </div>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
