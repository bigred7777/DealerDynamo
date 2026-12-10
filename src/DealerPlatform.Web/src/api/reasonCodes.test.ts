import { describe, expect, it } from "vitest";
import { guideReasonCodes } from "../test/fixtures/guideReasonCodes";
import { describeReason } from "./reasonCodes";

describe("describeReason", () => {
  it("Every_guide_reason_code_has_a_message", () => {
    expect(guideReasonCodes).toHaveLength(43);
    const generic = describeReason("not-a-real-code");
    const fallingBack = guideReasonCodes.filter((code) => {
      const reason = describeReason(code);
      // The generic entry repeats the code; a real entry never does, and never matches the generic wording.
      return reason.title.includes(code) || reason.remedy === generic.remedy;
    });
    expect(fallingBack).toEqual([]);
  });

  it("Every_message_is_one_plain_sentence_each", () => {
    for (const code of guideReasonCodes) {
      const { title, remedy } = describeReason(code);
      for (const text of [title, remedy]) {
        expect(text, code).toMatch(/^[A-Z].*\.$/);
        expect(text, code).not.toMatch(/—|–/);
        // One sentence: no full stop followed by another sentence.
        expect(text, code).not.toMatch(/\.\s+[A-Z]/);
      }
    }
  });

  it("Unknown_code_shows_the_code_itself", () => {
    const reason = describeReason("brand-new-code");
    expect(reason.title).toContain("brand-new-code");
    expect(reason.remedy.length).toBeGreaterThan(0);
  });

  it("Missing_code_gets_a_generic_message", () => {
    const reason = describeReason(undefined);
    expect(reason.title.length).toBeGreaterThan(0);
    expect(reason.remedy.length).toBeGreaterThan(0);
  });

  it("Inherited_object_keys_are_not_reason_codes", () => {
    expect(describeReason("constructor").title).toContain("constructor");
    expect(describeReason("toString").title).toContain("toString");
  });
});
