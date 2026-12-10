// @vitest-environment node
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { guideReasonCodes } from "../src/test/fixtures/guideReasonCodes";

/** The codes in the first column of the reason-code table in section 7 of the staff guide. */
function codesInGuide(): string[] {
  const guide = readFileSync(new URL("../../../docs/operations/admin-console.md", import.meta.url), "utf8").replace(/\r\n/g, "\n");
  const start = guide.indexOf("\n## 7. Reason codes\n");
  expect(start, "section 7 heading").toBeGreaterThan(-1);
  const next = guide.indexOf("\n## ", start + 1);
  const section = guide.slice(start, next === -1 ? undefined : next);
  return [...section.matchAll(/^\| `([a-z0-9-]+)` \|/gm)].map((m) => m[1] ?? "");
}

describe("guide reason codes", () => {
  it("Fixture_matches_the_guide_table", () => {
    const fromGuide = codesInGuide();
    expect(new Set(fromGuide).size).toBe(fromGuide.length);
    expect([...guideReasonCodes].sort()).toEqual([...fromGuide].sort());
  });
});
