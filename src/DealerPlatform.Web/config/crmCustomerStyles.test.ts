// @vitest-environment node
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * A customer's name is the customer page's h1 and can be 100 unbroken characters or more: it must wrap rather than run off the page
 * (CRM daily work Task 10). jsdom lays nothing out, so the rule is checked here; CustomerPage.test.tsx checks the header carries the class.
 */
const stylesheet = fileURLToPath(new URL("../src/features/crm/customers/customers.module.css", import.meta.url));

describe("customer page styles", () => {
  it("A_long_customer_name_in_the_header_wraps_anywhere", () => {
    expect(readFileSync(stylesheet, "utf8")).toMatch(/\.header h1\s*\{[^}]*overflow-wrap:\s*anywhere/);
  });
});

describe("lead page styles", () => {
  const leadSheet = fileURLToPath(new URL("../src/features/crm/leads/LeadPage.module.css", import.meta.url));
  it("A_long_customer_name_on_the_lead_page_wraps_anywhere", () => {
    expect(readFileSync(leadSheet, "utf8")).toMatch(/\.header h1\s*\{[^}]*overflow-wrap:\s*anywhere/);
  });
});
