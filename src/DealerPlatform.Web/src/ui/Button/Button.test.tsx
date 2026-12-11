import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef, type SyntheticEvent } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "./Button";

describe("Button", () => {
  it("renders a button that is type=button unless told otherwise", () => {
    render(<Button variant="primary">Save change</Button>);
    const button = screen.getByRole("button", { name: "Save change" });
    expect(button).toHaveAttribute("type", "button");
  });

  it("passes button props through and forwards its ref", () => {
    const ref = createRef<HTMLButtonElement>();
    render(
      <Button variant="secondary" type="submit" ref={ref} aria-describedby="x" data-testid="b">
        Check now
      </Button>,
    );
    expect(ref.current).toBe(screen.getByTestId("b"));
    expect(ref.current).toHaveAttribute("type", "submit");
    expect(ref.current).toHaveAttribute("aria-describedby", "x");
  });

  it.each(["primary", "secondary", "danger", "link"] as const)("is operable by keyboard as the %s variant", async (variant) => {
    const user = userEvent.setup();
    const onClick = vi.fn();
    render(
      <Button variant={variant} onClick={onClick}>
        Go
      </Button>,
    );
    await user.tab();
    expect(screen.getByRole("button", { name: "Go" })).toHaveFocus();
    await user.keyboard("{Enter}");
    await user.keyboard(" ");
    expect(onClick).toHaveBeenCalledTimes(2);
  });

  it("Button_busy_is_disabled_and_announced", async () => {
    const user = userEvent.setup();
    const onClick = vi.fn();
    const { rerender } = render(
      <Button variant="primary" onClick={onClick}>
        Save change
      </Button>,
    );
    const button = screen.getByRole("button", { name: "Save change" });
    // The live region exists before it is filled, so screen readers announce the change. It is a plain polite live region rather than
    // role=status, so pages full of buttons do not fill the status role that tests and screens use for their own messages.
    const live = button.nextElementSibling;
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toBeEmptyDOMElement();
    expect(screen.queryByRole("status")).not.toBeInTheDocument();

    button.focus();
    rerender(
      <Button variant="primary" onClick={onClick} busy>
        Save change
      </Button>,
    );

    // Disabled for assistive technology and for every way of pressing it, but it keeps focus (a natively disabled button drops it).
    expect(button).toHaveAttribute("aria-disabled", "true");
    expect(button).toHaveFocus();
    expect(button.nextElementSibling).toBe(live);
    expect(live).toHaveTextContent("Working");
    await user.click(button);
    await user.keyboard("{Enter}");
    await user.keyboard(" ");
    expect(onClick).not.toHaveBeenCalled();
    // The name stays the same, so tests and voice control can still find it.
    expect(screen.getByRole("button", { name: "Save change" })).toBe(button);
  });

  it("does not submit its form while busy", async () => {
    const user = userEvent.setup();
    const onSubmit = vi.fn((event: SyntheticEvent) => {
      event.preventDefault();
    });
    render(
      <form onSubmit={onSubmit} aria-label="Limit">
        <Button variant="primary" type="submit" busy>
          Save change
        </Button>
      </form>,
    );
    await user.click(screen.getByRole("button", { name: "Save change" }));
    expect(onSubmit).not.toHaveBeenCalled();
  });

  it("does not submit its form on Enter in a text field while busy", async () => {
    const user = userEvent.setup();
    const onSubmit = vi.fn((event: SyntheticEvent) => {
      event.preventDefault();
    });
    render(
      <form onSubmit={onSubmit} aria-label="Limit">
        <label htmlFor="reason">Reason</label>
        <input id="reason" type="text" />
        <Button variant="primary" type="submit" busy>
          Save change
        </Button>
      </form>,
    );
    await user.type(screen.getByRole("textbox", { name: "Reason" }), "Approved{Enter}");
    expect(onSubmit).not.toHaveBeenCalled();
  });

  it("submits on Enter in a text field when not busy (the check above is meaningful)", async () => {
    const user = userEvent.setup();
    const onSubmit = vi.fn((event: SyntheticEvent) => {
      event.preventDefault();
    });
    render(
      <form onSubmit={onSubmit} aria-label="Limit">
        <label htmlFor="reason">Reason</label>
        <input id="reason" type="text" />
        <Button variant="primary" type="submit">
          Save change
        </Button>
      </form>,
    );
    await user.type(screen.getByRole("textbox", { name: "Reason" }), "Approved{Enter}");
    expect(onSubmit).toHaveBeenCalledTimes(1);
  });

  it("aria-disabled_without_busy_keeps_focus_and_ignores_clicks", async () => {
    // Final review F-m3.
    const user = userEvent.setup();
    const onClick = vi.fn();
    render(
      <Button variant="secondary" aria-disabled onClick={onClick}>
        Change limit
      </Button>,
    );
    const button = screen.getByRole("button", { name: "Change limit" });
    expect(button).toHaveAttribute("aria-disabled", "true");
    expect(button).not.toBeDisabled();
    await user.click(button);
    expect(onClick).not.toHaveBeenCalled();
    button.focus();
    expect(button).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(onClick).not.toHaveBeenCalled();
  });

  it("is natively disabled when disabled and not busy", () => {
    render(
      <Button variant="primary" disabled>
        Next: sending service
      </Button>,
    );
    expect(screen.getByRole("button", { name: "Next: sending service" })).toBeDisabled();
  });

  it("has no axe violations, busy or not", async () => {
    const { container } = render(
      <div>
        <Button variant="primary">One</Button>
        <Button variant="secondary" busy>
          Two
        </Button>
        <Button variant="danger">Three</Button>
        <Button variant="link">Four</Button>
      </div>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
