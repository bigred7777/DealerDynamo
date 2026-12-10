import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { Select } from "./Select";

interface FilterForm {
  status: string;
}

function StatusForm({ onValid }: { onValid: (values: FilterForm) => void }) {
  const { register, handleSubmit } = useForm<FilterForm>({ defaultValues: { status: "all" } });
  return (
    <form aria-label="Filter dealers" onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Field label="Account status">
        <Select {...register("status")}>
          <option value="all">All</option>
          <option value="trial">Trial</option>
          <option value="active">Active</option>
        </Select>
      </Field>
      <Button variant="primary" type="submit">
        Apply
      </Button>
    </form>
  );
}

describe("Select", () => {
  it("renders a native select and forwards its ref", () => {
    const ref = createRef<HTMLSelectElement>();
    render(
      <Select ref={ref} aria-label="Account status">
        <option>All</option>
      </Select>,
    );
    expect(ref.current).toBe(screen.getByRole("combobox", { name: "Account status" }));
  });

  it("is operable by keyboard", async () => {
    const user = userEvent.setup();
    render(
      <Select aria-label="Account status" defaultValue="all">
        <option value="all">All</option>
        <option value="trial">Trial</option>
      </Select>,
    );
    await user.tab();
    const select = screen.getByRole("combobox", { name: "Account status" });
    expect(select).toHaveFocus();
    await user.selectOptions(select, "trial");
    expect(select).toHaveValue("trial");
  });

  it("works with React Hook Form inside a Field", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<StatusForm onValid={onValid} />);
    await user.selectOptions(screen.getByRole("combobox", { name: "Account status" }), "active");
    await user.click(screen.getByRole("button", { name: "Apply" }));
    expect(onValid).toHaveBeenCalledWith({ status: "active" }, expect.anything());
  });

  it("has no axe violations", async () => {
    const { container } = render(
      <Field label="Account status" error="Pick one.">
        <Select>
          <option>All</option>
        </Select>
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
