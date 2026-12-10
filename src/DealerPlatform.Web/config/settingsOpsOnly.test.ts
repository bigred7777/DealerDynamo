// @vitest-environment node
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

/**
 * The staff console changes a dealer's settings as the signed-in staff member, through the `/ops` endpoints only. The dealer-facing
 * settings endpoint (`PUT /api/settings/{key}`) is the one write an impersonating operator may make, as the dealer: the settings tab
 * must never call it, or any other `/api/` path. This checks the string literals in this folder's own source files only: helpers it
 * imports from other folders (the contract limits tab's entitlement read, the dealer read) are covered by their own folders' tests.
 */
const folder = fileURLToPath(new URL("../src/features/settings", import.meta.url));

describe("settings feature", () => {
  const files = readdirSync(folder).filter((name) => /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name));

  it("has source files to check", () => {
    expect(files.length).toBeGreaterThan(3);
  });

  it.each(files)("%s calls only /ops endpoints", (name) => {
    const source = readFileSync(join(folder, name), "utf8");
    const paths = [...source.matchAll(/["'`](\/(?:api|ops)\/[^"'`]*)["'`]/g)].map((m) => m[1] ?? "");
    for (const path of paths) expect(path, `${name}: ${path}`).toMatch(/^\/ops\/tenants\/\{tenantId\}\//);
    expect(source).not.toMatch(/X-Impersonate/i);
  });
});
