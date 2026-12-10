import { describe, expect, it } from "vitest";
import { describeReason } from "../../api/reasonCodes";
import { describeStepError, emailReasonCodes, isGuideCode } from "./onboardingReasons";

describe("describeStepError", () => {
  it("Explains_onboarding_codes_in_plain_words", () => {
    const reason = describeStepError("no-numbers-available");
    expect(reason.title).toBe("Twilio has no phone number available in that area code right now.");
    expect(reason.code).toBe("no-numbers-available");
    expect(reason.providerCode).toBeUndefined();
  });

  it("Keeps_the_providers_code_apart", () => {
    expect(describeStepError("brand-failed:30794")).toMatchObject({ title: "The carriers' registry rejected the brand.", code: "brand-failed:30794", providerCode: "30794" });
    expect(describeStepError("test-send-failed:30007")).toMatchObject({ title: "The test text was not delivered.", providerCode: "30007" });
    expect(describeStepError("twilio-21212")).toMatchObject({ title: "Twilio refused the request.", providerCode: "21212" });
    expect(describeStepError("twilio-http-400")).toMatchObject({ title: "Twilio refused the request.", providerCode: "400" });
  });

  it("Falls_back_to_the_guides_codes_then_names_an_unknown_code", () => {
    expect(describeStepError("twilio-auth-failed").title).toBe(describeReason("twilio-auth-failed").title);
    expect(isGuideCode("twilio-auth-failed")).toBe(true);
    expect(isGuideCode("no-such-code")).toBe(false);
    expect(describeStepError("no-such-code")).toMatchObject({ title: "The request was refused with code no-such-code.", code: "no-such-code" });
  });

  it("Uses_no_em_dashes", () => {
    for (const code of ["provisioning-busy", "webhook-update-failed", "test-send-no-customer", "quiet-hours"]) {
      const reason = describeStepError(code);
      expect(`${reason.title} ${reason.remedy}`).not.toMatch(/—/);
    }
  });

  it("Shared_codes_have_email_words_on_the_email_tab", () => {
    expect(describeStepError("test-send-no-customer").title).toBe("The number does not belong to a customer of this dealer.");
    expect(describeStepError("test-send-no-customer", "Email").title).toBe("The address does not belong to a customer of this dealer.");
    expect(describeStepError("test-send-failed:550", "Email")).toMatchObject({ title: "The test email was not delivered.", providerCode: "550" });
    // A code with no email words reads the same on both tabs.
    expect(describeStepError("provisioning-busy", "Email")).toEqual(describeStepError("provisioning-busy"));
    for (const code of emailReasonCodes) expect(describeStepError(code, "Email").title).not.toMatch(/Twilio|phone|text\b/);
  });
});
