import { describe, expect, it } from "vitest";
import { campaignSchema, maxSampleLength } from "./forms";

describe("campaign form", () => {
  it("A_sample_that_is_too_long_names_the_limit_with_a_thousands_separator", () => {
    // Final review F-m10.
    const long = "x".repeat(maxSampleLength + 1);
    const result = campaignSchema.safeParse({ useCase: "CUSTOMER_CARE", samples: [{ text: long }, { text: "A sample message for the test." }] });
    expect(result.success).toBe(false);
    expect(result.error?.issues.map((i) => i.message)).toContain("A sample can be up to 1,024 characters.");
  });
});
