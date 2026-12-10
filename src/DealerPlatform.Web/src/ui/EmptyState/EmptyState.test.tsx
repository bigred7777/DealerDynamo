import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { EmptyState } from "./EmptyState";

describe("EmptyState", () => {
  it("renders a title, optional text and an optional action", () => {
    render(
      <EmptyState title="No dealer groups yet" action={<Button variant="primary">Add dealer group</Button>}>
        Dealer groups you add appear here.
      </EmptyState>,
    );
    expect(screen.getByRole("heading", { name: "No dealer groups yet" })).toBeInTheDocument();
    expect(screen.getByText("Dealer groups you add appear here.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Add dealer group" })).toBeInTheDocument();
  });

  it("uses the heading level it is given", () => {
    render(<EmptyState title="No matches" headingLevel={3} />);
    expect(screen.getByRole("heading", { level: 3, name: "No matches" })).toBeInTheDocument();
  });

  it("defaults to a level 2 heading", () => {
    render(<EmptyState title="No matches" />);
    expect(screen.getByRole("heading", { level: 2, name: "No matches" })).toBeInTheDocument();
  });

  it("has no axe violations", async () => {
    const { container } = render(<EmptyState title="No matches">Try another search.</EmptyState>);
    expect(await axe(container)).toHaveNoViolations();
  });
});
