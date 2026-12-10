import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { ErrorState } from "./ErrorState";

describe("ErrorState", () => {
  it("is announced as an alert with its title and detail", () => {
    render(<ErrorState title="The dealer list didn't load." detail="Check your connection and try again." />);
    const alert = screen.getByRole("alert");
    expect(alert).toHaveTextContent("The dealer list didn't load.");
    expect(alert).toHaveTextContent("Check your connection and try again.");
    expect(screen.getByRole("heading", { level: 2, name: "The dealer list didn't load." })).toBeInTheDocument();
  });

  it("offers Try again by keyboard when onRetry is given", async () => {
    const user = userEvent.setup();
    const onRetry = vi.fn();
    render(<ErrorState title="The dealer list didn't load." onRetry={onRetry} />);
    await user.tab();
    expect(screen.getByRole("button", { name: "Try again" })).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(onRetry).toHaveBeenCalledTimes(1);
  });

  it("has no button without onRetry", () => {
    render(<ErrorState title="The dealer list didn't load." />);
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
  });

  it("uses the heading level it is given", () => {
    render(<ErrorState title="Not loaded" headingLevel={3} />);
    expect(screen.getByRole("heading", { level: 3, name: "Not loaded" })).toBeInTheDocument();
  });

  it("has no axe violations", async () => {
    const { container } = render(<ErrorState title="Not loaded" detail="Try again soon." onRetry={() => undefined} />);
    expect(await axe(container)).toHaveNoViolations();
  });
});
