import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Field } from "../Field/Field";
import { TextInput } from "../TextInput/TextInput";
import { Tabs, type TabItem } from "./Tabs";

const tabs: TabItem[] = [
  {
    id: "conversation",
    title: "Conversation",
    content: (
      <Field label="Message">
        <TextInput />
      </Field>
    ),
  },
  { id: "details", title: "Details", content: <p>Test: the customer's details</p> },
  { id: "history", title: "History", content: <p>Test: the history</p> },
];

const tab = (name: string) => screen.getByRole("tab", { name });
const panel = () => screen.getByRole("tabpanel");

function Controlled({ onValueChange }: { onValueChange: (id: string) => void }) {
  const [value, setValue] = useState("details");
  return (
    <Tabs
      label="Customer"
      tabs={tabs}
      value={value}
      onValueChange={(id) => {
        onValueChange(id);
        setValue(id);
      }}
    />
  );
}

describe("Tabs", () => {
  it("Names_the_tab_list_and_each_tab_and_panel", () => {
    render(<Tabs label="Customer" tabs={tabs} />);
    expect(screen.getByRole("tablist", { name: "Customer" })).toBeInTheDocument();
    expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual(["Conversation", "Details", "History"]);
    expect(panel()).toHaveAccessibleName("Conversation");
  });

  it("Starts_on_the_first_tab_when_uncontrolled", () => {
    render(<Tabs label="Customer" tabs={tabs} />);
    expect(tab("Conversation")).toHaveAttribute("aria-selected", "true");
    expect(tab("Details")).toHaveAttribute("aria-selected", "false");
    expect(screen.getByRole("textbox", { name: "Message" })).toBeVisible();
  });

  it("Arrow_keys_move_focus_without_selecting", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Customer" tabs={tabs} />);
    await user.tab();
    expect(tab("Conversation")).toHaveFocus();
    await user.keyboard("{ArrowRight}");
    expect(tab("Details")).toHaveFocus();
    expect(tab("Details")).toHaveAttribute("aria-selected", "false");
    expect(tab("Conversation")).toHaveAttribute("aria-selected", "true");
    expect(screen.queryByText("Test: the customer's details")).not.toBeInTheDocument();
  });

  it("Enter_and_Space_select_the_focused_tab", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Customer" tabs={tabs} />);
    await user.tab();
    await user.keyboard("{ArrowRight}{Enter}");
    expect(tab("Details")).toHaveAttribute("aria-selected", "true");
    expect(screen.getByText("Test: the customer's details")).toBeVisible();
    await user.keyboard("{ArrowRight} ");
    expect(tab("History")).toHaveAttribute("aria-selected", "true");
    expect(panel()).toHaveAccessibleName("History");
  });

  it("Home_End_and_the_arrows_wrap", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Customer" tabs={tabs} />);
    await user.tab();
    await user.keyboard("{ArrowLeft}");
    expect(tab("History")).toHaveFocus();
    await user.keyboard("{ArrowRight}");
    expect(tab("Conversation")).toHaveFocus();
    await user.keyboard("{End}");
    expect(tab("History")).toHaveFocus();
    await user.keyboard("{Home}");
    expect(tab("Conversation")).toHaveFocus();
  });

  it("Tab_moves_from_the_selected_tab_into_the_panel", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Customer" tabs={tabs} />);
    await user.tab();
    expect(tab("Conversation")).toHaveFocus();
    await user.tab();
    expect(panel()).toHaveFocus();
    await user.tab();
    expect(screen.getByRole("textbox", { name: "Message" })).toHaveFocus();
  });

  it("Controlled_tabs_follow_value_and_report_the_change", async () => {
    const user = userEvent.setup();
    const onValueChange = vi.fn();
    render(<Controlled onValueChange={onValueChange} />);
    expect(tab("Details")).toHaveAttribute("aria-selected", "true");
    await user.click(tab("History"));
    expect(onValueChange).toHaveBeenCalledWith("history");
    expect(tab("History")).toHaveAttribute("aria-selected", "true");
  });

  it("Controlled_tabs_stay_when_the_owner_does_not_change_value", async () => {
    const user = userEvent.setup();
    const onValueChange = vi.fn();
    render(<Tabs label="Customer" tabs={tabs} value="details" onValueChange={onValueChange} />);
    await user.click(tab("History"));
    expect(onValueChange).toHaveBeenCalledWith("history");
    expect(tab("Details")).toHaveAttribute("aria-selected", "true");
  });

  it("Keeps_a_visited_panel_and_what_was_typed_in_it", async () => {
    const user = userEvent.setup();
    render(<Tabs label="Customer" tabs={tabs} />);
    // Not visited yet: not mounted.
    expect(screen.queryByText("Test: the history")).not.toBeInTheDocument();
    const message = screen.getByRole("textbox", { name: "Message" });
    await user.type(message, "See you at 8:00 AM");
    await user.click(tab("Details"));
    expect(message).not.toBeVisible();
    expect(screen.getAllByRole("tabpanel")).toHaveLength(1);
    await user.click(tab("Conversation"));
    expect(screen.getByRole("textbox", { name: "Message" })).toBe(message);
    expect(message).toHaveValue("See you at 8:00 AM");
    // Details was visited: kept, hidden.
    expect(screen.getByText("Test: the customer's details")).not.toBeVisible();
  });

  it.each(["Conversation", "Details", "History"])("Has_no_axe_violations_with_%s_selected", async (name) => {
    const user = userEvent.setup();
    const { container } = render(<Tabs label="Customer" tabs={tabs} />);
    await user.click(tab(name));
    expect(await axe(container)).toHaveNoViolations();
  });
});
