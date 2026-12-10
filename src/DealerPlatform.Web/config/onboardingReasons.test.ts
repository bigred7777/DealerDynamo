// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { describeStepError, isGuideCode, onboardingReasonCodes } from "../src/features/onboarding/onboardingReasons";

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
};

/** Codes the server writes outside those files that the test text can meet: consent refusals and quiet hours. */
function consentCodes(): string[] {
  const consent = read("DealerPlatform.Crm/Messaging/ConsentPolicy.cs");
  const message = read("DealerPlatform.Crm/Messaging/MessageService.cs");
  const codes = [...consent.matchAll(/public const string \w+ = "([a-z0-9-]+)";/g)].map((m) => m[1] ?? "");
  const quiet = /public const string QuietHoursReason = "([a-z-]+)";/.exec(message)?.[1];
  expect(quiet, "MessageService.QuietHoursReason").toBeDefined();
  return [...codes, quiet ?? ""];
}

function serverCodes(): string[] {
  const found = new Set<string>();
  for (const path of sources) {
    const text = read(path)
      .split("\n")
      // Log lines and log message templates name outcomes for engineers, not codes on a step.
      .filter((line) => !/\bLog[A-Z]\w*\(|\[LoggerMessage/.test(line))
      .join("\n");
    for (const m of text.matchAll(/"([a-z][a-z0-9]*(?:-[a-z0-9]+)+)"/g)) found.add(m[1] ?? "");
  }
  return [...found].filter((code) => !Object.hasOwn(notCodes, code)).sort();
}

describe("onboarding reason codes", () => {
  it("Every_code_the_server_can_emit_has_plain_words", () => {
    const codes = [...serverCodes(), ...consentCodes()];
    expect(codes.length).toBeGreaterThan(40);
    const unworded = codes.filter((code) => !onboardingReasonCodes.includes(code) && !isGuideCode(code));
    expect(unworded).toEqual([]);
  });

  it("Every_listed_non_code_is_still_in_the_source", () => {
    const all = sources.map(read).join("\n");
    for (const literal of Object.keys(notCodes)) expect(all, literal).toContain(`"${literal}"`);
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
  });
});
