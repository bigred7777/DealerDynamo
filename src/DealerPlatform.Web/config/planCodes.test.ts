// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { planOptions } from "../src/features/dealers/plans";

/**
 * The new-dealer form's plans must be exactly the ones the server accepts. There is no endpoint that lists plans, so this reads the
 * two server places that decide it: the seeded plan rows and the procedure's plan-to-module mapping (a code must be in both).
 * The mapping is read from the procedure the application calls (script 119) and checked against its predecessor (script 110).
 */
function read(path: string): string {
  return readFileSync(new URL(path, import.meta.url), "utf8").replace(/\r\n/g, "\n");
}

function seededPlanCodes(): string[] {
  const source = read("../../DealerPlatform.Data/Seed/ReferenceData.cs");
  const start = source.indexOf("Plans =");
  expect(start, "ReferenceData.Plans").toBeGreaterThan(-1);
  const list = source.slice(start, source.indexOf("];", start));
  return [...list.matchAll(/\("([a-z0-9-]+)", "/g)].map((m) => m[1] ?? "");
}

/**
 * The plan codes a create-tenant procedure maps to modules. The application calls `platform.usp_CreateTenantV2` (script 119); its
 * predecessor (script 110) keeps a second copy until people data encryption Task 7, so both are read and must agree.
 */
function mappedPlanCodes(script: string): string[] {
  const source = read(`../../DealerPlatform.Data/Sql/Repeatable/${script}`);
  const start = source.indexOf("FROM (VALUES");
  expect(start, `the plan-to-module VALUES list in ${script}`).toBeGreaterThan(-1);
  const list = source.slice(start, source.indexOf(") m (PlanCode, Module)", start));
  return [...new Set([...list.matchAll(/\(N'([a-z0-9-]+)', N'/g)].map((m) => m[1] ?? ""))];
}

describe("plan codes", () => {
  it("Form_plans_match_the_server", () => {
    const seeded = seededPlanCodes();
    const mapped = mappedPlanCodes("119_usp_create_tenant_v2.sql");
    expect(seeded.length).toBeGreaterThan(0);
    expect(mapped.length).toBeGreaterThan(0);
    expect([...mapped].sort()).toEqual([...mappedPlanCodes("110_usp_create_tenant.sql")].sort());
    const accepted = seeded.filter((code) => mapped.includes(code)).sort();
    expect(planOptions.map((p) => p.code).sort()).toEqual(accepted);
  });
});
