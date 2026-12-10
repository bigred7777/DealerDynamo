import { describe, expect, it } from "vitest";
import { createRefusalFallback, createRefusalWords } from "./createDealerErrors";

describe("createRefusalWords", () => {
  it("puts the endpoint's known sentences in plain words", () => {
    expect(createRefusalWords("Unknown plan.")).toBe("The plan was not accepted. Choose a plan from the list and try again.");
    expect(createRefusalWords("Unknown time zone.")).toBe("The time zone was not accepted. Choose a time zone from the list and try again.");
    const required = createRefusalWords(
      "name, planCode, rooftopName, dealerCode, timeZone, adminEmail (an address) and adminDisplayName are required.",
    );
    expect(required).toBe("A field is empty, too long, or the email address has no @. Check the form and try again.");
    expect(createRefusalWords("A required value is missing.")).toBe(required);
  });

  it("never shows another server sentence", () => {
    expect(createRefusalWords("dealerCode must match ^[A-Z]+$.")).toBe(createRefusalFallback);
    expect(createRefusalWords(undefined)).toBe(createRefusalFallback);
  });
});
