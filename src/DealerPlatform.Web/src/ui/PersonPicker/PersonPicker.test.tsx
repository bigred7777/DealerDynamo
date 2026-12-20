import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it, vi } from "vitest";
import { axe } from "vitest-axe";
import { Button } from "../Button/Button";
import { Field } from "../Field/Field";
import { PersonPicker, type PickerPerson } from "./PersonPicker";

const avery: PickerPerson = { id: "00000000-0000-4000-8000-0000000000a1", name: "Avery Sample" };
const casey: PickerPerson = { id: "00000000-0000-4000-8000-0000000000a2", name: "Casey Placeholder" };
const jordan: PickerPerson = { id: "00000000-0000-4000-8000-0000000000a3", name: "Jordan Example" };
const riley: PickerPerson = { id: "00000000-0000-4000-8000-0000000000a4", name: "Riley Example" };
const people = [avery, casey, jordan];

const picker = (name: RegExp | string) => screen.getByRole("combobox", { name });
const optionTexts = (name: RegExp | string) => within(picker(name)).getAllByRole("option").map((o) => o.textContent);

interface AssignForm {
  assignee: string;
}

function AssignPersonForm({
  onValid,
  assignee,
  current,
}: {
  onValid: (values: AssignForm) => void;
  assignee: string;
  current?: PickerPerson;
}) {
  const { register, handleSubmit, formState } = useForm<AssignForm>({ defaultValues: { assignee } });
  return (
    <form aria-label="Assign the lead" noValidate onSubmit={(event) => void handleSubmit(onValid)(event)}>
      <Field label="Assigned to" required error={formState.errors.assignee?.message}>
        <PersonPicker
          people={people}
          youId={casey.id}
          noneLabel="Choose a person"
          current={current}
          {...register("assignee", { required: "Choose who works this lead." })}
        />
      </Field>
      <Button variant="primary" type="submit">
        Assign
      </Button>
    </form>
  );
}

describe("PersonPicker", () => {
  it("Is_a_native_select_listing_the_people_in_the_given_order", () => {
    render(<PersonPicker aria-label="With whom" people={[jordan, avery, casey]} />);
    expect(picker("With whom").tagName).toBe("SELECT");
    expect(optionTexts("With whom")).toEqual(["Jordan Example", "Avery Sample", "Casey Placeholder"]);
    expect(within(picker("With whom")).getAllByRole("option").map((o) => o.getAttribute("value"))).toEqual([jordan.id, avery.id, casey.id]);
  });

  it("Marks_the_signed_in_person_with_you", () => {
    render(<PersonPicker aria-label="With whom" people={people} youId={casey.id.toUpperCase()} />);
    expect(optionTexts("With whom")).toEqual(["Avery Sample", "Casey Placeholder (you)", "Jordan Example"]);
  });

  it("Puts_the_none_choice_first_with_an_empty_value", () => {
    render(<PersonPicker aria-label="Assigned to" people={people} noneLabel="Nobody" />);
    const first = within(picker("Assigned to")).getAllByRole("option")[0];
    expect(first).toHaveTextContent("Nobody");
    expect(first).toHaveValue("");
    expect(picker("Assigned to")).toHaveValue("");
  });

  it("Is_reached_and_chosen_by_keyboard_and_works_with_React_Hook_Form_in_a_Field", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<AssignPersonForm onValid={onValid} assignee="" />);
    await user.click(screen.getByRole("button", { name: "Assign" }));
    const select = picker(/^Assigned to/);
    expect(await screen.findByText("Choose who works this lead.")).toBeInTheDocument();
    expect(select).toHaveAttribute("aria-invalid", "true");
    expect(select).toHaveAccessibleDescription("Error: Choose who works this lead.");

    await user.click(screen.getByText("Assigned to"));
    expect(select).toHaveFocus();
    await user.selectOptions(select, "Jordan Example");
    await user.tab();
    expect(screen.getByRole("button", { name: "Assign" })).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(onValid).toHaveBeenCalledWith({ assignee: jordan.id }, expect.anything());
  });

  it("Keeps_a_current_person_who_is_no_longer_in_the_list", async () => {
    const user = userEvent.setup();
    const onValid = vi.fn();
    render(<AssignPersonForm onValid={onValid} assignee={riley.id} current={riley} />);
    const select = picker(/^Assigned to/);
    expect(optionTexts(/^Assigned to/)).toEqual([
      "Choose a person",
      "Avery Sample",
      "Casey Placeholder (you)",
      "Jordan Example",
      "Riley Example (no longer available)",
    ]);
    expect(select).toHaveDisplayValue("Riley Example (no longer available)");
    // Saved untouched: the same person, not whoever comes first.
    await user.click(screen.getByRole("button", { name: "Assign" }));
    expect(onValid).toHaveBeenCalledWith({ assignee: riley.id }, expect.anything());
  });

  it("Does_not_repeat_a_current_person_who_is_listed", () => {
    render(<PersonPicker aria-label="Assigned to" people={people} current={jordan} defaultValue={jordan.id} />);
    expect(optionTexts("Assigned to")).toEqual(["Avery Sample", "Casey Placeholder", "Jordan Example"]);
    expect(picker("Assigned to")).toHaveDisplayValue("Jordan Example");
  });

  it("Does_not_repeat_a_listed_current_person_whose_id_comes_in_another_case", () => {
    render(<PersonPicker aria-label="Assigned to" people={people} current={{ ...jordan, id: jordan.id.toUpperCase() }} />);
    expect(optionTexts("Assigned to")).toEqual(["Avery Sample", "Casey Placeholder", "Jordan Example"]);
  });

  it("Lists_people_whose_names_are_unavailable_by_their_ids", async () => {
    const user = userEvent.setup();
    const unavailable = people.map((person) => ({ ...person, name: "Name unavailable" }));
    render(<PersonPicker aria-label="Assigned to" people={unavailable} youId={avery.id} />);
    expect(optionTexts("Assigned to")).toEqual(["Name unavailable (you)", "Name unavailable", "Name unavailable"]);
    await user.selectOptions(picker("Assigned to"), jordan.id);
    expect(picker("Assigned to")).toHaveValue(jordan.id);
  });

  it("With_nobody_to_choose_says_so_and_is_disabled", () => {
    render(<PersonPicker aria-label="Assigned to" people={[]} />);
    expect(optionTexts("Assigned to")).toEqual(["No one available"]);
    expect(picker("Assigned to")).toBeDisabled();
  });

  it("With_nobody_to_choose_but_a_none_choice_offers_it", () => {
    render(<PersonPicker aria-label="Assigned to" people={[]} noneLabel="Nobody" />);
    expect(optionTexts("Assigned to")).toEqual(["Nobody"]);
    expect(picker("Assigned to")).toBeEnabled();
  });

  it("Forwards_its_ref_and_select_props", () => {
    const ref = createRef<HTMLSelectElement>();
    render(<PersonPicker ref={ref} aria-label="With whom" people={people} disabled />);
    expect(ref.current).toBe(picker("With whom"));
    expect(picker("With whom")).toBeDisabled();
  });

  it.each([
    ["with nothing chosen", "", undefined, undefined, people],
    ["with someone chosen", jordan.id, undefined, undefined, people],
    ["invalid", "", "Choose who works this lead.", undefined, people],
    ["with a person no longer listed", riley.id, undefined, riley, people],
    ["with nobody available", "", undefined, undefined, []],
  ] as const)("Has_no_axe_violations_%s", async (_state, value, error, current, list) => {
    const { container } = render(
      <Field label="Assigned to" error={error}>
        <PersonPicker people={list} youId={casey.id} noneLabel={list.length === 0 ? undefined : "Nobody"} current={current} defaultValue={value} />
      </Field>,
    );
    expect(await axe(container)).toHaveNoViolations();
  });
});
