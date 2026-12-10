import { describe, expect, it } from "vitest";
import { paths } from "./paths";

const id = "00000000-0000-4000-8000-000000000001";
const store = "00000000-0000-4000-9000-000000000002";

describe("paths", () => {
  it("Texting_and_email_tabs_without_a_view_are_unchanged", () => {
    expect(paths.dealerTexting(id)).toBe(`/dealers/${id}/texting`);
    expect(paths.dealerEmail(id)).toBe(`/dealers/${id}/email`);
    expect(paths.dealerTexting(id, {})).toBe(`/dealers/${id}/texting`);
  });

  it("Wizard_view_goes_in_the_query_string_and_empty_values_are_left_out", () => {
    expect(paths.dealerTexting(id, { brand: store, store, step: "carrier-optout" })).toBe(
      `/dealers/${id}/texting?brand=${store}&store=${store}&step=carrier-optout`,
    );
    expect(paths.dealerTexting(id, { step: "brand", brand: undefined, store: "" })).toBe(`/dealers/${id}/texting?step=brand`);
    expect(paths.dealerEmail(id, { step: "a b&c" })).toBe(`/dealers/${id}/email?step=a+b%26c`);
  });
});
