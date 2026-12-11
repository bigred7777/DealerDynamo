// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import {
  allDealerKeyWords,
  dealerKeyCodePatterns,
  dealerKeyCodes,
  isWordedKeyCode,
} from "../src/features/admin/providers/dealerKeyWords";

/**
 * The dealer's key entry explains every code the server can answer on `PUT /api/admin/connections/{id}/secret`, and every code the
 * connection list can show in `lastErrorCode`, in the dealer's words (`dealerKeyWords.ts`). There is no endpoint that lists the codes,
 * so this reads the server's source. A new code there fails here until it is worded, or listed below with the reason it cannot reach
 * the dealer.
 */
const root = new URL("../../", import.meta.url);
const read = (path: string) => readFileSync(new URL(path, root), "utf8").replace(/\r\n/g, "\n");

const verifier = read("DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs");
const service = read("DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs");
const sendGridClient = read("DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioningClient.cs");
const describer = read("DealerPlatform.Api/Endpoints/Admin/DealerReasonCodes.cs");
const handler = read("DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.Connections.cs");
const twilioProvisioning = read("DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs");
const sendGridAdoption = read("DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs");

/** `const string Name = "kebab-code";` in a source file, whatever its access modifier. */
function constants(source: string): Map<string, string> {
  return new Map([...source.matchAll(/\bconst string (\w+) = "([a-z0-9]+(?:-[a-z0-9]+)+)";/g)].map((m) => [m[1] ?? "", m[2] ?? ""]));
}

/**
 * Every kebab-case string literal in a source file, wherever it stands (a constant of any access modifier, `new("...")`,
 * `Rejected("...")`, a ternary), and every literal prefix ending in a hyphen (`"twilio-http-" + status`), as `prefix` + "400".
 */
function kebabLiterals(source: string): string[] {
  const whole = [...source.matchAll(/"([a-z0-9]+(?:-[a-z0-9]+)+)"/g)].map((m) => m[1] ?? "");
  const prefixes = [...source.matchAll(/"([a-z0-9]+(?:-[a-z0-9]+)*-)"/g)].map((m) => `${m[1] ?? ""}400`);
  return [...new Set([...whole, ...prefixes])];
}

/** Kebab-case literals in the key check and the SendGrid client that are not codes, each with its reason. */
const notCodes: Readonly<Record<string, string>> = {
  "on-behalf-of": "SendGrid's header naming a subuser",
  "sendgrid-provisioning": "the name of the SendGrid HTTP client",
  "utf-8": "a character set",
};

/** Codes of `ProviderConnectionService` that never reach the dealer's key write or its connection list. */
const notOnThisRoute: Readonly<Record<string, string>> = {
  "not-dealer-owned": "answered as 404 'The connection was not found.' (RespondToSecretWrite)",
  "dealer-owned-needs-verification": "the managed route only (PutSecretAsync), never the dealer's",
  "account-mode-mismatch": "creating or switching a connection on (staff only)",
  "connection-disabled": "the provider resolver and staff writes, never a key write",
};

describe("dealer key words", () => {
  it("word every code the key check can answer", () => {
    expect(constants(verifier).size).toBe(7);
    for (const source of [verifier, sendGridClient]) {
      for (const code of kebabLiterals(source)) {
        if (code in notCodes) continue;
        expect(isWordedKeyCode(code), `${code}: word it in dealerKeyWords.ts, or list it in notCodes with its reason`).toBe(true);
      }
    }
    for (const literal of Object.keys(notCodes)) expect(kebabLiterals(verifier + sendGridClient), `${literal} is gone: remove it here`).toContain(literal);
  });

  it("word the two open families by pattern, and the server still builds them", () => {
    expect(verifier).toContain('new("twilio-http-" + rejected.Status.ToString(CultureInfo.InvariantCulture))');
    expect(sendGridClient).toContain('"sendgrid-http-" + rejected.Status.ToString(CultureInfo.InvariantCulture)');
    expect(dealerKeyCodePatterns.map((p) => p.source)).toEqual(["^twilio-http-\\d{1,8}$", "^sendgrid-http-\\d{1,8}$"]);
    for (const code of ["twilio-http-400", "twilio-http-404", "sendgrid-http-404", "sendgrid-http-413"]) expect(isWordedKeyCode(code), code).toBe(true);
  });

  it("word every code of the connection service that reaches the dealer, and list the rest with a reason", () => {
    const codes = kebabLiterals(service);
    expect(codes.length).toBeGreaterThan(0);
    for (const code of codes) {
      if (code in notOnThisRoute) continue;
      expect(isWordedKeyCode(code), `${code}: word it in dealerKeyWords.ts, or list it in notOnThisRoute with its reason`).toBe(true);
    }
    for (const code of Object.keys(notOnThisRoute)) expect(codes, `${code} is no longer in the service: remove it here`).toContain(code);
  });

  it("word what the connection list can show: the generic code and the codes of keys that stopped working", () => {
    const generic = /public const string Generic = "([a-z-]+)";/.exec(describer)?.[1];
    expect(generic).toBe("provider-error");
    expect(isWordedKeyCode(generic ?? "")).toBe(true);
    expect(/public const string AuthFailedCode = "([a-z-]+)";/.exec(twilioProvisioning)?.[1]).toBe("twilio-auth-failed");
    expect(sendGridAdoption).toContain("public const string AuthFailedCode = ProviderKeyVerifier.SendGridAuthFailed;");
    // The list shows a code through `Describe`: every key code it passes through is worded.
    const keyBlock = describer.slice(describer.indexOf("// Verifying a dealer's own keys"), describer.indexOf("// Provisioning and onboarding progress."));
    const listed = [...keyBlock.matchAll(/\[(\w+)\.(\w+)\]/g)].map((m) => (m[1] === "ProviderKeyVerifier" ? constants(verifier) : constants(service)).get(m[2] ?? ""));
    expect(listed).toHaveLength(8);
    for (const code of listed) expect(isWordedKeyCode(code ?? ""), String(code)).toBe(true);
  });

  it("the handler still answers only these shapes: the raw code in errors.credentials, account-changed as a reason code, config.accountSid", () => {
    expect(handler).toContain("ConnectionWriteResult.Invalid invalid => SettingsEndpoints.Invalid(invalid.Field, invalid.Message)");
    expect(handler).toContain('["reasonCode"] = conflict.Message');
    expect(service).toContain('new ConnectionWriteResult.Invalid("config." + AccountSidKey, "The connection\'s config does not name the dealer\'s Twilio account.")');
  });

  it("speak in the dealer's voice: no staff-only remedy, no em dash", () => {
    const words = allDealerKeyWords();
    expect(words.length).toBeGreaterThan(dealerKeyCodes.length);
    for (const text of words) {
      expect(text, text).not.toMatch(/\bstaff\b|the dealer\b|engineering|staff console|switch the connection on|—/i);
      expect(text, text).not.toMatch(/\b[45]\d\d\b/);
    }
  });
});
