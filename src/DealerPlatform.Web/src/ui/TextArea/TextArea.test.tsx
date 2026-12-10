import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createRef } from "react";
import { useForm } from "react-hook-form";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { Field } from "../Field/Field";
import { TextArea } from "./TextArea";

describe("TextArea", () => {
  it("is labelled, described and marked by its Field", async () => {
    render(
      <main>
        <Field label="Reason" help="Why you are making this change." error="Enter a reason." required>
          <TextArea aria-describedby="own-note" />
        </Field>
        <p id="own-note">0 of 500 characters</p>
      </main>,
    );
    const box = screen.getByRole("textbox", { name: /Reason/ });
    expect(box.tagName).toBe("TEXTAREA");
    expect(box).toHaveAttribute("rows", "3");
    expect(box).toHaveAttribute("aria-invalid", "true");
    expect(box).toHaveAttribute("aria-required", "true");
    expect(box.getAttribute("aria-describedby")?.startsWith("own-note ")).toBe(true);
    expect(box).toHaveAccessibleDescription(/Why you are making this change. .*Enter a reason./);
    expect(await axe(document.body)).toHaveNoViolations();
  });

  it("forwards its ref to the textarea", () => {
    const ref = createRef<HTMLTextAreaElement>();
    render(<TextArea ref={ref} aria-label="Note" />);
    expect(ref.current).toBe(screen.getByRole("textbox", { name: "Note" }));
  });

  it("passes other props through, and takes rows and a class of its own", () => {
    render(<TextArea aria-label="Note" rows={6} maxLength={20} placeholder="Say why" className="extra" disabled />);
    const box = screen.getByRole("textbox", { name: "Note" });
    expect(box).toHaveAttribute("rows", "6");
    expect(box).toHaveAttribute("maxlength", "20");
    expect(box).toHaveAttribute("placeholder", "Say why");
    expect(box).toBeDisabled();
    expect(box.className).toMatch(/extra/);
  });

  it("works with React Hook Form's register", async () => {
    const seen: string[] = [];
    function Form() {
      const { register, handleSubmit } = useForm({ defaultValues: { reason: "start" } });
      return (
        <form
          onSubmit={(event) => {
            void handleSubmit((values) => {
              seen.push(values.reason);
            })(event);
          }}
        >
          <TextArea aria-label="Reason" {...register("reason")} />
          <button type="submit">Save</button>
        </form>
      );
    }
    render(<Form />);
    const user = userEvent.setup();
    const box = screen.getByRole("textbox", { name: "Reason" });
    expect(box).toHaveValue("start");
    await user.clear(box);
    await user.type(box, "Unpaid invoices");
    await user.click(screen.getByRole("button", { name: "Save" }));
    expect(seen).toEqual(["Unpaid invoices"]);
  });
});
