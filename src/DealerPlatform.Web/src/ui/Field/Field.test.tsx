import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { SyntheticEvent } from "react";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Checkbox } from "../Checkbox/Checkbox";
import shared from "../shared.module.css";
import { Select } from "../Select/Select";
import { TextInput } from "../TextInput/TextInput";
import { Field } from "./Field";

describe("Field", () => {
  it("Field_links_label_help_and_error", () => {
    const { rerender } = render(
      <Field label="New value" help="Whole numbers only.">
        <TextInput />
      </Field>,
    );
    const input = screen.getByRole("textbox", { name: "New value" });
    const help = screen.getByText("Whole numbers only.");
    expect(input).toHaveAttribute("aria-describedby", help.id);
    expect(input).toHaveAccessibleDescription("Whole numbers only.");
    expect(input).not.toHaveAttribute("aria-invalid");

    rerender(
      <Field label="New value" help="Whole numbers only." error="Enter a number of 0 or more.">
        <TextInput />
      </Field>,
    );
    const error = screen.getByText("Enter a number of 0 or more.").closest("p");
    expect(error).not.toBeNull();
    // Help first, error last.
    expect(input).toHaveAttribute("aria-describedby", `${help.id} ${error?.id ?? ""}`);
    expect(input).toHaveAccessibleDescription("Whole numbers only. Error: Enter a number of 0 or more.");
    expect(input).toHaveAttribute("aria-invalid", "true");
    // Same element: the control is not remounted when the error appears, so focus and typed text survive.
    expect(screen.getByRole("textbox", { name: "New value" })).toBe(input);
  });

  it("announces the error when it appears, from a live region that was already there", () => {
    const { container, rerender } = render(
      <Field label="Reason">
        <TextInput />
      </Field>,
    );
    const live = container.querySelector("[aria-live='polite']");
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toBeEmptyDOMElement();
    rerender(
      <Field label="Reason" error="Enter a reason.">
        <TextInput />
      </Field>,
    );
    expect(container.querySelector("[aria-live='polite']")).toBe(live);
    expect(live).toHaveTextContent("Enter a reason.");
  });

  it("does not rely on colour alone for the error", () => {
    render(
      <Field label="Reason" error="Enter a reason.">
        <TextInput />
      </Field>,
    );
    // On screen the message text itself (and the bar beside it) carries the meaning, not its colour. Screen readers also get a
    // visually hidden "Error:" before it.
    const error = screen.getByText("Enter a reason.").closest("p");
    expect(error?.textContent).toBe("Error: Enter a reason.");
    expect(within(error as HTMLElement).getByText("Error:")).toHaveClass(shared.visuallyHidden as string);
  });

  it("marks required controls in text and with aria-required, not the native attribute", () => {
    render(
      <Field label="Reason" required>
        <TextInput />
      </Field>,
    );
    const input = screen.getByRole("textbox", { name: /^Reason/ });
    expect(input).toHaveAttribute("aria-required", "true");
    // No native required: the browser's own validation bubble must never pre-empt React Hook Form and the Field's error.
    expect(input).not.toHaveAttribute("required");
    expect(screen.getByText("(required)")).toBeInTheDocument();
  });

  it("lets a plain form submit with a required field empty, so the form's own validation decides", async () => {
    const user = userEvent.setup();
    const onSubmit = vi.fn((event: SyntheticEvent) => {
      event.preventDefault();
    });
    render(
      <form aria-label="Change a limit" onSubmit={onSubmit}>
        <Field label="Reason" required>
          <TextInput />
        </Field>
        <Field label="Confirm">
          <Checkbox label="I checked the numbers" />
        </Field>
        <button type="submit">Save</button>
      </form>,
    );
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(onSubmit).toHaveBeenCalledTimes(1);
  });

  it("wires a Select the same way", () => {
    render(
      <Field label="Applies to" help="Pick a store or the whole group." error="Pick one.">
        <Select>
          <option value="">Choose</option>
          <option value="all">Whole group</option>
        </Select>
      </Field>,
    );
    const select = screen.getByRole("combobox", { name: "Applies to" });
    expect(select).toHaveAccessibleDescription("Pick a store or the whole group. Error: Pick one.");
    expect(select).toHaveAttribute("aria-invalid", "true");
  });

  it("wires a Checkbox, whose own label names the option", () => {
    render(
      <Field label="Texting" help="Whether the contract covers texting at all." error="Decide before saving.">
        <Checkbox label="Included" />
      </Field>,
    );
    const box = screen.getByRole("checkbox", { name: "Texting Included" });
    expect(box).toHaveAccessibleDescription("Whether the contract covers texting at all. Error: Decide before saving.");
    expect(box).toHaveAttribute("aria-invalid", "true");
  });

  it("keeps a caller's own id and describedby on the control", () => {
    render(
      <>
        <p id="extra">Shown above the form.</p>
        <Field label="Name" help="As on the contract.">
          <TextInput id="dealer-name" aria-describedby="extra" />
        </Field>
      </>,
    );
    const input = screen.getByRole("textbox", { name: "Name" });
    expect(input).toHaveAttribute("id", "dealer-name");
    expect(input).toHaveAccessibleDescription("Shown above the form. As on the contract.");
  });

  it("moves focus to the control when the label is clicked", async () => {
    const user = userEvent.setup();
    render(
      <Field label="Starts">
        <TextInput />
      </Field>,
    );
    await user.click(screen.getByText("Starts"));
    expect(screen.getByRole("textbox", { name: "Starts" })).toHaveFocus();
  });

  it("has no axe violations with help, error and required", async () => {
    const { container } = render(
      <form aria-label="Change a limit">
        <Field label="New value" help="Whole numbers only." error="Enter a number." required>
          <TextInput />
        </Field>
        <Field label="Applies to">
          <Select>
            <option>Whole group</option>
          </Select>
        </Field>
        <Field label="Texting">
          <Checkbox label="Included" />
        </Field>
      </form>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
