import { describe, expect, it } from "vitest";
import { ApiError, NetworkError, problemType } from "../../../api/problem";
import { refusalFor, type RefusalContext } from "./sendRefusals";

const conflict = (slug: string, extra: { notBefore?: string; consentReason?: string } = {}) =>
  new ApiError(409, "Refused.", { type: problemType(slug), ...extra });
const invalid = (fieldErrors: Record<string, readonly string[]>) => new ApiError(400, "The request is not valid.", { type: problemType("validation-failed"), fieldErrors: Object.fromEntries(Object.entries(fieldErrors).map(([k, v]) => [k, [...v]])) });
const text: RefusalContext = { channel: "Sms", storeName: "Harbor Motors", zone: "America/New_York", pointConsent: "None", canRecordConsent: true };
const email: RefusalContext = { ...text, channel: "Email" };

describe("refusalFor", () => {
  it("sms_no_optin_for_a_number_with_no_answer_offers_to_record_consent", () => {
    expect(refusalFor(conflict("sms-no-optin", { consentReason: "sms-no-optin" }), text)).toEqual({
      title: "This customer has not agreed to get texts at this number.",
      next: "If they agreed when you spoke, record their consent, then send again.",
      action: "recordConsent",
    });
    // Without customer.write: the same words, nothing to press.
    expect(refusalFor(conflict("sms-no-optin"), { ...text, canRecordConsent: false }).action).toBeUndefined();
  });

  it("sms_no_optin_for_an_opted_out_number_offers_nothing", () => {
    expect(refusalFor(conflict("sms-no-optin"), { ...text, pointConsent: "OptOut" })).toEqual({
      title: "This customer asked not to get texts at this number.",
      next: "Only the customer can start texts again, by texting START to the store.",
    });
  });

  it("sms_no_optin_when_the_page_thought_they_agreed_reads_as_no_agreement", () => {
    expect(refusalFor(conflict("sms-no-optin"), { ...text, pointConsent: "OptIn" }).title).toBe("This customer has not agreed to get texts at this number.");
  });

  it.each([
    ["email-opted-out", email, { title: "This customer asked not to get email at this address.", next: "Only the customer can start email again." }],
    [
      "email-undeliverable",
      email,
      {
        title: "Email to this address bounced, so it was not sent.",
        next: "Check the address with the customer, then fix it or clear the bounce under Details.",
        action: "details",
      },
    ],
    [
      "quiet-hours-no-common-window",
      text,
      { title: "Texts cannot reach this number at a time the store may send them.", next: "Send an email or call the customer instead." },
    ],
    ["no-sender-address", text, { title: "Harbor Motors cannot send texts yet.", next: "Only DealerDynamo support can set this up: email support@dealerdynamo.com." }],
    ["no-sender-address", email, { title: "Harbor Motors cannot send email yet.", next: "Only DealerDynamo support can set this up: email support@dealerdynamo.com." }],
    [
      "sms-requires-written-consent",
      text,
      { title: "This message cannot be sent because of the customer's consent settings.", next: "Check the customer's consent under Details.", action: "details" },
    ],
  ] as const)("%s reads in plain words", (slug, ctx, words) => {
    expect(refusalFor(conflict(slug), ctx)).toEqual(words);
  });

  it("quiet_hours_for_a_Pacific_viewer_at_an_Eastern_store_names_the_store_time", () => {
    expect(refusalFor(conflict("quiet-hours", { notBefore: "2026-12-19T13:00:00Z" }), text)).toEqual({
      title: "Texts cannot be sent to this customer right now.",
      next: "You can send it from 19 Dec 2026, 8:00 AM (Eastern Time). Nothing was queued, so send it again then.",
    });
  });

  it.each([
    [{ body: ["At most 1600 characters after merge fields are filled in (including any opt-out footer)."] }, text, "This text is longer than 1,600 characters with the customer's details filled in."],
    [{ body: ["At most 100000 characters after merge fields are filled in (including any unsubscribe footer)."] }, email, "This email is too long with the customer's details filled in."],
    [{ subject: ["At most 200 characters after merge fields are filled in."] }, email, "The subject is longer than 200 characters with the customer's details filled in."],
    [{ body: ["Unknown merge fields: name"] }, text, "The message has {{ }} in it that DealerDynamo cannot fill in."],
    [{ subject: ["Unknown merge fields: when"] }, email, "The message has {{ }} in it that DealerDynamo cannot fill in."],
    [
      { templateId: ["The sender's name and address cannot be read, so salesperson fields cannot be filled in. Send it without them."] },
      text,
      "Your name cannot be filled in right now.",
    ],
    [{ contactPoint: ["Not one of the customer's phone numbers."] }, text, "This customer's details changed since you opened the page."],
    [{ templateId: ["No such template."] }, text, "This customer's details changed since you opened the page."],
    [{ leadId: ["No such lead for this customer at this rooftop."] }, text, "This customer's details changed since you opened the page."],
    [{ body: ["The message is empty."] }, text, "The message is empty."],
  ] as const)("a 400 on %j reads in words", (fieldErrors, ctx, title) => {
    expect(refusalFor(invalid({ ...fieldErrors }), ctx).title).toBe(title);
  });

  it("403_404_and_503_read_as_the_area_says", () => {
    expect(refusalFor(new ApiError(403, "Forbidden."), text)).toEqual({ title: "It was not sent.", next: "You no longer have access to this." });
    expect(refusalFor(new ApiError(404, "Not found."), text).next).toBe("This record is not available. It may belong to a store you cannot see.");
    expect(refusalFor(new ApiError(503, "Busy.", { type: problemType("service-unavailable") }), text).next).toBe("DealerDynamo is busy. Try again in a minute.");
  });

  it("an_unclear_failure_says_we_could_not_tell", () => {
    expect(refusalFor(new NetworkError(new TypeError("Failed to fetch")), text)).toEqual({
      title: "We could not tell whether this was sent.",
      next: "Check the history before you send it again.",
    });
  });

  it.each([
    ["a 500 with no problem document", new ApiError(500, "Something went wrong on our side.")],
    ["a 500 from a proxy with its own type", new ApiError(500, "Error.", { type: "about:blank" })],
    ["a 502", new ApiError(502, "Bad gateway.")],
    ["a 502 even with the API's problem type", new ApiError(502, "Bad gateway.", { type: problemType("internal-error") })],
    ["a 504", new ApiError(504, "Gateway timeout.")],
    ["a 503 that is not the API's own", new ApiError(503, "Unavailable.")],
    ["the API's own 500 server-error (it may come after the work was saved)", new ApiError(500, "Something went wrong on our side.", { type: problemType("server-error") })],
    ["a 503 of another API type", new ApiError(503, "Unavailable.", { type: problemType("server-error") })],
    ["a 507", new ApiError(507, "Insufficient storage.")],
  ])("%s_says_we_could_not_tell", (_name, error) => {
    expect(refusalFor(error, text)).toEqual({
      title: "We could not tell whether this was sent.",
      next: "Check the history before you send it again.",
    });
  });

  it("only_the_API_s_own_503_service_unavailable_and_4xx_keep_their_words", () => {
    expect(refusalFor(new ApiError(503, "Busy.", { type: problemType("service-unavailable") }), text)).toEqual({
      title: "It was not sent.",
      next: "DealerDynamo is busy. Try again in a minute.",
    });
    expect(refusalFor(new ApiError(429, "Too many requests.", { type: problemType("rate-limited") }), text).title).toBe("It was not sent.");
  });
});
