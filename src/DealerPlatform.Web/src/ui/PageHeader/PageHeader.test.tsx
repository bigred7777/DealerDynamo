import { screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { renderWithProviders } from "../../test/render";
import { Button } from "../Button/Button";
import { PageHeader } from "./PageHeader";

describe("PageHeader", () => {
  it("renders the page title as the level 1 heading", () => {
    renderWithProviders(<PageHeader title="Dealers" />);
    expect(screen.getByRole("heading", { level: 1, name: "Dealers" })).toBeInTheDocument();
    expect(screen.queryByRole("navigation")).not.toBeInTheDocument();
  });

  it("renders a breadcrumb trail of router links with the current page last", () => {
    renderWithProviders(
      <PageHeader
        title="Set up texting for Example Motors"
        breadcrumb={[{ label: "Dealers", to: "/dealers" }, { label: "Example Motors" }]}
      />,
      { route: "/dealers/d-1/onboarding" },
    );
    const nav = screen.getByRole("navigation", { name: "Breadcrumb" });
    const items = within(nav).getAllByRole("listitem");
    expect(items).toHaveLength(2);
    expect(within(nav).getByRole("link", { name: "Dealers" })).toHaveAttribute("href", "/dealers");
    const current = within(nav).getByText("Example Motors");
    expect(current).toHaveAttribute("aria-current", "page");
    expect(within(nav).queryByRole("link", { name: "Example Motors" })).not.toBeInTheDocument();
  });

  it("renders actions, reachable by keyboard after the breadcrumb", async () => {
    const user = userEvent.setup();
    renderWithProviders(
      <PageHeader
        title="Dealers"
        breadcrumb={[{ label: "Home", to: "/" }, { label: "Dealers" }]}
        actions={<Button variant="primary">Add dealer group</Button>}
      />,
    );
    await user.tab();
    expect(screen.getByRole("link", { name: "Home" })).toHaveFocus();
    await user.tab();
    expect(screen.getByRole("button", { name: "Add dealer group" })).toHaveFocus();
  });

  it("has no axe violations", async () => {
    const { container } = renderWithProviders(
      <PageHeader
        title="Dealers"
        breadcrumb={[{ label: "Home", to: "/" }, { label: "Dealers" }]}
        actions={<Button variant="primary">Add dealer group</Button>}
      />,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
