import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { DateInput } from "./DateInput";

interface DueForm {
  day: string;
}

function DueDayForm({ onValid }: { onValid: (values: DueForm) => void }) {
  const { register, handleSubmit, formState } = useForm<DueForm>({ defaultValues: { day: "" } });
  return (
    <form aria-label="Add a task" noValidate onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Field label="Due" required error={formState.errors.day?.message}>
        <DateInput min="2026-12-18" {...register("day", { required: "Enter a whole date." })} />
      </Field>
      <Button variant="primary" type="submit">
        Add task
      </Button>
    </form>
  );
}

const dateInput = (name: RegExp | string) => screen.getByLabelText(name);

describe("DateInput", () => {
  it("Is_a_native_date_input_named_by_its_Field", () => {
    render(
      <Field label="Day">
        <DateInput />
      </Field>,
    );
    const input = dateInput("Day");
    expect(input.tagName).toBe("INPUT");
    expect(input).toHaveAttribute("type", "date");
  });

  it("Forwards_its_ref", () => {
    const ref = createRef<HTMLInputElement>();
    render(<DateInput ref={ref} aria-label="Day" />);
    expect(ref.current).toBe(dateInput("Day"));
  });

  it("Gives_a_yyyy_MM_dd_value_to_React_Hook_Form_and_shows_its_error", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<DueDayForm onValid={onValid} />);
    await user.click(screen.getByRole("button", { name: "Add task" }));
    const input = dateInput(/^Due/);
    expect(await screen.findByText("Enter a whole date.")).toBeInTheDocument();
    expect(input).toHaveAttribute("aria-invalid", "true");
    expect(input).toHaveAttribute("aria-required", "true");
    expect(input).not.toHaveAttribute("required");

    await user.type(input, "2026-12-18");
    await user.click(screen.getByRole("button", { name: "Add task" }));
    expect(onValid).toHaveBeenCalledWith({ day: "2026-12-18" }, expect.anything());
  });

  it("Passes_min_and_max_and_other_input_props", () => {
    render(<DateInput aria-label="Day" min="2026-12-18" max="2027-01-31" disabled defaultValue="2026-12-20" />);
    const input = dateInput("Day");
    expect(input).toHaveAttribute("min", "2026-12-18");
    expect(input).toHaveAttribute("max", "2027-01-31");
    expect(input).toBeDisabled();
    expect(input).toHaveValue("2026-12-20");
  });

  it("Shows_the_echo_and_is_described_by_it_before_help_and_error", () => {
    render(
      <Field label="Day" help="The store's day." error="Pick a day from today.">
        <DateInput echo="Friday, 18 Dec 2026" />
      </Field>,
    );
    expect(screen.getByText("Friday, 18 Dec 2026")).toBeInTheDocument();
    expect(dateInput("Day")).toHaveAccessibleDescription("Friday, 18 Dec 2026 The store's day. Error: Pick a day from today.");
  });

  it("Keeps_a_caller_s_own_description_after_the_echo", () => {
    render(
      <>
        <p id="test-note">Test: shown above.</p>
        <DateInput aria-label="Day" aria-describedby="test-note" echo="Friday, 18 Dec 2026" />
      </>,
    );
    expect(dateInput("Day")).toHaveAccessibleDescription("Friday, 18 Dec 2026 Test: shown above.");
  });

  it("Has_no_echo_when_it_is_empty", () => {
    const { container } = render(<DateInput aria-label="Day" echo="" />);
    expect(dateInput("Day")).not.toHaveAttribute("aria-describedby");
    expect(container.textContent).toBe("");
  });

  it.each([
    ["empty", undefined, undefined],
    ["filled with an echo", "Friday, 18 Dec 2026", undefined],
    ["invalid", undefined, "Enter a whole date."],
  ])("Has_no_axe_violations_%s", async (_state, echo, error) => {
    const { container } = render(
      <Field label="Day" error={error}>
        <DateInput echo={echo} defaultValue={echo === undefined ? undefined : "2026-12-18"} />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });

  it("Has_no_axe_violations_disabled", async () => {
    const { container } = render(
      <Field label="Day">
        <DateInput disabled />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
