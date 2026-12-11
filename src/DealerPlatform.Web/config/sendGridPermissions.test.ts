// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { sendGridPermissions } from "../src/features/onboarding/email/own/permissions";
import { sendGridScopes } from "../src/features/shared/sendGridPermissions";

/** The Keys step lists exactly the permissions the server's key check requires (`ProviderKeyVerifier.SendGridRequiredScopes`), in order. */
const source = readFileSync(new URL("../../DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs", import.meta.url), "utf8");

describe("SendGrid key permissions", () => {
  it("Match_the_servers_required_scopes", () => {
    const block = /SendGridRequiredScopes =\s*\[([^\]]*)\]/.exec(source)?.[1] ?? "";
    const scopes = [...block.matchAll(/"([a-z.]+)"/g)].map((m) => m[1]);
    expect(scopes).toHaveLength(8);
    expect(sendGridPermissions.map((p) => p.scope)).toEqual(scopes);
  });

  it("The_dealers_list_has_the_same_scopes_in_order_with_its_own_reasons", () => {
    const block = /SendGridRequiredScopes =\s*\[([^\]]*)\]/.exec(source)?.[1] ?? "";
    expect(sendGridScopes.map((p) => p.scope)).toEqual([...block.matchAll(/"([a-z.]+)"/g)].map((m) => m[1]));
    for (const { dealerWhy } of sendGridScopes) expect(dealerWhy).not.toMatch(/\bstaff\b|the dealer/i);
  });
});
