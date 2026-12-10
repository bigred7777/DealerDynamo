import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { Checkbox } from "./Checkbox";

interface SettingsForm {
  blockEssential: boolean;
}

function SettingsFormView({ onValid }: { onValid: (values: SettingsForm) => void }) {
  const { register, handleSubmit } = useForm<SettingsForm>({ defaultValues: { blockEssential: false } });
  return (
    <form aria-label="Settings" onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Checkbox label="Block essential messages too" {...register("blockEssential")} />
      <Button variant="primary" type="submit">
        Save
      </Button>
    </form>
  );
}

describe("Checkbox", () => {
  it("renders a native checkbox named by its own label, without a Field", () => {
    const ref = createRef<HTMLInputElement>();
    render(<Checkbox ref={ref} label="Email included" />);
    const box = screen.getByRole("checkbox", { name: "Email included" });
    expect(ref.current).toBe(box);
    expect(box).not.toBeChecked();
  });

  it("toggles by click on the label and by Space", async () => {
    const user = userEvent.setup();
    render(<Checkbox label="Email included" />);
    const box = screen.getByRole("checkbox", { name: "Email included" });
    await user.click(screen.getByText("Email included"));
    expect(box).toBeChecked();
    await user.keyboard(" ");
    expect(box).not.toBeChecked();
    expect(box).toHaveFocus();
  });

  it("gives two checkboxes on one page different ids", () => {
    render(
      <>
        <Checkbox label="Texting included" />
        <Checkbox label="Email included" />
      </>,
    );
    const [first, second] = screen.getAllByRole("checkbox");
    expect(first?.id).not.toBe(second?.id);
  });

  it("works with React Hook Form", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<SettingsFormView onValid={onValid} />);
    await user.click(screen.getByRole("checkbox", { name: "Block essential messages too" }));
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(onValid).toHaveBeenCalledWith({ blockEssential: true }, expect.anything());
  });

  it("has no axe violations alone or in a Field", async () => {
    const { container } = render(
      <div>
        <Checkbox label="Email included" />
        <Field label="Texting" error="Decide before saving.">
          <Checkbox label="Included" />
        </Field>
      </div>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
