import { render, screen } from "@testing-library/react";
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
});
