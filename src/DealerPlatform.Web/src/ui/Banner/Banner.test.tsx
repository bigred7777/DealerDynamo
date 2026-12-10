import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { tones } from "../palette";
import { Banner } from "./Banner";

describe("Banner", () => {
  it("renders its title and body", () => {
    render(
      <Banner tone="warn" title="Nothing can be sent yet.">
        Texting goes live for this dealer only when every step is done.
      </Banner>,
    );
    expect(screen.getByText("Nothing can be sent yet.")).toBeInTheDocument();
    expect(screen.getByText("Texting goes live for this dealer only when every step is done.")).toBeInTheDocument();
  });

  it("is an alert for the bad tone, so it is announced at once when it appears", () => {
    render(<Banner tone="bad" title="Someone else changed this record." />);
    expect(screen.getByRole("alert")).toHaveTextContent("Someone else changed this record.");
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });

  it.each(tones.filter((tone) => tone !== "bad"))("is a polite status for the %s tone", (tone) => {
    render(<Banner tone={tone} title="Heads up" />);
    expect(screen.getByRole("status")).toHaveTextContent("Heads up");
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("names the tone in words for bad and warn, not by colour alone", () => {
    render(
      <>
        <Banner tone="bad" title="Not saved." />
        <Banner tone="warn" title="Near the allowance." />
      </>,
    );
    expect(screen.getByRole("alert")).toHaveTextContent(/^Problem: Not saved\./);
    expect(screen.getByRole("status")).toHaveTextContent(/^Warning: Near the allowance\./);
  });

  it("renders its action as a real button reachable by keyboard", async () => {
    const user = userEvent.setup();
    const onReload = vi.fn();
    render(
      <Banner tone="bad" title="Someone else changed this record." action={{ label: "Reload", onClick: onReload }}>
        What you typed is kept.
      </Banner>,
    );
    await user.tab();
    const reload = screen.getByRole("button", { name: "Reload" });
    expect(reload).toHaveFocus();
    expect(reload).toHaveAttribute("type", "button");
    await user.keyboard("{Enter}");
    expect(onReload).toHaveBeenCalledTimes(1);
  });

  it("has no axe violations in every tone", async () => {
    const { container } = render(
      <div>
        {tones.map((tone) => (
          <Banner key={tone} tone={tone} title={`Title ${tone}`} action={{ label: `Act ${tone}`, onClick: () => undefined }}>
            Body {tone}
          </Banner>
        ))}
      </div>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
