import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import shared from "../shared.module.css";
import { Spinner } from "./Spinner";

const hidden = shared.visuallyHidden as string;

describe("Spinner", () => {
  it("is a status named by its label, with the graphic hidden from assistive technology", () => {
    render(<Spinner label="Loading dealers" />);
    const status = screen.getByRole("status", { name: "Loading dealers" });
    expect(status).toHaveTextContent("Loading dealers");
    const graphic = status.querySelector("[aria-hidden='true']");
    expect(graphic).not.toBeNull();
  });

  it("keeps the label visually hidden unless asked to show it", () => {
    const { rerender } = render(<Spinner label="Loading dealers" />);
    expect(screen.getByText("Loading dealers")).toHaveClass(hidden);
    rerender(<Spinner label="Loading dealers" showLabel />);
    expect(screen.getByText("Loading dealers")).not.toHaveClass(hidden);
  });

  it("has no axe violations", async () => {
    const { container } = render(<Spinner label="Loading dealers" />);
    expect(await axe(container)).toHaveNoViolations();
  });
});
