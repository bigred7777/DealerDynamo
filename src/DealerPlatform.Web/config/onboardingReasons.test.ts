// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { describeStepError, emailReasonCodes, isGuideCode, onboardingReasonCodes } from "../src/features/onboarding/onboardingReasons";

/**
 * Every code the server's texting onboarding can record on a step or send as a refusal must have plain words: in
 * `onboardingReasons.ts` or in the staff guide's table (`describeReason`). There is no endpoint that lists them, so this reads the
 * server's source: every kebab-case string literal in the files below, apart from log-only lines and the literals listed in
 * `notCodes` (each with its reason). A new literal fails here until it is worded or listed. Tasks 14 and 15 add their sources.
 */
const root = new URL("../../", import.meta.url);
const read = (path: string) => readFileSync(new URL(path, root), "utf8").replace(/\r\n/g, "\n");

const sources = [
  "DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs",
  "DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs",
  "DealerPlatform.Crm/Onboarding/WebhookPromotion.cs",
  "DealerPlatform.Crm/Onboarding/OnboardingService.cs",
  "DealerPlatform.Api/Endpoints/Ops/OpsOnboardingEndpoints.cs",
  // Task 14: bring-your-own Twilio (adoption, connections and their keys).
  "DealerPlatform.Crm/Messaging/Twilio/TwilioAdoption.cs",
  "DealerPlatform.Api/Endpoints/Ops/OpsAdoptionEndpoints.cs",
  "DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs",
  "DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs",
  // Task 15: email (SendGrid provisioning and bring-your-own SendGrid).
  "DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioning.cs",
  "DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs",
];

/** Literals in those files that are not codes staff can see. */
const notCodes: Readonly<Record<string, string>> = {
  "group-subaccount": "an audit row's outcome",
  "in-review": "a Twilio status read from its answer",
  "pending-review": "a Twilio status read from its answer",
  "twilio-approved": "a Twilio status read from its answer",
  "twilio-rejected": "a Twilio status read from its answer",
  "non-profit": "a company type value",
  "twilio-provisioning": "the actor name of provisioning",
  "onboarding-reconciler": "the actor name of the reconciler",
  "business-profile": "an action name",
  "messaging-service": "an action name",
  "test-send": "an action name",
  "email-subuser": "an action name (email, Task 15)",
  "email-subdomain": "an action name (email, Task 15)",
  "email-test-send": "an action name (email, Task 15)",
  "email-own-domain": "an action name (email, Task 15)",
  "email-own-domain-verify": "an action name (email, Task 15)",
  "adopt-service": "an action name (bring-your-own)",
  "adopt-number": "an action name (bring-your-own)",
  "adoption-list": "an action name in a log of a failed list (bring-your-own)",
  "email-adopt": "an action name (bring-your-own email, Task 15)",
  "own-domain": "an action name (email, Task 15)",
  "own-domain-verify": "an action name (email, Task 15)",
  "sendgrid-provisioning": "the actor name of email provisioning",
};

/** Codes the server writes outside those files that the test text can meet: consent refusals and quiet hours. */
function consentCodes(): string[] {
  expect(read("DealerPlatform.Crm/Contacts/UndeliverableEmails.cs")).toContain('SendDeniedReason = "email-undeliverable"');
  const consent = read("DealerPlatform.Crm/Messaging/ConsentPolicy.cs");
  const message = read("DealerPlatform.Crm/Messaging/MessageService.cs");
  const codes = [...consent.matchAll(/public const string \w+ = "([a-z0-9-]+)";/g)].map((m) => m[1] ?? "");
  const quiet = /public const string QuietHoursReason = "([a-z-]+)";/.exec(message)?.[1];
  expect(quiet, "MessageService.QuietHoursReason").toBeDefined();
  return [...codes, quiet ?? ""];
}

/** The codes of one source file: every kebab-case literal outside log lines, minus `notCodes`. */
function codesIn(path: string): string[] {
  const text = read(path)
    .split("\n")
    // Log lines and log message templates name outcomes for engineers, not codes on a step.
    .filter((line) => !/\bLog[A-Z]\w*\(|\[LoggerMessage/.test(line))
    .join("\n");
  const found = new Set([...text.matchAll(/"([a-z][a-z0-9]*(?:-[a-z0-9]+)+)"/g)].map((m) => m[1] ?? ""));
  return [...found].filter((code) => !Object.hasOwn(notCodes, code)).sort();
}

function serverCodes(): string[] {
  return [...new Set(sources.flatMap(codesIn))].sort();
}

/**
 * How many codes each source file has today. A change here means the server's codes changed: check the wording (new codes need
 * words; codes that went away may leave wording behind, see the next test).
 */
const expectedCounts: Readonly<Record<string, number>> = {
  "DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs": 43,
  "DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs": 7,
  "DealerPlatform.Crm/Onboarding/WebhookPromotion.cs": 3,
  "DealerPlatform.Crm/Onboarding/OnboardingService.cs": 2,
  "DealerPlatform.Api/Endpoints/Ops/OpsOnboardingEndpoints.cs": 2,
  "DealerPlatform.Crm/Messaging/Twilio/TwilioAdoption.cs": 22,
  "DealerPlatform.Api/Endpoints/Ops/OpsAdoptionEndpoints.cs": 0,
  "DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs": 5,
  "DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs": 9,
  "DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioning.cs": 32,
  "DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs": 8,
};

/** Wording entries that are not literals of those sources, each with where the code comes from. */
const wordedElsewhere: Readonly<Record<string, string>> = {
  "connection-draft": "the console's own code for a managed connection left in Draft",
  "connections-unread": "the console's own code: the connections could not be read before creating one, so nothing was sent",
  "onboarding-unread": "the console's own code: the onboarding could not be read before an action, so nothing was sent",
  "own-domain-changed": "the console's own code: the domain request changed before a verify, so nothing was sent",
  "onboarding-out-of-order": "a problem type without a reason code (the step endpoint)",
  "onboarding-brand-registered": "a problem type without a reason code (the store unit revert)",
  "onboarding-brand-submitted": "a problem type (the store unit revert; its reason code is worded too)",
  "email-undeliverable": "the test email's refusal for a flagged address (UndeliverableEmails.SendDeniedReason)",
};

describe("onboarding reason codes", () => {
  it("Every_code_the_server_can_emit_has_plain_words", () => {
    const codes = [...serverCodes(), ...consentCodes()];
    expect(codes.length).toBeGreaterThan(40);
    const unworded = codes.filter((code) => !onboardingReasonCodes.includes(code) && !isGuideCode(code));
    expect(unworded).toEqual([]);
  });

  it("Each_source_file_has_the_expected_number_of_codes", () => {
    expect(Object.fromEntries(sources.map((path) => [path, codesIn(path).length]))).toEqual(expectedCounts);
  });

  it("Every_wording_entry_is_still_a_code_the_server_or_the_console_uses", () => {
    const used = new Set([...serverCodes(), ...consentCodes(), ...Object.keys(wordedElsewhere)]);
    expect(onboardingReasonCodes.filter((code) => !used.has(code))).toEqual([]);
    expect(emailReasonCodes.filter((code) => !used.has(code))).toEqual([]);
  });

  it("Every_listed_non_code_is_still_in_the_source", () => {
    const all = sources.map(read).join("\n");
    for (const literal of Object.keys(notCodes)) expect(all, literal).toContain(`"${literal}"`);
  });

  it("Codes_the_email_tab_can_show_have_no_texting_words", () => {
    // Every code an email step, refusal or connection can carry, in the email tab's words (`describeStepError(code, "Email")`).
    const emailSources = [
      "DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioning.cs",
      "DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs",
      "DealerPlatform.Crm/Onboarding/WebhookPromotion.cs",
      "DealerPlatform.Crm/Onboarding/OnboardingService.cs",
      "DealerPlatform.Api/Endpoints/Ops/OpsOnboardingEndpoints.cs",
      "DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs",
      "DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs",
    ];
    const codes = [
      ...new Set([
        ...emailSources.flatMap(codesIn),
        "email-opted-out",
        "email-undeliverable",
        "connection-draft",
        "connections-unread",
        "onboarding-unread",
        "own-domain-changed",
        "onboarding-out-of-order",
        "test-send-pending",
        "test-send-failed",
        "test-send-missing",
        "provider-outcome-unknown",
        "provider-unavailable",
      ]),
    ]
      // Texting-only codes in the shared files: the brand unit's revert and business profile (never on an email step).
      .filter((code) => !code.startsWith("twilio-") && !["provider-objects-exist", "business-profile-in-review", "brand-in-progress"].includes(code));
    expect(codes.length).toBeGreaterThan(40);
    const texting = codes.filter((code) => {
      const words = describeStepError(code, "Email");
      return /Twilio|\bphone\b|\btexts?\b|\btexting\b/i.test(`${words.title} ${words.remedy}`);
    });
    expect(texting).toEqual([]);
  });

  it("Codes_carrying_a_providers_number_are_worded", () => {
    // The reconciler's WithCode("brand-failed" | "campaign-failed", ...), "test-send-failed:" + code, and Twilio's refusals.
    const reconciler = read("DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs");
    expect(reconciler).toContain('WithCode("brand-failed"');
    expect(reconciler).toContain('WithCode("campaign-failed"');
    expect(reconciler).toContain('"test-send-failed:" + c');
    expect(read("DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioningClient.cs")).toContain('"twilio-" + code : "twilio-http-" + rejected.Status');
    for (const code of ["brand-failed:30794", "campaign-failed:1", "test-send-failed:30007", "twilio-21212", "twilio-http-400"]) {
      expect(describeStepError(code).providerCode, code).toBeDefined();
    }
    // SendGrid's refusals by HTTP status (`SendGridProvisioningClient.ReasonCode`).
    expect(read("DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioningClient.cs")).toContain('"sendgrid-http-" + rejected.Status');
    expect(describeStepError("sendgrid-http-400", "Email")).toMatchObject({ title: "SendGrid refused the request.", providerCode: "400" });
  });
});
