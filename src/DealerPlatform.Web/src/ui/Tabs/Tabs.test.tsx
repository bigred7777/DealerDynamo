import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Tabs, type TabItem } from "./Tabs";

const items: TabItem[] = [
  { value: "texting", label: "Texting", content: <p>Texting steps</p> },
  { value: "email", label: "Email", content: <p>Email steps</p> },
  { value: "limits", label: "Contract limits", content: <p>Limits table</p> },
];

describe("Tabs", () => {
  it("renders a named tab list with the first tab selected by default", () => {
    render(<Tabs label="Onboarding areas" items={items} />);
    expect(screen.getByRole("tablist", { name: "Onboarding areas" })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Texting" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("tabpanel", { name: "Texting" })).toHaveTextContent("Texting steps");
  });

  it("moves between tabs with the arrow keys and Home and End", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Onboarding areas" items={items} />);
    await user.tab();
    expect(screen.getByRole("tab", { name: "Texting" })).toHaveFocus();
    await user.keyboard("{ArrowRight}");
    expect(screen.getByRole("tab", { name: "Email" })).toHaveFocus();
    expect(screen.getByRole("tabpanel", { name: "Email" })).toHaveTextContent("Email steps");
    await user.keyboard("{End}");
    expect(screen.getByRole("tab", { name: "Contract limits" })).toHaveFocus();
    await user.keyboard("{Home}");
    expect(screen.getByRole("tab", { name: "Texting" })).toHaveFocus();
    // Tab leaves the tab list for the panel.
    await user.tab();
    expect(screen.getByRole("tabpanel", { name: "Texting" })).toHaveFocus();
  });

  it("can start on another tab", () => {
    render(<Tabs label="Onboarding areas" items={items} defaultValue="limits" />);
    expect(screen.getByRole("tab", { name: "Contract limits" })).toHaveAttribute("aria-selected", "true");
  });

  it("can be controlled, for tabs driven by the route", async () => {
    const user = userEvent.setup();
    const onValueChange = vi.fn();
    function Controlled() {
      const [value, setValue] = useState("email");
      return (
        <Tabs
          label="Onboarding areas"
          items={items}
          value={value}
          onValueChange={(next) => {
            onValueChange(next);
            setValue(next);
          }}
        />
      );
    }
    render(<Controlled />);
    expect(screen.getByRole("tab", { name: "Email" })).toHaveAttribute("aria-selected", "true");
    await user.click(screen.getByRole("tab", { name: "Contract limits" }));
    expect(onValueChange).toHaveBeenCalledWith("limits");
    expect(screen.getByRole("tabpanel", { name: "Contract limits" })).toHaveTextContent("Limits table");
  });

  it.each(["has space", "dot.value", "slash/value", "", "ünïcode"])("rejects the tab value %j, which would make a bad element id", (value) => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    expect(() => render(<Tabs label="Areas" items={[{ value, label: "One", content: "x" }]} />)).toThrow(/letters, digits and hyphens/);
  });

  it("accepts letters, digits and hyphens", () => {
    render(<Tabs label="Areas" items={[{ value: "Step-2-texting", label: "One", content: "x" }]} />);
    expect(screen.getByRole("tab", { name: "One" })).toBeInTheDocument();
  });

  it("has no axe violations", async () => {
    const { container } = render(<Tabs label="Onboarding areas" items={items} />);
    expect(await axe(container)).toHaveNoViolations();
  });
});
