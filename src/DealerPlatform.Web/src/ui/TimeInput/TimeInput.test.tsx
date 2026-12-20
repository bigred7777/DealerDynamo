import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { TimeInput } from "./TimeInput";

interface StartForm {
  time: string;
}

function StartTimeForm({ onValid }: { onValid: (values: StartForm) => void }) {
  const { register, handleSubmit, formState } = useForm<StartForm>({ defaultValues: { time: "" } });
  return (
    <form aria-label="Book an appointment" noValidate onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Field label="Starts" required error={formState.errors.time?.message}>
        <TimeInput {...register("time", { required: "Enter a whole time." })} />
      </Field>
      <Button variant="primary" type="submit">
        Book
      </Button>
    </form>
  );
}

const timeInput = (name: RegExp | string) => screen.getByLabelText(name);

describe("TimeInput", () => {
  it("Is_a_native_time_input_named_by_its_Field_with_five_minute_steps", () => {
    render(
      <Field label="Starts">
        <TimeInput />
      </Field>,
    );
    const input = timeInput("Starts");
    expect(input.tagName).toBe("INPUT");
    expect(input).toHaveAttribute("type", "time");
    expect(input).toHaveAttribute("step", "300");
  });

  it("Takes_another_step", () => {
    render(<TimeInput aria-label="Starts" step={60} />);
    expect(timeInput("Starts")).toHaveAttribute("step", "60");
  });

  it("Forwards_its_ref", () => {
    const ref = createRef<HTMLInputElement>();
    render(<TimeInput ref={ref} aria-label="Starts" />);
    expect(ref.current).toBe(timeInput("Starts"));
  });

  it("Gives_an_HH_mm_value_to_React_Hook_Form_and_shows_its_error", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<StartTimeForm onValid={onValid} />);
    await user.click(screen.getByRole("button", { name: "Book" }));
    const input = timeInput(/^Starts/);
    expect(await screen.findByText("Enter a whole time.")).toBeInTheDocument();
    expect(input).toHaveAttribute("aria-invalid", "true");

    await user.type(input, "08:00");
    await user.click(screen.getByRole("button", { name: "Book" }));
    expect(onValid).toHaveBeenCalledWith({ time: "08:00" }, expect.anything());
  });

  it("Shows_the_echo_and_is_described_by_it_before_help_and_error", () => {
    render(
      <Field label="Starts" help="Store time." error="Pick a time in opening hours.">
        <TimeInput echo="8:00 AM, Eastern Time" />
      </Field>,
    );
    expect(screen.getByText("8:00 AM, Eastern Time")).toBeInTheDocument();
    expect(timeInput("Starts")).toHaveAccessibleDescription("8:00 AM, Eastern Time Store time. Error: Pick a time in opening hours.");
  });

  it("Passes_input_props", () => {
    render(<TimeInput aria-label="Starts" min="08:00" max="18:00" disabled defaultValue="09:30" />);
    const input = timeInput("Starts");
    expect(input).toHaveAttribute("min", "08:00");
    expect(input).toHaveAttribute("max", "18:00");
    expect(input).toBeDisabled();
    expect(input).toHaveValue("09:30");
  });

  it.each([
    ["empty", undefined, undefined],
    ["filled with an echo", "8:00 AM, Eastern Time", undefined],
    ["invalid", undefined, "Enter a whole time."],
  ])("Has_no_axe_violations_%s", async (_state, echo, error) => {
    const { container } = render(
      <Field label="Starts" error={error}>
        <TimeInput echo={echo} defaultValue={echo === undefined ? undefined : "08:00"} />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });

  it("Has_no_axe_violations_disabled", async () => {
    const { container } = render(
      <Field label="Starts">
        <TimeInput disabled />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
