import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { TextInput } from "./TextInput";

interface LimitForm {
  reason: string;
}

function ReasonForm({ onValid }: { onValid: (values: LimitForm) => void }) {
  const { register, handleSubmit, formState } = useForm<LimitForm>({ defaultValues: { reason: "" } });
  return (
    <form noValidate aria-label="Change a limit" onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Field label="Reason" required error={formState.errors.reason?.message}>
        <TextInput {...register("reason", { required: "Enter a reason." })} />
      </Field>
      <Button variant="primary" type="submit">
        Save change
      </Button>
    </form>
  );
}

describe("TextInput", () => {
  it("renders a text input and forwards its ref", () => {
    const ref = createRef<HTMLInputElement>();
    render(<TextInput ref={ref} aria-label="Search dealers" />);
    expect(ref.current).toBe(screen.getByRole("textbox", { name: "Search dealers" }));
    expect(ref.current).toHaveAttribute("type", "text");
  });

  it("passes input props through", () => {
    render(<TextInput type="search" aria-label="Search dealers" placeholder="Name or store" />);
    expect(screen.getByRole("searchbox", { name: "Search dealers" })).toHaveAttribute("placeholder", "Name or store");
  });

  it("takes typed text", async () => {
    const user = userEvent.setup();
    render(<TextInput aria-label="Starts" />);
    await user.type(screen.getByRole("textbox", { name: "Starts" }), "Today");
    expect(screen.getByRole("textbox", { name: "Starts" })).toHaveValue("Today");
  });

  it("works with React Hook Form inside a Field", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<ReasonForm onValid={onValid} />);

    await user.click(screen.getByRole("button", { name: "Save change" }));
    const input = screen.getByRole("textbox", { name: /^Reason/ });
    expect(await screen.findByText("Enter a reason.")).toBeInTheDocument();
    expect(input).toHaveAttribute("aria-invalid", "true");
    expect(onValid).not.toHaveBeenCalled();

    await user.type(input, "Dealer approved the higher tier");
    await user.click(screen.getByRole("button", { name: "Save change" }));
    expect(onValid).toHaveBeenCalledWith({ reason: "Dealer approved the higher tier" }, expect.anything());
  });

  it("has no axe violations", async () => {
    const { container } = render(
      <Field label="Starts">
        <TextInput />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
