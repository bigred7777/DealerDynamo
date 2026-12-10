// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { sendGridPermissions } from "../src/features/onboarding/email/own/permissions";

/** The Keys step lists exactly the permissions the server's key check requires (`ProviderKeyVerifier.SendGridRequiredScopes`), in order. */
const source = readFileSync(new URL("../../DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs", import.meta.url), "utf8");

describe("SendGrid key permissions", () => {
  it("Match_the_servers_required_scopes", () => {
    const block = /SendGridRequiredScopes =\s*\[([^\]]*)\]/.exec(source)?.[1] ?? "";
    const scopes = [...block.matchAll(/"([a-z.]+)"/g)].map((m) => m[1]);
    expect(scopes).toHaveLength(8);
    expect(sendGridPermissions.map((p) => p.scope)).toEqual(scopes);
  });
});
